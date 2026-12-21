using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// API do TaxPlus de mentira para o cancelamento pelo Siagro: uma entidade emissora (<paramref name="issuerId"/>, CNPJ
/// <paramref name="issuerTaxId"/>) e uma nota, no lote <paramref name="batchId"/>. Antes do pedido de cancelamento a nota
/// está autorizada (situação 4); depois, as consultas devolvem em ordem as situações programadas (a última se repete).
/// Nada fala com a API real.
/// </summary>
internal sealed class FakeTaxPlusApiClient(string issuerId, string issuerTaxId, string batchId, int docEntry,
    string accessKey, string number, string cardCode) : ITaxPlusApiClient
{
    private readonly Queue<Func<TaxPlusDocument>> _answers = new();
    private Func<TaxPlusDocument>? _last;

    public string BatchId { get; } = batchId;
    public List<(string BatchId, string Reason)> CancellationRequests { get; } = [];
    public Exception? FailCancellationWith { get; set; }
    public int DocumentQueries { get; private set; }

    public void Answer(params Func<TaxPlusDocument>[] answers)
    {
        foreach (var answer in answers) _answers.Enqueue(answer);
    }

    public TaxPlusDocument Document(int statusId, params TaxPlusHistoryEntry[] history) =>
        new(BatchId, statusId, docEntry, accessKey, number, "1", cardCode, history);

    public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer(issuerId, issuerTaxId, "Filial")]);

    public Task<TaxPlusDocument?> GetDocumentAsync(string batch, CancellationToken ct = default)
    {
        DocumentQueries++;
        if (batch != BatchId) return Task.FromResult<TaxPlusDocument?>(null);
        if (CancellationRequests.Count == 0) return Task.FromResult<TaxPlusDocument?>(Document(TaxPlusStatus.Authorized));
        if (_answers.Count > 0) _last = _answers.Dequeue();
        return Task.FromResult<TaxPlusDocument?>((_last ?? (() => Document(TaxPlusStatus.Authorized)))());
    }

    /// <summary>Resposta por chave: sem programar, nenhum documento com essa chave.</summary>
    public Func<string, TaxPlusDocument?>? ByKey { get; set; }
    public Exception? FailKeyQueryWith { get; set; }
    public List<string> KeyQueries { get; } = [];

    public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default)
    {
        KeyQueries.Add(accessKey);
        if (FailKeyQueryWith is not null) throw FailKeyQueryWith;
        return Task.FromResult(ByKey?.Invoke(accessKey));
    }

    public Task<byte[]> GetXmlAsync(string batch, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<byte[]> GetPdfAsync(string batch, CancellationToken ct = default) => throw new NotSupportedException();

    public Task RequestCancellationAsync(string batch, string reason, CancellationToken ct = default)
    {
        if (FailCancellationWith is not null) throw FailCancellationWith;
        CancellationRequests.Add((batch, reason));
        return Task.CompletedTask;
    }
}
