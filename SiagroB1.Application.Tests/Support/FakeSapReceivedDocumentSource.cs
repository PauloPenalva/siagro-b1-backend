using System.Runtime.CompilerServices;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// Banco do add-on em memória (GAC-1226), com o XML já descompactado. Mesma ordem, faixa, limite e filtro de tipo (NF-e e
/// resumo de NF-e) do leitor real.
/// </summary>
public sealed class FakeSapReceivedDocumentSource : ISapReceivedDocumentSource
{
    public List<SapReceivedDocumentRow> Documents { get; } = [];
    public List<SapReceivedEventRow> Events { get; } = [];
    public List<SapReceivedStatusRow> StatusHistory { get; } = [];

    /// <summary>XML por Id do documento (sem entrada = sem XML).</summary>
    public Dictionary<long, byte[]> Xmls { get; } = [];

    /// <summary>Empresas do add-on por banco do SAP.</summary>
    public Dictionary<string, HashSet<int>> Companies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsAvailable { get; set; } = true;

    /// <summary>Quando preenchida, toda leitura falha com ela.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Chamado a cada leitura, com o nome dela, antes da resposta.</summary>
    public Action<string>? OnRead { get; set; }

    public int XmlCalls { get; private set; }

    public Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct) =>
        Answer<IReadOnlySet<int>>(() => Companies.TryGetValue(sapDatabase, out var ids) ? ids.ToHashSet() : []);

    public Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        Answer(() => FirstIdSince(Documents.Select(d => (d.Id, d.DateAdd)), startDate));

    public Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        Answer(() => FirstIdSince(Events.Select(e => (e.Id, e.DateAdd)), startDate));

    public Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        Answer(() => FirstIdSince(StatusHistory.Select(s => (s.Id, s.DateAdd)), startDate));

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct) =>
        Answer<IReadOnlyList<SapReceivedDocumentRow>>(() =>
            Documents.Where(d => IsNfe(d) && d.Id > afterId).OrderBy(d => d.Id).Take(take).ToList());

    public Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct) =>
        Answer<IReadOnlyList<SapReceivedEventRow>>(() =>
            Events.Where(e => e.Id > afterId).OrderBy(e => e.Id).Take(take).ToList());

    public Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct) =>
        Answer<IReadOnlyList<SapReceivedStatusRow>>(() =>
            StatusHistory.Where(s => s.Id > afterId).OrderBy(s => s.Id).Take(take).ToList());

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        Answer<IReadOnlyList<SapReceivedDocumentRow>>(() =>
            Documents.Where(d => IsNfe(d) && ids.Contains(d.Id)).OrderBy(d => d.Id).ToList());

    public Task<byte[]?> XmlAsync(long id, CancellationToken ct)
    {
        XmlCalls++;
        return Answer(() => Xmls.GetValueOrDefault(id));
    }

    private static bool IsNfe(SapReceivedDocumentRow document) =>
        document.XmlTypeId is SapAddonReceivedCodes.XmlTypeNfe or SapAddonReceivedCodes.XmlTypeNfeSummary;

    private static long FirstIdSince(IEnumerable<(long Id, DateTime? DateAdd)> rows, DateTime startDate)
    {
        var list = rows.ToList();
        if (list.Count == 0) return 0;

        var since = list.Where(r => r.DateAdd >= startDate).Select(r => r.Id).ToList();
        return since.Count > 0 ? since.Min() : list.Max(r => r.Id) + 1;
    }

    private Task<T> Answer<T>(Func<T> read, [CallerMemberName] string name = "")
    {
        OnRead?.Invoke(name);
        return Failure is null ? Task.FromResult(read()) : Task.FromException<T>(Failure);
    }
}
