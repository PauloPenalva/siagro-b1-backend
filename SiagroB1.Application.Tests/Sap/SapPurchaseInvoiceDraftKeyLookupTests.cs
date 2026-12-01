using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 3: nota de entrada de terceiro (OPCH) do esboço pelo OPCH.draftKey. Na base de teste do cliente a nota
/// efetivada tem draftKey = DocEntry do esboço; a linha de estorno (CANCELED 'C') tem draftKey nulo e repete Serial,
/// SeriesStr e Comments da original.
/// </summary>
public class SapPurchaseInvoiceDraftKeyLookupTests
{
    private const int DraftEntry = 131430;

    private static async Task AddPurchaseInvoiceAsync(SapErpDbContext sap, int docEntry, int? draftKey, decimal? total,
        string canceled = "N", int? serial = 992115, string? seriesStr = "7")
    {
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, DraftKey = draftKey, BPLId = 3, DocTotal = total, Serial = serial,
            SeriesStr = seriesStr, Canceled = canceled, CardCode = "F022920", Model = "39",
        });
        await sap.SaveChangesAsync();
    }

    [Fact]
    public async Task Returns_the_purchase_invoice_of_the_draft_in_the_adoption_shape()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7001, DraftEntry, 1_234.5m);

        var found = await new SapInvoiceDraftKeyLookup(sap).FindByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry);

        Assert.NotNull(found);
        Assert.Equal(7001, found.DocEntry);
        Assert.Equal(7001, found.DocNum);
        Assert.Equal(1_234.5m, found.DocTotal);
        Assert.False(found.TotalUnknown);
        Assert.Equal(992115, found.SequenceSerial);
        Assert.Equal("7", found.SeriesString);
    }

    [Fact]
    public async Task Reversal_row_of_a_purchase_invoice_is_never_returned()
    {
        // Estorno com o draftKey preenchido (o SAP real o deixa nulo): ignorado assim mesmo.
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7001, DraftEntry, 100m, canceled: "Y");
        await AddPurchaseInvoiceAsync(sap, 7005, DraftEntry, 100m, canceled: "C");

        var match = await new SapInvoiceDraftKeyLookup(sap).FindAllByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry);

        Assert.Equal(7001, match!.Invoice.DocEntry);
        Assert.Empty(match.LiveDocEntries);
        Assert.False(match.HasDuplicates);
    }

    [Fact]
    public async Task Only_reversal_row_means_no_purchase_invoice()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7005, DraftEntry, 100m, canceled: "C");

        Assert.Null(await new SapInvoiceDraftKeyLookup(sap).FindPurchaseInvoicesByDraftKeyAsync(DraftEntry));
    }

    [Fact]
    public async Task Two_live_purchase_invoices_of_the_same_draft_are_duplicates()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7001, DraftEntry, 100m);
        await AddPurchaseInvoiceAsync(sap, 7002, DraftEntry, 100m);

        var match = await new SapInvoiceDraftKeyLookup(sap).FindAllByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry);

        Assert.True(match!.HasDuplicates);
        Assert.Equal(7002, match.Invoice.DocEntry);
        Assert.Equal([7001, 7002], match.LiveDocEntries);
    }

    [Fact]
    public async Task Null_total_reads_as_unknown_total()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7001, DraftEntry, null);

        var found = await new SapInvoiceDraftKeyLookup(sap).FindByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry);

        Assert.True(found!.TotalUnknown);
    }

    [Fact]
    public async Task Sales_invoice_and_credit_memo_of_the_same_draft_number_are_never_the_purchase_invoice()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 1, 100m);
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9001, DraftEntry, 1, 100m);

        Assert.Null(await new SapInvoiceDraftKeyLookup(sap).FindByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry));
    }

    [Fact]
    public async Task Purchase_invoice_is_never_found_when_asking_for_the_sales_documents_of_a_draft()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await AddPurchaseInvoiceAsync(sap, 7001, DraftEntry, 100m);
        var lookup = new SapInvoiceDraftKeyLookup(sap);

        Assert.Null(await lookup.FindByDraftKeyAsync(SapMarketingDocument.Invoice, DraftEntry));
        Assert.Null(await lookup.FindByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry));
    }

    [Fact]
    public async Task Purchase_invoice_kind_goes_through_the_overridable_purchase_lookup()
    {
        var lookup = new FailingPurchaseLookup(new InvalidOperationException("SQL fora do ar"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lookup.FindAllByDraftKeyAsync(SapMarketingDocument.PurchaseInvoice, DraftEntry));
        Assert.Equal(1, lookup.Calls);
    }

    private sealed class FailingPurchaseLookup(Exception error) : SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb())
    {
        public int Calls { get; private set; }

        public override Task<SapDraftKeyMatch?> FindPurchaseInvoicesByDraftKeyAsync(int draftEntry, CancellationToken ct = default)
        {
            Calls++;
            throw error;
        }
    }
}
