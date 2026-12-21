namespace SiagroB1.Domain.Interfaces;

/// <summary>Entidade emissora cadastrada no TaxPlus (<c>TaxId</c> = CNPJ só com dígitos).</summary>
public record TaxPlusIssuer(string Id, string TaxId, string? TradeName);

/// <summary>Uma linha do histórico do documento no TaxPlus (<c>null</c> = data vazia na API).</summary>
public record TaxPlusHistoryEntry(int StatusId, string? Environment, DateTime? AddedAt, DateTime? ReturnedAt,
    string? Protocol, string? Text);

/// <summary>Documento fiscal do TaxPlus. A situação é <c>StatusId</c>, nunca o histórico mais recente.</summary>
/// <param name="DocumentTotal">Valor da nota (<c>valorDocumento</c>; sem ele, <c>totalDocumento</c>); nulo quando não vem.</param>
/// <param name="IssuerTaxId">CNPJ do emitente (<c>cNPJ</c>), só com dígitos; nulo quando não vem.</param>
public record TaxPlusDocument(string BatchId, int StatusId, int DocEntry, string? AccessKey, string? Number,
    string? Series, string? CardCode, IReadOnlyList<TaxPlusHistoryEntry> History,
    decimal? DocumentTotal = null, string? IssuerTaxId = null);

/// <summary>
/// Situações do TaxPlus, num lugar só: <c>statusId</c> do documento (4 autorizada; 5, 12 e 25 rejeitada; 8 cancelamento
/// solicitado; 10 e 28 cancelada) e a linha do histórico que só registra arquivo salvo (31).
/// </summary>
public static class TaxPlusStatus
{
    public const int Authorized = 4;
    public const int CancellationRequested = 8;

    /// <summary>Linha do histórico "Arquivo ... salvo": não é situação nem motivo.</summary>
    public const int FileSavedHistory = 31;

    public static bool IsCancelled(int statusId) => statusId is 10 or 28;

    public static bool IsRejected(int statusId) => statusId is 5 or 12 or Denied;

    /// <summary>Uso Denegado (também conta como rejeitada em <see cref="IsRejected"/>).</summary>
    public const int Denied = 25;
}

/// <summary>
/// Falha da API do TaxPlus. <c>Transient</c> = 503, timeout ou conexão (tentar depois);
/// senão, recusa com a mensagem do add-on.
/// </summary>
public class TaxPlusApiException(string message, bool transient, Exception? inner = null) : Exception(message, inner)
{
    public bool Transient { get; } = transient;
}

/// <summary>Cliente da API HTTP do add-on fiscal TaxPlus (consulta por lote, XML, DANFE e cancelamento).</summary>
public interface ITaxPlusApiClient
{
    Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default);

    /// <summary><c>null</c> = não encontrado.</summary>
    Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default);

    /// <summary>Consulta pela chave de acesso (44 dígitos), sem lote. <c>null</c> = nenhum documento com essa chave.</summary>
    Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default);

    /// <summary>nfeProc em UTF-8.</summary>
    Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default);

    Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default);

    Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default);
}
