using SiagroB1.Application.Services.Accounting.Offline;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Accounting.Offline;

/// <summary>
/// Contabilização off-line da devolução de venda marcada para nota (GAC-1226; decisão do cliente em 30/11/2026): sem
/// nota não há o que contabilizar; com a nota, a data do lançamento é a da nota.
/// </summary>
public class SalesReturnOfflinePostingTests
{
    private static SalesInvoice TrackedReturn(string number, Action<SalesInvoice> adjust)
    {
        var ret = InvoiceReportSeed.Sale(number, date: new DateTime(2026, 7, 28), type: SalesInvoiceType.Return);
        ret.IsNfeReturn = true;
        adjust(ret);
        return ret;
    }

    private static async Task<List<OfflinePostingEvent>> CollectAsync(IUnitOfWork db, DateTime from, DateTime to)
    {
        var list = new List<OfflinePostingEvent>();
        await foreach (var e in new SalesInvoiceOfflineSource(db).CollectAsync(from, to, null, CancellationToken.None)) list.Add(e);
        return list;
    }

    [Fact]
    public async Task Return_waiting_for_its_note_is_not_collected()
    {
        var db = await OfflinePostingSourcesTests.SeedAsync();
        db.Context.SalesInvoices.AddRange(
            TrackedReturn("D1", r => r.NfeStatus = NfeStatus.None),
            TrackedReturn("D2", r => r.NfeStatus = NfeStatus.Rejected),
            InvoiceReportSeed.Sale("S1"));
        await db.SaveChangesAsync();

        var events = await CollectAsync(db, new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        Assert.Equal(["S1"], events.Select(e => e.DocumentNumber));
    }

    [Fact]
    public async Task Return_with_its_note_is_collected_on_the_note_date()
    {
        var db = await OfflinePostingSourcesTests.SeedAsync();
        db.Context.SalesInvoices.AddRange(
            TrackedReturn("D1", r =>
            {
                r.TaxDocumentIssuedByThirdParty = true;
                r.TaxDocumentIssueDate = new DateTime(2026, 8, 3);
            }),
            TrackedReturn("D2", r =>
            {
                r.NfeStatus = NfeStatus.Authorized;
                r.NfeAuthorizedAt = new DateTime(2026, 8, 5, 11, 0, 0);
            }));
        await db.SaveChangesAsync();

        var july = await CollectAsync(db, new DateTime(2026, 7, 1), new DateTime(2026, 7, 31));
        var august = await CollectAsync(db, new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));

        Assert.Empty(july);
        Assert.Equal([("D1", new DateTime(2026, 8, 3)), ("D2", new DateTime(2026, 8, 5))],
            august.Select(e => (e.DocumentNumber, e.Date)).OrderBy(e => e.DocumentNumber).ToList());
        Assert.All(august, e => Assert.Null(e.Note));
    }
}
