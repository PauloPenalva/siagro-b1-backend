namespace SiagroB1.Domain.Interfaces;

/// <summary>Entidade emissora cadastrada no TaxPlus (<c>TaxId</c> = CNPJ só com dígitos).</summary>
public record TaxPlusIssuer(string Id, string TaxId, string? TradeName);

/// <summary>Uma linha do histórico do documento no TaxPlus (<c>null</c> = data vazia na API).</summary>
public record TaxPlusHistoryEntry(int StatusId, string? Environment, DateTime? AddedAt, DateTime? ReturnedAt,
    string? Protocol, string? Text);

/// <summary>Documento fiscal do TaxPlus. A situação é <c>StatusId</c>, nunca o histórico mais recente.</summary>
public record TaxPlusDocument(string BatchId, int StatusId, int DocEntry, string? AccessKey, string? Number,
    string? Series, string? CardCode, bool SapCancelled, IReadOnlyList<TaxPlusHistoryEntry> History);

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

    /// <summary>nfeProc em UTF-8.</summary>
    Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default);

    Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default);

    Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default);
}
