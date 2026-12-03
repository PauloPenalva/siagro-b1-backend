using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Leituras do SAP para a contra-nota do produtor (GAC-1226 fatia 4): grupo do parceiro, PCH5, OWHT.</summary>
public class SapCounterNoteReaderTests
{
    private static readonly int[] Sequences = [44, 52];

    private static SapPurchaseInvoice Note(int docEntry, string card, short? seq, DateTime date, string canceled = "N") => new()
    {
        DocEntry = docEntry, DocNum = docEntry, CardCode = card, SequenceCode = seq, DocDate = date, Canceled = canceled,
    };

    private static SapPurchaseInvoiceWithholding Wt(int abs, int line, string code, decimal amount) => new()
    {
        AbsEntry = abs, LineNum = line, WTCode = code, WTAmnt = amount,
    };

    [Fact]
    public async Task PartnerGroup_reads_the_group_code_and_is_null_for_an_unknown_partner()
    {
        var sap = SapLookupTestContext.Create();
        sap.BusinessPartners.Add(new BusinessPartner { CardCode = "F008055", CardName = "PRODUTOR", GroupCode = 112 });
        await sap.SaveChangesAsync();
        var reader = new SapPurchaseInvoiceReader(sap);

        Assert.Equal((short)112, await reader.PartnerGroupAsync("F008055"));
        Assert.Null(await reader.PartnerGroupAsync("NAOEXISTE"));
    }

    [Fact]
    public async Task ReadWithholding_returns_the_codes_in_alphabetical_order_and_the_sum()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoiceWithholdings.AddRange(Wt(139139, 1, "E009", 0.25m), Wt(139139, 0, "E008", 1.65m),
            Wt(555, 0, "E010", 9m));
        await sap.SaveChangesAsync();

        var read = await new SapPurchaseInvoiceReader(sap).ReadWithholdingAsync(139139);

        Assert.Equal(["E008", "E009"], read.Codes);
        Assert.Equal(1.90m, read.Amount);
    }

    [Fact]
    public async Task ReadWithholding_without_rows_is_empty_and_zero()
    {
        var read = await new SapPurchaseInvoiceReader(SapLookupTestContext.Create()).ReadWithholdingAsync(1);

        Assert.Empty(read.Codes);
        Assert.Equal(0m, read.Amount);
    }

    [Fact]
    public async Task LastCounterNote_picks_the_latest_live_note_of_the_supplier_in_the_given_sequences()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoices.AddRange(
            Note(10, "F008055", 44, new DateTime(2026, 11, 1)),
            Note(11, "F008055", 52, new DateTime(2026, 11, 15)),
            Note(12, "F008055", 41, new DateTime(2026, 11, 28)),      // sequência fora da lista
            Note(13, "F008055", 44, new DateTime(2026, 11, 20), "Y"), // cancelada
            Note(14, "F008055", 44, new DateTime(2026, 11, 25), "C"), // estorno
            Note(15, "F999999", 44, new DateTime(2026, 11, 29)));     // outro fornecedor
        sap.SapPurchaseInvoiceWithholdings.AddRange(Wt(11, 0, "E008", 1m), Wt(10, 0, "E010", 2m), Wt(12, 0, "E026", 3m));
        await sap.SaveChangesAsync();

        var read = await new SapPurchaseInvoiceReader(sap).LastCounterNoteWithholdingAsync("F008055", Sequences);

        Assert.NotNull(read);
        Assert.Equal(["E008"], read!.Codes);
        Assert.Equal(1m, read.Amount);
    }

    [Fact]
    public async Task LastCounterNote_breaks_a_date_tie_by_the_higher_doc_entry()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoices.AddRange(Note(20, "F1", 44, new DateTime(2026, 11, 5)), Note(21, "F1", 52, new DateTime(2026, 11, 5)));
        sap.SapPurchaseInvoiceWithholdings.AddRange(Wt(20, 0, "E008", 1m), Wt(21, 0, "E009", 2m));
        await sap.SaveChangesAsync();

        var read = await new SapPurchaseInvoiceReader(sap).LastCounterNoteWithholdingAsync("F1", Sequences);

        Assert.Equal(["E009"], read!.Codes);
    }

    [Fact]
    public async Task LastCounterNote_without_any_note_is_null_and_without_withholding_is_empty()
    {
        var sap = SapLookupTestContext.Create();
        var reader = new SapPurchaseInvoiceReader(sap);
        Assert.Null(await reader.LastCounterNoteWithholdingAsync("F1", Sequences));
        Assert.Null(await reader.LastCounterNoteWithholdingAsync("F1", []));

        sap.SapPurchaseInvoices.Add(Note(30, "F1", 44, new DateTime(2026, 11, 5)));
        await sap.SaveChangesAsync();

        var read = await reader.LastCounterNoteWithholdingAsync("F1", Sequences);

        Assert.NotNull(read);
        Assert.Empty(read!.Codes);
        Assert.Equal(0m, read.Amount);
    }

    [Fact]
    public async Task ActiveWithholdingCodes_returns_only_the_active_requested_codes()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapWithholdingTaxCodes.AddRange(
            new SapWithholdingTaxCode { WTCode = "E008", WTName = "A", Rate = 1.32m, Inactive = "N" },
            new SapWithholdingTaxCode { WTCode = "E026", WTName = "B", Rate = 1m, Inactive = "Y" },
            new SapWithholdingTaxCode { WTCode = "E010", WTName = "C", Rate = 1m, Inactive = null });
        await sap.SaveChangesAsync();

        var active = await new SapPurchaseInvoiceReader(sap).ActiveWithholdingCodesAsync(["E008", "E099", "E026"]);

        Assert.Equal(["E008"], active.OrderBy(c => c));
    }
}
