using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using B1SLayer;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Infra.Sap;

/// <summary>
/// Cliente da Service Layer sobre o B1SLayer 2.1.2. Singleton: uma única <see cref="SLConnection"/>
/// por processo (exigência da biblioteca), criada na primeira chamada. A biblioteca faz o login, guarda
/// o cookie da sessão em cache e refaz o login sozinha quando o SAP responde 401 (sessão expirada).
/// <para>
/// Armadilhas do B1SLayer 2.1.2 (lidas no código da versão instalada):
/// - ele REPETE a requisição em 500/502/503/504. Numa gravação isso pode duplicar o esboço, por isso
///   <c>NumberOfAttempts = 1</c>: sem repetição, exceto o novo login único depois de um 401;
/// - ele NUNCA valida o certificado TLS do servidor (aceita autoassinado sempre), independentemente
///   de <c>SAPB1:AllowUntrustedCertificate</c>;
/// - os métodos não recebem <c>CancellationToken</c>; o token só é conferido antes de cada chamada.
/// </para>
/// </summary>
public sealed class B1SLayerServiceLayerClient(SapServiceLayerOptions options, ILogger<B1SLayerServiceLayerClient> logger)
    : ISapServiceLayerClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Igual ao serializador do B1SLayer: nomes como declarados, nulo omitido, número invariante.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Lazy<SLConnection> _connection = new(() => CreateConnection(options, logger));

    public async Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        var answer = await RunAsync(isWrite: true, ct, () => Request("Drafts")
            .WithJsonSerializerOptions(JsonOptions)
            .PostAsync<JsonElement>(draft, unwrapCollection: false));

        return ParseDocument(answer.GetRawText());
    }

    public async Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        // 404: o esboço já não existe, que é o que se queria.
        await RunAsync(isWrite: true, ct, async () =>
        {
            await Request("Drafts", draftEntry).AllowHttpStatus(HttpStatusCode.NotFound).DeleteAsync();
            return true;
        });
    }

    public async Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        await RunAsync(isWrite: true, ct, async () =>
        {
            await Request("DraftsService_SaveDraftToDocument").PostAsync(new { Document = new { DocEntry = draftEntry } });
            return true;
        });
    }

    public Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default) =>
        CancelDocumentAsync(SapMarketingDocument.Invoice, docEntry, ct);

    public async Task CancelDocumentAsync(SapMarketingDocument document, int docEntry, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        var entitySet = SapMarketingDocumentInfo.EntitySet(document);
        await RunAsync(isWrite: true, ct, async () =>
        {
            try
            {
                await Request(CancelResource(document, docEntry)).PostAsync();
            }
            catch (SLException sl) when (sl.ErrorDetails?.Code.ToString() == AlreadyClosedErrorCode)
            {
                // -5002 é um código genérico de regra de negócio: só vale como "já cancelada" se a releitura confirmar.
                // Falha de conectividade na releitura sobe pelo RunAsync como resultado desconhecido.
                var json = await Request(entitySet, docEntry).Select("DocEntry,Cancelled").GetStringAsync();
                if (!IsAlreadyCancelled(AlreadyClosedErrorCode, ReadCancelledFlag(json)))
                {
                    throw;
                }
            }
            return true;
        });
    }

    public Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
        FindDraftByReferenceAsync(reference, cardCode, SapMarketingDocument.Invoice, ct);

    /// <summary>
    /// O filtro do servidor é o mesmo para todo tipo (<c>Drafts</c> + referência); o tipo é conferido no cliente pelo
    /// <c>DocObjectCode</c> de cada linha, como já se fazia com <c>bost_Open</c>.
    /// </summary>
    public async Task<SapDocumentResult?> FindDraftByReferenceAsync(
        string reference, string? cardCode, SapMarketingDocument document, CancellationToken ct = default)
    {
        EnsureConfigured();
        ct.ThrowIfCancellationRequested();

        var json = await RunAsync(isWrite: false, ct, () => Request("Drafts")
            .Filter(ReferenceFilter(reference, cardCode)).OrderBy("DocEntry desc").Top(20).GetStringAsync());
        return PickLatestDraft(json, reference, document);
    }

    public Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
        FindDocumentByReferenceAsync(SapMarketingDocument.Invoice, reference, cardCode, ct);

    /// <summary>
    /// Nunca devolve o documento de cancelamento. Prefere a nota não cancelada; se só existir a original
    /// cancelada (<c>CancelStatus = csYes</c>), devolve-a assim mesmo — o cancelamento é tratado pela
    /// sincronização das invoices, não aqui. Vale para <c>Invoices</c> e <c>CreditNotes</c>.
    /// </summary>
    public async Task<SapDocumentResult?> FindDocumentByReferenceAsync(
        SapMarketingDocument document, string reference, string? cardCode, CancellationToken ct = default)
    {
        EnsureConfigured();
        ct.ThrowIfCancellationRequested();

        var entitySet = SapMarketingDocumentInfo.EntitySet(document);
        var json = await RunAsync(isWrite: false, ct, () => Request(entitySet)
            .Filter(ReferenceFilter(reference, cardCode)).OrderBy("DocEntry desc").Top(20).GetStringAsync());
        return PickLatestDocument(json, reference);
    }

    /// <summary>
    /// Situação do esboço pelo DocEntry (R19). 404 é aceito como resposta (o esboço não existe); a leitura sem resposta
    /// cai na mesma tradução das buscas (falha de conectividade, que para a rodada).
    /// </summary>
    public async Task<SapDraftState> GetDraftStateAsync(int draftEntry, CancellationToken ct = default)
    {
        EnsureConfigured();
        ct.ThrowIfCancellationRequested();

        var json = await RunAsync(isWrite: false, ct, () => Request("Drafts", draftEntry)
            .Select("DocEntry,DocumentStatus").AllowHttpStatus(HttpStatusCode.NotFound).GetStringAsync());
        return ParseDraftState(json);
    }

    // ---- Peças puras (testadas sem rede) ----

    private const string AlreadyClosedErrorCode = "-5002";

    /// <summary>
    /// "Documento já fechado e não pode ser cancelado" (-5002) só é sucesso quando a releitura da nota diz
    /// <c>Cancelled = tYES</c>: o código é genérico e também vale para nota fechada por outro motivo.
    /// </summary>
    internal static bool IsAlreadyCancelled(string? errorCode, string? cancelledFlag) =>
        string.Equals(errorCode?.Trim(), AlreadyClosedErrorCode, StringComparison.Ordinal)
        && string.Equals(cancelledFlag?.Trim(), "tYES", StringComparison.Ordinal);

    /// <summary>Campo <c>Cancelled</c> do <c>GET Invoices(n)</c>; ausente ou ilegível = nulo (não confirma nada).</summary>
    private static string? ReadCancelledFlag(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("Cancelled", out var flag)
                   && flag.ValueKind == JsonValueKind.String
                ? flag.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Corpo do <c>GET Drafts(n)</c>: com <c>DocumentStatus</c>, <c>bost_Open</c> é aberto e qualquer outro é fechado;
    /// corpo de erro do SAP com o código -2028 (só o 404 é aceito pela chamada; conferido em 27/11/2026:
    /// <c>{"error":{"code":"-2028",...}}</c>) é "não existe"; outro corpo de erro não decide nada. Corpo vazio ou ilegível não decide nada: falha de leitura da Service Layer (a mesma classificação
    /// das buscas sem resposta) — tratar vazio como "não existe" deixaria estornar um esboço que pode ter virado nota.
    /// </summary>
    internal static SapDraftState ParseDraftState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw SapServiceLayerError.MarkUnavailable(
                new DefaultException($"{SapServiceLayerError.ServiceFailedPrefix}: resposta vazia ao ler o esboço."),
                SapServiceLayerUnavailability.ServiceFailed);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("DocumentStatus", out var status) && status.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(status.GetString(), "bost_Open", StringComparison.OrdinalIgnoreCase)
                        ? SapDraftState.Open
                        : SapDraftState.Closed;
                }

                // Só o erro -2028 do SAP ("Entity with the specified value does not exist") é "não existe"; outro corpo de
                // erro num 404 (proxy, rota errada) não prova nada.
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("code", out var code) && IsEntityNotFoundCode(code))
                {
                    return SapDraftState.NotFound;
                }
            }
        }
        catch (JsonException)
        {
            // cai na falha abaixo
        }

        throw SapServiceLayerError.MarkUnavailable(
            new DefaultException($"{SapServiceLayerError.ServiceFailedPrefix}: resposta ilegível ao ler o esboço."),
            SapServiceLayerUnavailability.ServiceFailed);
    }

    /// <summary>Código -2028 do SAP, que vem como número ou como texto.</summary>
    private static bool IsEntityNotFoundCode(JsonElement code) => code.ValueKind switch
    {
        JsonValueKind.Number => code.TryGetInt32(out var number) && number == -2028,
        JsonValueKind.String => code.GetString()?.Trim() == "-2028",
        _ => false,
    };

    internal static string ReferenceFilter(string reference, string? cardCode) =>
        string.IsNullOrWhiteSpace(cardCode)
            ? $"contains(Comments,'SIAGRO {Quote(reference)}')"
            : $"contains(Comments,'SIAGRO {Quote(reference)}') and CardCode eq '{Quote(cardCode)}'";

    internal static string SerializeDraft(SapDraftRequest draft) => JsonSerializer.Serialize(draft, JsonOptions);

    /// <summary>
    /// Lê o 201 do <c>POST /Drafts</c>. O SAP já criou o esboço: resposta ilegível ou sem
    /// <c>DocEntry</c> positivo é resultado DESCONHECIDO (procurar pela referência), nunca DocEntry 0.
    /// </summary>
    internal static SapDocumentResult ParseDocument(string json)
    {
        SapDocumentResult? document;
        try
        {
            document = JsonSerializer.Deserialize<SapDocumentResult>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new SapResultUnknownException("O SAP criou o esboço, mas a resposta não pôde ser lida.", ex);
        }

        if (document is null || document.DocEntry <= 0)
        {
            throw new SapResultUnknownException("O SAP respondeu à criação do esboço sem informar o DocEntry.");
        }
        return Normalize(document);
    }

    // Resposta sem DocumentLines vira lista vazia, nunca null.
    private static SapDocumentResult Normalize(SapDocumentResult document) =>
        document.DocumentLines is null ? document with { DocumentLines = [] } : document;

    /// <summary>Só esboço ABERTO do tipo pedido (o convertido fica fechado) com a referência exata; o mais recente.</summary>
    internal static SapDocumentResult? PickLatestDraft(
        string json, string reference, SapMarketingDocument document = SapMarketingDocument.Invoice) =>
        PickLatest(json, reference,
            row => Is(row, "DocumentStatus", "bost_Open")
                   && Is(row, "DocObjectCode", SapMarketingDocumentInfo.DocObjectCode(document)),
            _ => 0);

    /// <summary>Recurso do cancelamento: <c>Invoices(n)/Cancel</c> ou <c>CreditNotes(n)/Cancel</c>.</summary>
    internal static string CancelResource(SapMarketingDocument document, int docEntry) =>
        $"{SapMarketingDocumentInfo.EntitySet(document)}({docEntry})/Cancel";

    /// <summary>
    /// Sem o documento de cancelamento (no SAP ele é outra linha de OINV com o mesmo <c>Comments</c> e
    /// <c>DocEntry</c> maior); a nota não cancelada vence a original cancelada; depois, a mais recente.
    /// </summary>
    internal static SapDocumentResult? PickLatestInvoice(string json, string reference) => PickLatestDocument(json, reference);

    /// <summary>Mesma escolha para qualquer tipo de nota (OINV e ORIN têm o mesmo <c>CancelStatus</c>).</summary>
    internal static SapDocumentResult? PickLatestDocument(string json, string reference) =>
        PickLatest(json, reference,
            row => !Is(row, "CancelStatus", "csCancellation", missingMatches: false),
            row => Is(row, "CancelStatus", "csYes", missingMatches: false) ? 1 : 0);

    private static SapDocumentResult? PickLatest(
        string json, string reference, Func<JsonElement, bool> keep, Func<JsonElement, int> rank)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return rows.EnumerateArray()
            .Where(row => keep(row) && HasExactReference(row, reference))
            .Select(row => (Rank: rank(row), Document: Normalize(row.Deserialize<SapDocumentResult>(JsonOptions)!)))
            .OrderBy(r => r.Rank)
            .ThenByDescending(r => r.Document.DocEntry)
            .Select(r => r.Document)
            .FirstOrDefault();
    }

    /// <summary>
    /// O <c>contains</c> do servidor é substring: "SIAGRO CG1" também acharia "SIAGRO CG12". Aqui a
    /// referência tem de ser o token inteiro: "SIAGRO {reference}" seguido de fim de texto ou espaço.
    /// </summary>
    private static bool HasExactReference(JsonElement row, string reference)
    {
        if (!row.TryGetProperty("Comments", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var comments = value.GetString()!;
        var token = "SIAGRO " + reference;
        for (var at = comments.IndexOf(token, StringComparison.Ordinal); at >= 0;
             at = comments.IndexOf(token, at + 1, StringComparison.Ordinal))
        {
            var end = at + token.Length;
            if (end == comments.Length || char.IsWhiteSpace(comments[end]))
            {
                return true;
            }
        }
        return false;
    }

    // Campo ausente na resposta não descarta a linha (filtro só no que veio).
    private static bool Is(JsonElement row, string field, string expected, bool missingMatches = true) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase)
            : missingMatches;

    private static string Quote(string value) => value.Replace("'", "''");

    // ---- HTTP ----

    private void EnsureConfigured()
    {
        if (!options.IsConfigured)
        {
            throw SapServiceLayerError.MarkUnavailable(new DefaultException(options.WriteBlockReason!),
                SapServiceLayerUnavailability.NotConfigured);
        }
    }

    private SLRequest Request(string resource) => _connection.Value.Request(resource).WithTimeout(RequestTimeout);

    private SLRequest Request(string resource, object id) => _connection.Value.Request(resource, id).WithTimeout(RequestTimeout);

    private static async Task<T> RunAsync<T>(bool isWrite, CancellationToken ct, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SLException or FlurlHttpException or AggregateException)
        {
            throw await TranslateAsync(ex, isWrite);
        }
        catch (Exception ex) when (IsUnexpectedWriteFailure(ex, isWrite, ct.IsCancellationRequested))
        {
            // IOException, erro interno da biblioteca...: a requisição pode ter chegado ao SAP.
            throw new SapResultUnknownException("Falha inesperada ao gravar no SAP; não se sabe se a gravação foi feita.", ex);
        }
    }

    /// <summary>
    /// Numa gravação, qualquer exceção que não seja uma resposta já traduzida nem o cancelamento pedido
    /// por quem chama deixa o resultado desconhecido.
    /// </summary>
    internal static bool IsUnexpectedWriteFailure(Exception ex, bool isWrite, bool cancelledByCaller) =>
        isWrite
        && ex is not (DefaultException or SapResultUnknownException)
        && !(ex is OperationCanceledException && cancelledByCaller);

    /// <summary>
    /// Mensagem do SAP = só o texto lido do corpo de erro (<c>ErrorDetails.Message.Value</c> ou o corpo
    /// cru). NUNCA <c>Exception.Message</c>: ele nunca é vazio (sem texto, o .NET põe "Exception of type
    /// ..."), e usá-lo transformaria qualquer falha em "recusa definitiva", pulando a regra do status.
    /// O status vem sempre da <see cref="FlurlHttpException"/> interna.
    /// </summary>
    internal static async Task<Exception> TranslateAsync(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case AggregateException aggregate when aggregate.InnerExceptions.Count > 0:
                // Só acontece no novo login depois de um 401: vale a última tentativa.
                return await TranslateAsync(aggregate.InnerExceptions[^1], isWrite);
            case SLException sl:
                var inner = sl.InnerException as FlurlHttpException;
                var detailsText = sl.ErrorDetails?.Message?.Value;
                var body = string.IsNullOrWhiteSpace(detailsText) ? await ReadBodyAsync(inner) : null;
                return TranslateSlError(inner?.StatusCode, detailsText, body, isWrite, sl, PathOf(inner));
            case FlurlHttpException http:
                var httpMessage = SapServiceLayerError.Parse(await ReadBodyAsync(http));
                return SapServiceLayerError.IsLoginRefusal(http.StatusCode, PathOf(http))
                    ? SapServiceLayerError.LoginRefused(httpMessage)
                    : SapServiceLayerError.Translate(http.StatusCode, httpMessage, isWrite, http);
            default:
                return SapServiceLayerError.Translate(null, null, isWrite, ex);
        }
    }

    /// <summary>
    /// Parte pura da tradução de um <see cref="SLException"/>: o texto do SAP é o de
    /// <c>ErrorDetails.Message.Value</c>; vazio, cai no corpo cru; sem nenhum dos dois, a regra do status decide.
    /// </summary>
    internal static Exception TranslateSlError(
        int? statusCode, string? errorDetailsText, string? responseBody, bool isWrite, Exception original,
        string? requestPath = null)
    {
        var sapMessage = string.IsNullOrWhiteSpace(errorDetailsText)
            ? SapServiceLayerError.Parse(responseBody)
            : errorDetailsText;

        // Login recusado: nada foi enviado (recusa definitiva) e a rodada da sincronização para — repetir o login a cada
        // documento pode bloquear o usuário do SAP.
        return SapServiceLayerError.IsLoginRefusal(statusCode, requestPath)
            ? SapServiceLayerError.LoginRefused(sapMessage)
            : SapServiceLayerError.Translate(statusCode, sapMessage, isWrite, original);
    }

    private static string? PathOf(FlurlHttpException? http) => http?.Call?.Request?.Url?.Path;

    private static async Task<string?> ReadBodyAsync(FlurlHttpException? http)
    {
        if (http?.StatusCode is null)
        {
            return null;
        }

        try
        {
            return await http.GetResponseStringAsync();
        }
        catch (Exception)
        {
            // Corpo ilegível: segue sem a mensagem do SAP.
            return null;
        }
    }

    private static SLConnection CreateConnection(SapServiceLayerOptions options, ILogger logger)
    {
        if (!options.AllowUntrustedCertificate)
        {
            logger.LogWarning(
                "SAPB1:AllowUntrustedCertificate = false, mas o B1SLayer não valida o certificado da Service Layer.");
        }

        return new SLConnection(options.Url!.TrimEnd('/'), options.CompanyDb!, options.UserName!, options.Password!)
        {
            NumberOfAttempts = 1
        };
    }
}
