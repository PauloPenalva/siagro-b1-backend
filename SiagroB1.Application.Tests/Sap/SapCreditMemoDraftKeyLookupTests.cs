using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 (devolução de venda): nota de crédito do esboço pelo ORIN.draftKey. Na base de teste do cliente a nota de
/// crédito efetivada tem draftKey = DocEntry do esboço e CANCELED 'N' (cancelada: 'Y'); a linha de estorno do SAP tem
/// CANCELED 'C' e draftKey nulo.
/// </summary>
public class SapCreditMemoDraftKeyLookupTests
{
    private const int DraftEntry = 131500;

    [Fact]
    public async Task Returns_the_credit_memo_of_the_draft_in_the_adoption_shape()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9001, DraftEntry, 1, 450_000m, serial: 198300, seriesStr: "1");

        var found = await new SapInvoiceDraftKeyLookup(sap).FindByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry);

        Assert.NotNull(found);
        Assert.Equal(9001, found.DocEntry);
        Assert.Equal(9001, found.DocNum);
        Assert.Equal(450_000m, found.DocTotal);
        Assert.False(found.TotalUnknown);
        Assert.Equal(198300, found.SequenceSerial);
        Assert.Equal("1", found.SeriesString);
    }

    [Fact]
    public async Task Reversal_row_of_a_credit_memo_is_never_returned()
    {
        // Estorno com o draftKey preenchido (não deveria acontecer no SAP real, que o deixa nulo): ignorado assim mesmo.
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9001, DraftEntry, 1, 100m, canceled: "Y");
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9005, DraftEntry, 1, 100m, canceled: "C");

        var match = await new SapInvoiceDraftKeyLookup(sap).FindAllByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry);

        Assert.Equal(9001, match!.Invoice.DocEntry);
        Assert.Empty(match.LiveDocEntries);
    }

    [Fact]
    public async Task Only_reversal_row_means_no_credit_memo()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9005, DraftEntry, 1, 100m, canceled: "C");

        Assert.Null(await new SapInvoiceDraftKeyLookup(sap).FindByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry));
    }

    [Fact]
    public async Task Two_live_credit_memos_of_the_same_draft_are_duplicates()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9001, DraftEntry, 1, 100m);
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9002, DraftEntry, 1, 100m);

        var match = await new SapInvoiceDraftKeyLookup(sap).FindAllByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry);

        Assert.Equal(9002, match!.Invoice.DocEntry);
        Assert.Equal([9001, 9002], match.LiveDocEntries);
    }

    [Fact]
    public async Task Credit_memo_is_never_found_when_asking_for_the_invoice_of_a_draft()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9001, DraftEntry, 1, 100m);
        var lookup = new SapInvoiceDraftKeyLookup(sap);

        Assert.Null(await lookup.FindInvoiceByDraftKeyAsync(DraftEntry));
        Assert.Null(await lookup.FindByDraftKeyAsync(SapMarketingDocument.Invoice, DraftEntry));
    }

    [Fact]
    public async Task Invoice_is_never_found_when_asking_for_the_credit_memo_of_a_draft()
    {
        using var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 1, 100m);
        var lookup = new SapInvoiceDraftKeyLookup(sap);

        Assert.Null(await lookup.FindByDraftKeyAsync(SapMarketingDocument.CreditMemo, DraftEntry));
        Assert.Equal(310026, (await lookup.FindByDraftKeyAsync(SapMarketingDocument.Invoice, DraftEntry))!.DocEntry);
    }

    [Fact]
    public async Task Invoice_kind_goes_through_the_overridable_invoice_lookup()
    {
        // As falhas simuladas dos testes antigos sobrescrevem FindInvoicesByDraftKeyAsync: a nota de saída passa por ele.
        var lookup = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lookup.FindAllByDraftKeyAsync(SapMarketingDocument.Invoice, DraftEntry));
        Assert.Equal(1, lookup.Calls);
    }
}
