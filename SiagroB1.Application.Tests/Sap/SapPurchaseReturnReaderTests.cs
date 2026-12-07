using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Leituras do SAP da devolução de compra (GAC-1226 fatia 5): ORPC/RPC1/RPC4/RPC5, linhas da OPCH e saldo devolvido.</summary>
public class SapPurchaseReturnReaderTests
{
    private const int Origin = 139151;

    private static SapPurchaseCreditNote Orpc(int docEntry, int? baseEntry = null, string canceled = "N", int? draftKey = null) =>
        new() { DocEntry = docEntry, DocNum = docEntry + 10, DocDate = new DateTime(2026, 12, 1), CardCode = "F1", Canceled = canceled,
            DraftKey = draftKey, DocTotal = 100m, Serial = 77, SeriesStr = "1", BaseEntry = baseEntry, BaseType = baseEntry is null ? null : 18 };

    private static SapPurchaseCreditNoteLine Rpc1(int docEntry, int line, int? baseType, int? baseEntry, int? baseLine, decimal qty) =>
        new() { DocEntry = docEntry, LineNum = line, ItemCode = "SOJA", Quantity = qty, LineTotal = qty * 2, BaseType = baseType,
            BaseEntry = baseEntry, BaseLine = baseLine };

    private static (SapPurchaseInvoiceReader Reader, SiagroB1.Infra.Context.SapErpDbContext Sap) Create(
        Action<SiagroB1.Infra.Context.SapErpDbContext> seed)
    {
        var sap = SapLookupTestContext.Create();
        seed(sap);
        sap.SaveChanges();
        return (new SapPurchaseInvoiceReader(sap), sap);
    }

    [Fact]
    public async Task Find_by_doc_entry_reads_each_table_by_its_own_kind()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 1687, DocNum = 1, CardCode = "OPCH-CARD", Canceled = "N" });
            s.SapPurchaseCreditNotes.Add(Orpc(1687));
            s.SapPurchaseCreditNotes.Add(Orpc(1688));
        });
        using var _ = sap;

        var credit = await reader.FindByDocEntryAsync(SapMarketingDocument.PurchaseCreditNote, 1687);
        var invoice = await reader.FindByDocEntryAsync(SapMarketingDocument.PurchaseInvoice, 1687);
        var legacy = await reader.FindByDocEntryAsync(1687);
        var onlyCredit = await reader.FindByDocEntryAsync(SapMarketingDocument.PurchaseCreditNote, 1688);
        var notInvoice = await reader.FindByDocEntryAsync(SapMarketingDocument.PurchaseInvoice, 1688);

        Assert.Equal("F1", credit!.CardCode);
        Assert.Equal("OPCH-CARD", invoice!.CardCode);
        Assert.Equal("OPCH-CARD", legacy!.CardCode);
        Assert.NotNull(onlyCredit);
        Assert.Null(notInvoice);
    }

    [Fact]
    public async Task Find_by_doc_entries_reads_credit_notes_only_from_orpc()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 5, DocNum = 1, CardCode = "OPCH-CARD" });
            s.SapPurchaseCreditNotes.AddRange(Orpc(5), Orpc(6));
        });
        using var _ = sap;

        var rows = await reader.FindByDocEntriesAsync(SapMarketingDocument.PurchaseCreditNote, [5, 6, 7]);

        Assert.Equal([5, 6], rows.Select(r => r.DocEntry).Order());
        Assert.All(rows, r => Assert.Equal("F1", r.CardCode));
    }

    [Fact]
    public async Task Unsupported_kind_is_rejected()
    {
        var (reader, sap) = Create(_ => { });
        using var _ = sap;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.FindByDocEntryAsync(SapMarketingDocument.Invoice, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.FindByDocEntriesAsync(SapMarketingDocument.CreditMemo, [1]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadLineTaxesAsync(SapMarketingDocument.Invoice, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadLineAmountsAsync(SapMarketingDocument.Invoice, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadWithholdingAsync(SapMarketingDocument.Invoice, 1));
    }

    [Fact]
    public async Task Line_taxes_and_amounts_of_a_credit_note_come_from_rpc1_and_rpc4()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapSalesTaxTypes.Add(new SapSalesTaxType { AbsId = 1, Name = "ICMS" });
            s.SapPurchaseCreditNoteLines.Add(new SapPurchaseCreditNoteLine { DocEntry = 9, LineNum = 0, ItemCode = "SOJA", Quantity = 10,
                LineTotal = 500, TaxCode = "T1", CfopCode = "2202", CstCode = "0.00",
                CstPis = "50", CstCofins = "51" });
            s.SapPurchaseCreditNoteLineTaxes.Add(new SapPurchaseCreditNoteLineTax { DocEntry = 9, LineNum = 0, StaType = 1, StaCode = "ICMS",
                BaseSum = 500, TaxRate = 12, TaxSum = 60 });
            // Mesmo DocEntry nas tabelas da OPCH: nunca é lido para a nota de crédito.
            s.SapPurchaseInvoiceLines.Add(new SapPurchaseInvoiceLine { DocEntry = 9, LineNum = 0, ItemCode = "OUTRO", Quantity = 1, LineTotal = 1 });
        });
        using var _ = sap;

        var taxes = await reader.ReadLineTaxesAsync(SapMarketingDocument.PurchaseCreditNote, 9);
        var amounts = await reader.ReadLineAmountsAsync(SapMarketingDocument.PurchaseCreditNote, 9);

        var line = Assert.Single(taxes);
        Assert.Equal("SOJA", line.ItemCode);
        Assert.Equal("2202", line.Cfop);
        Assert.Equal(("50", "51"), (line.CstPis, line.CstCofins));
        Assert.Equal(new SapTaxAmount(500m, 12m, 60m), line.Icms);
        Assert.Equal(10m, line.Quantity);
        var amount = Assert.Single(amounts);
        Assert.Equal(("SOJA", 500m), (amount.ItemCode, amount.LineTotal));
    }

    [Fact]
    public async Task Withholding_of_a_credit_note_comes_from_rpc5_and_the_origin_from_pch5()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseCreditNoteWithholdings.AddRange(
                new SapPurchaseCreditNoteWithholding { AbsEntry = 9, LineNum = 0, WTCode = "E009", WTAmnt = 3m },
                new SapPurchaseCreditNoteWithholding { AbsEntry = 9, LineNum = 1, WTCode = "E008", WTAmnt = 2m });
            s.SapPurchaseInvoiceWithholdings.Add(new SapPurchaseInvoiceWithholding { AbsEntry = 9, LineNum = 0, WTCode = "X001", WTAmnt = 99m });
        });
        using var _ = sap;

        var credit = await reader.ReadWithholdingAsync(SapMarketingDocument.PurchaseCreditNote, 9);
        var origin = await reader.ReadWithholdingAsync(SapMarketingDocument.PurchaseInvoice, 9);
        var legacy = await reader.ReadWithholdingAsync(9);

        Assert.Equal(["E008", "E009"], credit.Codes);
        Assert.Equal(5m, credit.Amount);
        Assert.Equal(["X001"], origin.Codes);
        Assert.Equal(99m, legacy.Amount);
    }

    [Fact]
    public async Task Base_lines_of_the_origin_come_from_pch1_ordered_by_line()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseInvoiceLines.AddRange(
                new SapPurchaseInvoiceLine { DocEntry = Origin, LineNum = 2, ItemCode = "MILHO", Quantity = 5, Usage = 15 },
                new SapPurchaseInvoiceLine { DocEntry = Origin, LineNum = 0, ItemCode = "SOJA", Quantity = 100 },
                new SapPurchaseInvoiceLine { DocEntry = 1, LineNum = 0, ItemCode = "FORA", Quantity = 1 });
        });
        using var _ = sap;

        var lines = await reader.ReadBaseLinesAsync(Origin);

        Assert.Equal([new SapPurchaseBaseLine(0, "SOJA", 100m, null), new SapPurchaseBaseLine(2, "MILHO", 5m, 15)], lines);
    }

    [Fact]
    public async Task Returned_in_sap_sums_live_foreign_credit_notes_by_base_line()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseCreditNotes.AddRange(
                Orpc(1, Origin),                  // viva, por fora: conta
                Orpc(2, Origin, canceled: "Y"),   // cancelada: ignorada
                Orpc(3, Origin),                  // do Siagro: excluída
                Orpc(4, 555),                     // de outra OPCH: ignorada
                Orpc(5, Origin));                 // linha de outro tipo de base: ignorada
            s.SapPurchaseCreditNoteLines.AddRange(
                Rpc1(1, 0, 18, Origin, 0, 40m),
                Rpc1(2, 0, 18, Origin, 0, 7m),
                Rpc1(3, 0, 18, Origin, 0, 11m),
                Rpc1(4, 0, 18, 555, 0, 13m),
                Rpc1(5, 0, 13, Origin, 0, 17m));
        });
        using var _ = sap;

        var returned = await reader.ReturnedInSapByBaseLineAsync(Origin, [3]);

        Assert.Equal(new Dictionary<int, decimal> { [0] = 40m }, returned);
    }

    [Fact]
    public async Task Returned_in_sap_groups_by_line_and_is_empty_without_returns()
    {
        var (reader, sap) = Create(s =>
        {
            s.SapPurchaseCreditNotes.AddRange(Orpc(1, Origin), Orpc(2, Origin));
            s.SapPurchaseCreditNoteLines.AddRange(
                Rpc1(1, 0, 18, Origin, 0, 10m), Rpc1(1, 1, 18, Origin, 2, 4m), Rpc1(2, 0, 18, Origin, 0, 5m));
        });
        using var _ = sap;

        var returned = await reader.ReturnedInSapByBaseLineAsync(Origin, []);
        var none = await reader.ReturnedInSapByBaseLineAsync(999, []);

        Assert.Equal(new Dictionary<int, decimal> { [0] = 15m, [2] = 4m }, returned);
        Assert.Empty(none);
    }

    /// <summary>Carry da Task 1: o esboço da devolução é achado em ORPC (nunca em OPCH) pelo draftKey, sem o estorno 'C'.</summary>
    [Fact]
    public async Task Draft_key_lookup_of_a_purchase_return_reads_orpc_only()
    {
        var (_, sap) = Create(s =>
        {
            s.SapPurchaseCreditNotes.AddRange(Orpc(20, draftKey: 321), Orpc(21, draftKey: 321, canceled: "C"));
            s.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 99, DocNum = 1, DraftKey = 555, Canceled = "N" });
        });
        using var _ = sap;
        var lookup = new SapInvoiceDraftKeyLookup(sap);

        var found = await lookup.FindByDraftKeyAsync(SapMarketingDocument.PurchaseCreditNote, 321);
        var inInvoices = await lookup.FindByDraftKeyAsync(SapMarketingDocument.PurchaseCreditNote, 555);

        Assert.Equal(20, found!.DocEntry);
        Assert.Null(inInvoices);
    }
}
