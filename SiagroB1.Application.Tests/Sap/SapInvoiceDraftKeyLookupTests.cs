using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// R24: nota do esboço pelo OINV.draftKey (coluna conferida no banco real em 28/11/2026: nota 310026 → draftKey 131416).
/// </summary>
public class SapInvoiceDraftKeyLookupTests
{
    private const int DraftEntry = 131416;

    [Fact]
    public async Task Returns_the_invoice_of_the_draft_in_the_adoption_shape()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 3, 3_600_000m, serial: 198233, seriesStr: "1");

        var found = await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, "3");

        Assert.NotNull(found);
        Assert.Equal(310026, found.DocEntry);
        Assert.Equal(310026, found.DocNum);
        Assert.Equal(3_600_000m, found.DocTotal);
        Assert.Equal(198233, found.SequenceSerial);
        Assert.Equal("1", found.SeriesString);
        Assert.Empty(found.DocumentLines);
    }

    [Fact]
    public async Task Prefers_the_invoice_not_cancelled_then_the_newest_and_never_the_cancellation_document()
    {
        // O SAP efetiva de novo um esboço já efetivado (conferido em 28/11/2026): duas notas com o mesmo draftKey.
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 3, 100m, canceled: "Y");
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310030, DraftEntry, 3, 100m, canceled: "C");
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310027, DraftEntry, 3, 100m);
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310028, DraftEntry, 3, 100m);

        var found = await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, "3");

        Assert.Equal(310028, found!.DocEntry);
    }

    [Fact]
    public async Task Cancelled_original_is_returned_when_it_is_the_only_invoice()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 3, 100m, canceled: "Y");
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310030, DraftEntry, 3, 100m, canceled: "C");

        var found = await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, "3");

        Assert.Equal(310026, found!.DocEntry);
    }

    [Theory]
    [InlineData("01", 1)]
    [InlineData("3", 3)]
    public async Task Numeric_branch_code_filters_by_bplid(string branchCode, int bplId)
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 400, DraftEntry, 99, 100m);

        Assert.Null(await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, branchCode));

        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 401, DraftEntry, bplId, 100m);
        Assert.Equal(401, (await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, branchCode))!.DocEntry);
    }

    [Fact]
    public async Task Other_drafts_and_invoices_without_draft_key_are_ignored()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 1, null, 3, 100m);
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 2, DraftEntry + 1, 3, 100m);

        Assert.Null(await new SapInvoiceDraftKeyLookup(sap).FindInvoiceByDraftKeyAsync(DraftEntry, "3"));
    }
}
