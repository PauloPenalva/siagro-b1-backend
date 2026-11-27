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

        var answer = await RunAsync(isWrite: true, () => Request("Drafts")
            .WithJsonSerializerOptions(JsonOptions)
            .PostAsync<JsonElement>(draft, unwrapCollection: false));

        try
        {
            return ParseDocument(answer.GetRawText());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // O SAP respondeu 201: o esboço existe, só não deu para ler a resposta.
            throw new SapResultUnknownException("O SAP criou o esboço, mas a resposta não pôde ser lida.", ex);
        }
    }

    public async Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        // 404: o esboço já não existe, que é o que se queria.
        await RunAsync(isWrite: true, async () =>
        {
            await Request("Drafts", draftEntry).AllowHttpStatus(HttpStatusCode.NotFound).DeleteAsync();
            return true;
        });
    }

    public async Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        options.EnsureWritable();
        ct.ThrowIfCancellationRequested();

        await RunAsync(isWrite: true, async () =>
        {
            await Request("DraftsService_SaveDraftToDocument").PostAsync(new { Document = new { DocEntry = draftEntry } });
            return true;
        });
    }

    public async Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string cardCode, CancellationToken ct = default)
    {
        EnsureConfigured();
        ct.ThrowIfCancellationRequested();

        var json = await RunAsync(isWrite: false, () => Request("Drafts")
            .Filter(ReferenceFilter(reference, cardCode)).OrderBy("DocEntry desc").Top(20).GetStringAsync());
        return PickLatestDraft(json);
    }

    public async Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string cardCode, CancellationToken ct = default)
    {
        EnsureConfigured();
        ct.ThrowIfCancellationRequested();

        var json = await RunAsync(isWrite: false, () => Request("Invoices")
            .Filter(ReferenceFilter(reference, cardCode)).OrderBy("DocEntry desc").Top(20).GetStringAsync());
        return PickLatestInvoice(json);
    }

    // ---- Peças puras (testadas sem rede) ----

    internal static string ReferenceFilter(string reference, string cardCode) =>
        $"contains(Comments,'SIAGRO {Quote(reference)}') and CardCode eq '{Quote(cardCode)}'";

    internal static string SerializeDraft(SapDraftRequest draft) => JsonSerializer.Serialize(draft, JsonOptions);

    internal static SapDocumentResult ParseDocument(string json) =>
        Normalize(JsonSerializer.Deserialize<SapDocumentResult>(json, JsonOptions)
                  ?? throw new InvalidOperationException("Resposta vazia da Service Layer."));

    // Resposta sem DocumentLines vira lista vazia, nunca null.
    private static SapDocumentResult Normalize(SapDocumentResult document) =>
        document.DocumentLines is null ? document with { DocumentLines = [] } : document;

    /// <summary>Só esboço ABERTO de nota (o convertido fica fechado); o mais recente.</summary>
    internal static SapDocumentResult? PickLatestDraft(string json) =>
        PickLatest(json, row => Is(row, "DocumentStatus", "bost_Open") && Is(row, "DocObjectCode", "oInvoices"));

    /// <summary>
    /// A nota mais recente, sem o documento de cancelamento: no SAP ele é outra linha de OINV com o
    /// mesmo <c>Comments</c> e <c>DocEntry</c> maior.
    /// </summary>
    internal static SapDocumentResult? PickLatestInvoice(string json) =>
        PickLatest(json, row => !Is(row, "CancelStatus", "csCancellation", missingMatches: false));

    private static SapDocumentResult? PickLatest(string json, Func<JsonElement, bool> keep)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return rows.EnumerateArray()
            .Where(keep)
            .Select(row => Normalize(row.Deserialize<SapDocumentResult>(JsonOptions)!))
            .OrderByDescending(d => d.DocEntry)
            .FirstOrDefault();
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
            throw new DefaultException(options.WriteBlockReason!);
        }
    }

    private SLRequest Request(string resource) => _connection.Value.Request(resource).WithTimeout(RequestTimeout);

    private SLRequest Request(string resource, object id) => _connection.Value.Request(resource, id).WithTimeout(RequestTimeout);

    private static async Task<T> RunAsync<T>(bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SLException or FlurlHttpException or AggregateException)
        {
            throw await TranslateAsync(ex, isWrite);
        }
    }

    private static async Task<Exception> TranslateAsync(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case AggregateException aggregate when aggregate.InnerExceptions.Count > 0:
                // Só acontece no novo login depois de um 401: vale a última tentativa.
                return await TranslateAsync(aggregate.InnerExceptions[^1], isWrite);
            case SLException sl:
                return SapServiceLayerError.Translate(
                    (sl.InnerException as FlurlHttpException)?.StatusCode,
                    sl.ErrorDetails?.Message?.Value ?? sl.Message, isWrite, sl);
            case FlurlHttpException http:
                string? body = null;
                if (http.StatusCode is not null)
                {
                    try
                    {
                        body = await http.GetResponseStringAsync();
                    }
                    catch (Exception)
                    {
                        // Corpo ilegível: segue sem a mensagem do SAP.
                    }
                }
                return SapServiceLayerError.Translate(http.StatusCode, SapServiceLayerError.Parse(body), isWrite, http);
            default:
                return SapServiceLayerError.Translate(null, null, isWrite, ex);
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
