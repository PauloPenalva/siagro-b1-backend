using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Infra.Sap;

/// <summary>
/// Cliente HTTP da API do TaxPlus: uma chamada por lote, timeout de 30 s, sem retry. Números e datas
/// chegam como string (<c>dd/MM/yyyy HH:mm:ss</c>; <c>01/01/0001 00:00:00</c> = vazio). O token vai
/// puro no cabeçalho <c>Authorization</c> e nunca entra em mensagem de exceção.
/// </summary>
public sealed class TaxPlusApiClient : ITaxPlusApiClient
{
    private const string Model = "55";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly TaxPlusApiOptions _options;

    public TaxPlusApiClient(HttpClient http, TaxPlusApiOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default)
    {
        using var root = await SendJsonAsync(HttpMethod.Get, "consultar/entidadesemissoras", null, ct);
        var result = new List<TaxPlusIssuer>();
        if (root.RootElement.TryGetProperty("emissorasDeNotasFiscal", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var cnpj = new string((Str(item, "cnpj") ?? "").Where(char.IsDigit).ToArray());
                result.Add(new TaxPlusIssuer(Str(item, "iD") ?? "", cnpj, Str(item, "nomeFantasia")));
            }
        }

        return result;
    }

    public async Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
    {
        using var root = await SendJsonAsync(HttpMethod.Get, $"consultar?batchId={Uri.EscapeDataString(batchId)}&modelo={Model}", null, ct);
        return ReadDocument(root.RootElement, batchId);
    }

    /// <summary>Primeiro documento de <c>documentosFiscais</c>; lista vazia = <c>null</c>.</summary>
    private static TaxPlusDocument? ReadDocument(JsonElement root, string batchId)
    {
        if (!root.TryGetProperty("documentosFiscais", out var docs)
            || docs.ValueKind != JsonValueKind.Array
            || docs.GetArrayLength() == 0)
        {
            return null;
        }

        var doc = docs[0];
        var history = new List<TaxPlusHistoryEntry>();
        if (doc.TryGetProperty("historicos", out var hist) && hist.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hist.EnumerateArray())
            {
                history.Add(new TaxPlusHistoryEntry(
                    ToInt(Str(h, "statusId")),
                    Str(h, "ambiente"),
                    ToDate(Str(h, "dateAdd")),
                    ToDate(Str(h, "dateReturn")),
                    NullIfEmpty(Str(h, "protocolNumber")),
                    Str(h, "hist")));
            }
        }

        return new TaxPlusDocument(
            Str(doc, "batchId") ?? batchId,
            ToInt(Str(doc, "statusId")),
            ToInt(Str(doc, "docEntry")),
            NullIfEmpty(Str(doc, "keyNfe")),
            NullIfEmpty(Str(doc, "numeroNfe")),
            NullIfEmpty(Str(doc, "serie")),
            NullIfEmpty(Str(doc, "cardCode")),
            history,
            ToDecimal(Str(doc, "valorDocumento")) ?? ToDecimal(Str(doc, "totalDocumento")),
            Digits(Str(doc, "cNPJ")));
    }

    public async Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default)
    {
        using var root = await SendJsonAsync(HttpMethod.Get, $"consultar?chave={Uri.EscapeDataString(accessKey)}&modelo={Model}", null, ct);
        return ReadDocument(root.RootElement, "");
    }

    public async Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default)
    {
        using var root = await SendJsonAsync(HttpMethod.Get, $"consultar/xml?batchId={Uri.EscapeDataString(batchId)}&modelo={Model}", null, ct);
        var xml = Str(root.RootElement, "xml");
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new TaxPlusApiException("O TaxPlus não devolveu o XML da nota.", false);
        }

        try
        {
            return Convert.FromBase64String(xml);
        }
        catch (FormatException ex)
        {
            throw new TaxPlusApiException("O TaxPlus devolveu um XML ilegível.", false, ex);
        }
    }

    public async Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"consultar/pdf?batchId={Uri.EscapeDataString(batchId)}&modelo={Model}", null, ct);
        byte[] bytes;
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw Unavailable(ex);
        }

        if (IsPdf(bytes))
        {
            return bytes;
        }

        // 200 que não é PDF: o add-on pode mandar o erro em JSON ({"sucesso":false,"menssagem":...}).
        var text = Encoding.UTF8.GetString(bytes);
        try
        {
            using var doc = JsonDocument.Parse(text);
            EnsureSuccess(doc.RootElement);
        }
        catch (JsonException)
        {
            // não é JSON: cai na mensagem genérica
        }

        throw new TaxPlusApiException(MessageFromBody(text) ?? NoDanfeMessage, false);
    }

    private const string NoDanfeMessage = "O TaxPlus não devolveu o DANFE.";

    /// <summary>Assinatura do PDF (<c>%PDF</c>) no começo do corpo.</summary>
    private static bool IsPdf(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46;

    public async Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new { batchId, modelo = Model, motivo = reason });
        using var root = await SendJsonAsync(HttpMethod.Post, "cancelar", body, ct);
        EnsureSuccess(root.RootElement);
    }

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, string? jsonBody, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, jsonBody, ct);
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            var doc = JsonDocument.Parse(text);
            EnsureSuccess(doc.RootElement);
            return doc;
        }
        catch (JsonException ex)
        {
            throw new TaxPlusApiException("O TaxPlus devolveu uma resposta inválida.", false, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw Unavailable(ex);
        }
    }

    /// <summary>Envia e já traduz status de erro em exceção; o chamador dispõe a resposta.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? jsonBody, CancellationToken ct)
    {
        var missing = _options.MissingKeys();
        if (missing.Count > 0)
        {
            throw new TaxPlusApiException(
                "A API do TaxPlus não está configurada. Falta preencher: " + string.Join(", ", missing) + ".", false);
        }

        var url = $"{_options.Url!.TrimEnd('/')}/api/v3/{Uri.EscapeDataString(_options.CompanyDb!)}/invent/docs/{path}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", _options.Token);
        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw Unavailable(ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        try
        {
            var status = response.StatusCode;
            if (status == HttpStatusCode.ServiceUnavailable)
            {
                throw Unavailable(null);
            }

            if (status == HttpStatusCode.Unauthorized)
            {
                throw new TaxPlusApiException("O TaxPlus recusou o token da API.", false);
            }

            var text = await SafeReadAsync(response, ct);
            throw new TaxPlusApiException(
                MessageFromBody(text) ?? $"O TaxPlus recusou a requisição (HTTP {(int)status}).", false);
        }
        finally
        {
            response.Dispose();
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return "";
        }
    }

    // 200 com sucesso:false carrega o erro de negócio em "menssagem" (dois "s").
    private static void EnsureSuccess(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("sucesso", out var ok)
            && ok.ValueKind == JsonValueKind.False)
        {
            throw new TaxPlusApiException(Clean(Str(root, "menssagem")) ?? "O TaxPlus recusou a operação.", false);
        }
    }

    private static string? MessageFromBody(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "msg", "error", "menssagem" })
                {
                    var value = Clean(Str(doc.RootElement, key));
                    if (value != null) return value;
                }
            }
        }
        catch (JsonException)
        {
            // corpo que não é JSON: sem mensagem útil
        }

        return null;
    }

    // Corta o rastro técnico que o add-on anexa depois de " ::".
    private static string? Clean(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var cut = message.IndexOf(" ::", StringComparison.Ordinal);
        if (cut >= 0)
        {
            message = message[..cut];
        }

        message = message.Trim();
        return message.Length == 0 ? null : message;
    }

    private static TaxPlusApiException Unavailable(Exception? inner) =>
        new(TaxPlusApiOptions.UnavailableMessage, true, inner);

    private static string? Str(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in element.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Number => p.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null,
                };
            }
        }

        return null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Valor do add-on. A resposta real traz "250,000000" (vírgula decimal), mas o separador não é garantido. Regra: com
    /// vírgula e ponto, o que vem por último é o decimal e o outro é milhar ("80.725,40", "80,725.40"); com um só tipo, ele
    /// aparecendo UMA vez e seguido de 1 a 6 dígitos no fim é o decimal ("250,000000", "250.000000", "250.000" = 250);
    /// aparecendo mais de uma vez, é milhar ("1.234.567"). Nulo quando vazio ou ilegível.
    /// </summary>
    internal static decimal? ToDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        var lastComma = text.LastIndexOf(',');
        var lastDot = text.LastIndexOf('.');
        char? decimalSeparator = null;
        if (lastComma >= 0 && lastDot >= 0)
            decimalSeparator = lastComma > lastDot ? ',' : '.';
        else if (lastComma >= 0 || lastDot >= 0)
        {
            var separator = lastComma >= 0 ? ',' : '.';
            var index = Math.Max(lastComma, lastDot);
            var decimals = text.Length - index - 1;
            if (text.Count(c => c == separator) == 1 && decimals is >= 1 and <= 6)
                decimalSeparator = separator;
        }

        var normalized = new string(text.Where(c => c != ',' && c != '.' || c == decimalSeparator).ToArray());
        if (decimalSeparator is { } dec)
            normalized = normalized.Replace(dec, '.');
        return decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>Só os dígitos ("11.735.975/0002-65" → "11735975000265"); nulo quando não sobra nenhum.</summary>
    private static string? Digits(string? value) =>
        value is null ? null : NullIfEmpty(new string(value.Where(char.IsAsciiDigit).ToArray()));

    private static int ToInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static DateTime? ToDate(string? value)
    {
        if (!DateTime.TryParseExact(value, "dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            return null;
        }

        return date.Year <= 1 ? null : date;
    }
}
