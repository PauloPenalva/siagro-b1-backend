using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 3: leitura da nota de entrada do SAP (OPCH/PCH1/PCH4) e do cadastro que o lançamento consulta (OUSG,
/// OITM). Banco do SAP em memória; nenhum teste fala com o SAP.
/// </summary>
public class SapPurchaseInvoiceReaderTests
{
    private const string Supplier = "F022920";
    private const int Number = 992115;

    private const int IcmsType = 1;
    private const int IpiType = 2;
    private const int PisType = 3;
    private const int CofinsType = 4;

    private static SapPurchaseInvoice Note(int docEntry, string? canceled = "N", string cardCode = Supplier,
        int? serial = Number, string? seriesStr = "7", string? model = "39", int? draftKey = null, decimal? total = 1000m) =>
        new()
        {
            DocEntry = docEntry, DocNum = docEntry + 100_000, CardCode = cardCode, Serial = serial, SeriesStr = seriesStr,
            Model = model, Canceled = canceled, DraftKey = draftKey, DocTotal = total, BPLId = 3,
            DocDate = new DateTime(2026, 11, 28), TaxDate = new DateTime(2026, 11, 27),
            UpdateDate = new DateTime(2026, 11, 29),
        };

    private static async Task<SapLookupTestContext> WithNotesAsync(params SapPurchaseInvoice[] notes)
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoices.AddRange(notes);
        await sap.SaveChangesAsync();
        return sap;
    }

    // ---------- duplicidade: nota viva do fornecedor com o mesmo número e série ----------

    [Fact]
    public async Task Finds_the_live_note_of_the_supplier_comparing_series_without_leading_zeros()
    {
        using var sap = await WithNotesAsync(Note(5001, draftKey: 131430));

        var found = await new SapPurchaseInvoiceReader(sap).FindLiveBySupplierNoteAsync(Supplier, Number, "007");

        var note = Assert.Single(found);
        Assert.Equal(5001, note.DocEntry);
        Assert.Equal(105001, note.DocNum);
        Assert.Equal("N", note.Canceled);
        Assert.True(note.IsLive);
        Assert.Equal(1000m, note.DocTotal);
        Assert.Equal(131430, note.DraftKey);
        Assert.Equal(Number, note.Serial);
        Assert.Equal("7", note.SeriesStr);
        Assert.Equal(new DateTime(2026, 11, 29), note.UpdateDate);
    }

    [Fact]
    public async Task Stored_series_with_leading_zeros_also_matches()
    {
        using var sap = await WithNotesAsync(Note(5001, seriesStr: "007"));

        var found = await new SapPurchaseInvoiceReader(sap).FindLiveBySupplierNoteAsync(Supplier, Number, "7");

        Assert.Equal(5001, Assert.Single(found).DocEntry);
    }

    [Fact]
    public async Task Cancelled_note_and_its_reversal_row_are_never_a_duplicate()
    {
        // A linha de estorno repete Serial/SeriesStr da original (base de teste) e tem draftKey nulo.
        using var sap = await WithNotesAsync(Note(5001, canceled: "Y", draftKey: 131430), Note(5002, canceled: "C"));

        Assert.Empty(await new SapPurchaseInvoiceReader(sap).FindLiveBySupplierNoteAsync(Supplier, Number, "7"));
    }

    [Fact]
    public async Task Other_supplier_number_series_or_model_is_not_the_note()
    {
        using var sap = await WithNotesAsync(
            Note(5001, cardCode: "F000001"),
            Note(5002, serial: Number + 1),
            Note(5003, seriesStr: "8"),
            Note(5004, model: "46"),
            Note(5005, model: null));

        Assert.Empty(await new SapPurchaseInvoiceReader(sap).FindLiveBySupplierNoteAsync(Supplier, Number, "7"));
    }

    [Fact]
    public async Task Two_live_notes_of_the_same_supplier_note_are_both_returned()
    {
        using var sap = await WithNotesAsync(Note(5002), Note(5001), Note(5003, canceled: "Y"));

        var found = await new SapPurchaseInvoiceReader(sap).FindLiveBySupplierNoteAsync(Supplier, Number, "7");

        Assert.Equal([5001, 5002], found.Select(n => n.DocEntry));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("N", true)]
    [InlineData("Y", false)]
    [InlineData("C", false)]
    public void Only_not_cancelled_is_live(string? canceled, bool live) =>
        Assert.Equal(live, new SapPurchaseInvoiceRef(1, 1, canceled, null, null, null, null, null).IsLive);

    // ---------- por DocEntry ----------

    [Fact]
    public async Task Finds_by_doc_entry_including_cancelled_ones()
    {
        using var sap = await WithNotesAsync(Note(5001, canceled: "Y"), Note(5002));
        var reader = new SapPurchaseInvoiceReader(sap);

        var cancelled = await reader.FindByDocEntryAsync(5001);

        Assert.NotNull(cancelled);
        Assert.False(cancelled.IsLive);
        Assert.Null(await reader.FindByDocEntryAsync(9999));
    }

    [Fact]
    public async Task Finds_by_many_doc_entries_across_batches()
    {
        var notes = Enumerable.Range(1, 1_005).Select(i => Note(i)).ToArray();
        using var sap = await WithNotesAsync(notes);
        var wanted = Enumerable.Range(1, 1_010).Append(3).ToList();

        var found = await new SapPurchaseInvoiceReader(sap).FindByDocEntriesAsync(wanted);

        Assert.Equal(1_005, found.Count);
        Assert.Equal(Enumerable.Range(1, 1_005), found.Select(n => n.DocEntry).Order());
        Assert.Empty(await new SapPurchaseInvoiceReader(sap).FindByDocEntriesAsync([]));
    }

    // ---------- nota viva com a chave de acesso (revisão final, Important 1) ----------

    private const string ProducerKey = "35261112345678000199550010000003361000003361";

    private static SapPurchaseInvoice Keyed(int docEntry, string? canceled = "N", string cardCode = Supplier,
        string? accessKey = ProducerKey)
    {
        var note = Note(docEntry, canceled, cardCode);
        note.AccessKey = accessKey;
        return note;
    }

    [Fact]
    public async Task Live_note_with_the_access_key_of_the_supplier_is_found_ignoring_cancelled_and_reversal_rows()
    {
        using var sap = await WithNotesAsync(Keyed(5001, canceled: "Y"), Keyed(5002, canceled: "C"), Keyed(5004),
            Keyed(5003));

        var found = await new SapPurchaseInvoiceReader(sap).LiveByAccessKeyAsync(Supplier, ProducerKey);

        Assert.NotNull(found);
        Assert.Equal((5003, 105003), (found.DocEntry, found.DocNum));
    }

    /// <summary>CANCELED nulo é nota viva, como no resto do leitor.</summary>
    [Fact]
    public async Task Note_with_null_canceled_and_the_access_key_is_live()
    {
        using var sap = await WithNotesAsync(Keyed(5001, canceled: null), Keyed(5002, canceled: "Y"), Keyed(5003));
        var reader = new SapPurchaseInvoiceReader(sap);

        Assert.Equal(5001, (await reader.LiveByAccessKeyAsync(Supplier, ProducerKey))?.DocEntry);
        Assert.Equal([5001, 5003], (await reader.AllLiveByAccessKeyAsync(Supplier, ProducerKey)).Select(n => n.DocEntry));
    }

    [Fact]
    public async Task Other_supplier_other_key_or_cancelled_only_finds_nothing()
    {
        using var sap = await WithNotesAsync(Keyed(5001, cardCode: "F000001"), Keyed(5002, accessKey: "1" + ProducerKey[1..]),
            Keyed(5003, canceled: "Y"), Keyed(5004, accessKey: null));

        Assert.Null(await new SapPurchaseInvoiceReader(sap).LiveByAccessKeyAsync(Supplier, ProducerKey));
    }

    [Fact]
    public async Task The_excepted_doc_entry_is_not_the_live_note_with_the_key()
    {
        using var sap = await WithNotesAsync(Keyed(5001));
        var reader = new SapPurchaseInvoiceReader(sap);

        Assert.Null(await reader.LiveByAccessKeyAsync(Supplier, ProducerKey, exceptDocEntry: 5001));
        Assert.Equal(5001, (await reader.LiveByAccessKeyAsync(Supplier, ProducerKey, exceptDocEntry: 9999))?.DocEntry);
    }

    // ---------- imposto por linha ----------

    private static async Task<SapLookupTestContext> WithTaxedNoteAsync()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapSalesTaxTypes.AddRange(
            new SapSalesTaxType { AbsId = IcmsType, Name = "ICMS" },
            new SapSalesTaxType { AbsId = IpiType, Name = "IPI" },
            new SapSalesTaxType { AbsId = PisType, Name = "pis" },
            new SapSalesTaxType { AbsId = CofinsType, Name = "COFINS" });
        sap.SapPurchaseInvoices.Add(Note(5001));
        sap.SapPurchaseInvoiceLines.AddRange(
            new SapPurchaseInvoiceLine
            {
                DocEntry = 5001, LineNum = 0, ItemCode = "SOJA", Quantity = 10_000m, LineTotal = 1000m,
                TaxCode = "1102-F01", CfopCode = "1102", CstCode = "0.51", CstPis = "50", CstCofins = "51",
            },
            new SapPurchaseInvoiceLine { DocEntry = 5001, LineNum = 1, ItemCode = "MILHO", Quantity = 1m, LineTotal = 10m },
            // Linha de outra nota: nunca entra.
            new SapPurchaseInvoiceLine { DocEntry = 5002, LineNum = 0, ItemCode = "SOJA", Quantity = 1m, LineTotal = 1m });
        sap.SapPurchaseInvoiceLineTaxes.AddRange(
            Tax(5001, 0, IcmsType, 12m, 1000m, 120m),
            Tax(5001, 0, IpiType, 5m, 1000m, 50m),
            Tax(5001, 0, PisType, 1.65m, 1000m, 16.5m),
            Tax(5001, 0, CofinsType, 7.6m, 1000m, 76m),
            Tax(5002, 1, IcmsType, 18m, 1m, 0.18m));
        await sap.SaveChangesAsync();
        return sap;
    }

    private static SapPurchaseInvoiceLineTax Tax(int docEntry, int lineNum, int staType, decimal rate, decimal baseSum,
        decimal taxSum, string? staCode = null) =>
        new()
        {
            DocEntry = docEntry, LineNum = lineNum, StaType = staType, TaxRate = rate, BaseSum = baseSum, TaxSum = taxSum,
            StaCode = staCode ?? $"T{staType}",
        };

    [Fact]
    public async Task Reads_icms_pis_and_cofins_per_line_leaving_other_taxes_out()
    {
        using var sap = await WithTaxedNoteAsync();

        var lines = await new SapPurchaseInvoiceReader(sap).ReadLineTaxesAsync(5001);

        Assert.Equal([0, 1], lines.Select(l => l.LineNum));
        var first = lines[0];
        Assert.Equal("SOJA", first.ItemCode);
        Assert.Equal("1102-F01", first.TaxCode);
        Assert.Equal("1102", first.Cfop);
        Assert.Equal("0.51", first.CstIcms);
        Assert.Equal("50", first.CstPis);
        Assert.Equal("51", first.CstCofins);
        Assert.Equal(new SapTaxAmount(1000m, 12m, 120m), first.Icms);
        Assert.Equal(new SapTaxAmount(1000m, 1.65m, 16.5m), first.Pis);
        Assert.Equal(new SapTaxAmount(1000m, 7.6m, 76m), first.Cofins);
    }

    [Fact]
    public async Task Line_without_taxes_reads_three_zeros()
    {
        using var sap = await WithTaxedNoteAsync();

        var line = (await new SapPurchaseInvoiceReader(sap).ReadLineTaxesAsync(5001))[1];

        Assert.Equal("MILHO", line.ItemCode);
        Assert.Equal(default, line.Icms);
        Assert.Equal(default, line.Pis);
        Assert.Equal(default, line.Cofins);
    }

    [Fact]
    public async Task More_than_one_row_of_the_same_tax_sums_base_and_value_keeping_the_first_rate()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapSalesTaxTypes.AddRange(
            new SapSalesTaxType { AbsId = IcmsType, Name = "ICMS" },
            new SapSalesTaxType { AbsId = 9, Name = "ICMS" });
        sap.SapPurchaseInvoiceLines.Add(new SapPurchaseInvoiceLine { DocEntry = 5001, LineNum = 0, ItemCode = "SOJA" });
        sap.SapPurchaseInvoiceLineTaxes.AddRange(
            Tax(5001, 0, 9, 7m, 200m, 14m),
            Tax(5001, 0, IcmsType, 12m, 1000m, 120m));
        await sap.SaveChangesAsync();

        var line = Assert.Single(await new SapPurchaseInvoiceReader(sap).ReadLineTaxesAsync(5001));

        Assert.Equal(new SapTaxAmount(1200m, 12m, 134m), line.Icms);
        sap.Dispose();
    }

    [Fact]
    public async Task Unknown_note_reads_no_lines()
    {
        using var sap = await WithTaxedNoteAsync();

        Assert.Empty(await new SapPurchaseInvoiceReader(sap).ReadLineTaxesAsync(9999));
    }

    // ---------- cadastro: utilização sem cobrança e unidade de estoque ----------

    [Fact]
    public async Task Free_of_charge_usages_are_the_requested_ones_flagged_y()
    {
        using var sap = SapLookupTestContext.Create();
        sap.Usages.AddRange(
            new Usage { Code = 47, Name = "Compra", FreeOfChargeBP = "N" },
            new Usage { Code = 56, Name = "Remessa", FreeOfChargeBP = "Y" },
            new Usage { Code = 60, Name = "Outra remessa", FreeOfChargeBP = "Y" },
            new Usage { Code = 61, Name = "Sem marca" });
        await sap.SaveChangesAsync();
        var reader = new SapPurchaseInvoiceReader(sap);

        Assert.Equal(new HashSet<int> { 56 }, await reader.FreeOfChargeUsagesAsync([47, 56, 61]));
        Assert.Empty(await reader.FreeOfChargeUsagesAsync([]));
    }

    [Fact]
    public async Task Inventory_units_come_by_item_and_unknown_item_is_left_out()
    {
        using var sap = SapLookupTestContext.Create();
        sap.Items.AddRange(
            new Item { ItemCode = "SOJA", ItemName = "Soja em grãos", InventoryUom = "KG" },
            new Item { ItemCode = "SERV", ItemName = "Serviço" });
        await sap.SaveChangesAsync();
        var reader = new SapPurchaseInvoiceReader(sap);

        var units = await reader.InventoryUomsAsync(["SOJA", "SERV", "NAOEXISTE"]);

        Assert.Equal(2, units.Count);
        Assert.Equal("KG", units["SOJA"]);
        Assert.Null(units["SERV"]);
        Assert.False(units.ContainsKey("NAOEXISTE"));
        Assert.Empty(await reader.InventoryUomsAsync([]));
    }

    // ---------- adoção da nota que o fiscal já lançou (GAC-1226 A2) ----------

    [Fact]
    public async Task FindAdoptable_returns_branch_and_access_key()
    {
        const string accessKey = "35261112345678000199550070009921151000003361";
        var note = Note(5001, draftKey: 131430);
        note.AccessKey = accessKey;
        using var sap = await WithNotesAsync(note);

        var found = await new SapPurchaseInvoiceReader(sap).FindAdoptableAsync(5001);

        Assert.Equal(new SapAdoptableNote(5001, 105001, "N", Supplier, 3, Number, "7", 1000m, new DateTime(2026, 11, 28),
            accessKey), found);
        Assert.True(found!.IsLive);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("N", true)]
    [InlineData("Y", false)]
    [InlineData("C", false)]
    public async Task FindAdoptable_returns_cancelled_notes_as_not_live(string? canceled, bool live)
    {
        using var sap = await WithNotesAsync(Note(5001, canceled: canceled!));

        var found = await new SapPurchaseInvoiceReader(sap).FindAdoptableAsync(5001);

        Assert.Equal(live, found!.IsLive);
    }

    [Fact]
    public async Task FindAdoptable_returns_null_for_missing()
    {
        using var sap = await WithNotesAsync(Note(5001));

        Assert.Null(await new SapPurchaseInvoiceReader(sap).FindAdoptableAsync(5002));
    }

    [Fact]
    public async Task ReadAdoptableLines_returns_unit_price_and_usage_in_line_order()
    {
        using var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoiceLines.AddRange(
            new SapPurchaseInvoiceLine { DocEntry = 5001, LineNum = 1 },
            new SapPurchaseInvoiceLine
            {
                DocEntry = 5001, LineNum = 0, ItemCode = "TRIGO", Description = "TRIGO EM GRAOS", Quantity = 1000m,
                Price = 1.5m, LineTotal = 1500m, UnitOfMeasure = "KG", Usage = 47,
            },
            new SapPurchaseInvoiceLine { DocEntry = 5002, LineNum = 0, ItemCode = "MILHO" });
        await sap.SaveChangesAsync();

        var lines = await new SapPurchaseInvoiceReader(sap).ReadAdoptableLinesAsync(5001);

        Assert.Equal(
            [
                new SapAdoptableLine(0, "TRIGO", "TRIGO EM GRAOS", 1000m, 1.5m, 1500m, "KG", 47),
                new SapAdoptableLine(1, null, null, 0m, 0m, 0m, null, null),
            ],
            lines);
    }

    /// <summary>GAC-1226 parte B: a marca da NF mãe; nula nas linhas antigas.</summary>
    [Theory]
    [InlineData("Y", true)]
    [InlineData("N", false)]
    [InlineData(null, false)]
    public async Task FindAdoptable_reads_the_reserve_flag(string? flag, bool reserve)
    {
        var note = Note(5001);
        note.IsReserve = flag;
        using var sap = await WithNotesAsync(note);

        Assert.Equal(reserve, (await new SapPurchaseInvoiceReader(sap).FindAdoptableAsync(5001))!.IsReserve);
    }

    [Fact]
    public async Task ReadAdoptableLines_returns_the_cfop()
    {
        using var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoiceLines.Add(new SapPurchaseInvoiceLine { DocEntry = 5001, LineNum = 0, CfopCode = "1117" });
        await sap.SaveChangesAsync();

        Assert.Equal("1117", Assert.Single(await new SapPurchaseInvoiceReader(sap).ReadAdoptableLinesAsync(5001)).Cfop);
    }

    [Fact]
    public async Task ReadNoteReferences_returns_only_purchase_invoices_of_the_note_in_line_order()
    {
        using var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoiceReferences.AddRange(
            new SapPurchaseInvoiceReference { DocEntry = 5001, LineNum = 2, RefType = "B", RefDocEntr = 44, RefObjType = "18" },
            new SapPurchaseInvoiceReference { DocEntry = 5001, LineNum = 2, RefType = "A", RefDocEntr = 42, RefObjType = "18" },
            new SapPurchaseInvoiceReference { DocEntry = 5001, LineNum = 0, RefType = "A", RefDocEntr = 40, RefObjType = "13" },
            new SapPurchaseInvoiceReference { DocEntry = 5001, LineNum = 1, RefType = "A", RefObjType = "18", RefAccKey = " KEY -\u00A0B\t", AccessKey = "KEY-A" },
            new SapPurchaseInvoiceReference { DocEntry = 5002, LineNum = 0, RefType = "A", RefDocEntr = 43, RefObjType = "18" });
        await sap.SaveChangesAsync();

        var references = await new SapPurchaseInvoiceReader(sap).ReadNoteReferencesAsync(5001);

        Assert.Equal([(1, null), (2, 42), (2, 44)], references.Select(r => (r.LineNum, r.DocEntry)));
        Assert.Equal(["KEY-B", "KEY-A"], references[0].AccessKeys);
        Assert.Empty(references[1].AccessKeys);
    }
}
