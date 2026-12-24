using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>Regras de documento repartidas pelos ajustes fiscais (GAC-1226 parte B, tarefa 1).</summary>
public class FiscalAdjustmentDocumentRulesTests
{
    [Fact]
    public void UnitPrice_refuses_when_six_decimals_do_not_close_the_amount()
    {
        var ex = Assert.Throws<DefaultException>(() => FiscalAdjustmentDocumentRules.UnitPrice(1000.00m, 30000m));
        Assert.Equal("O valor R$ 1.000,00 não fecha com a quantidade 30.000,000: com preço de 6 casas a nota sairia por " +
                     "R$ 999,99. Ajuste o valor ou emita um complemento só de valor.", ex.Message);
    }

    [Fact]
    public void UnitPrice_refuses_the_half_cent_product() =>
        Assert.Throws<DefaultException>(() => FiscalAdjustmentDocumentRules.UnitPrice(1500.04m, 15000m));

    [Fact]
    public void UnitPrice_returns_six_decimals_when_it_closes() =>
        Assert.Equal(90.000000m, FiscalAdjustmentDocumentRules.UnitPrice(900.00m, 10m));

    [Fact]
    public void Scaled_refuses_more_decimals_than_allowed()
    {
        Assert.Equal(1.50m, FiscalAdjustmentDocumentRules.Scaled(1.50m, 2, "x"));
        Assert.Equal("x", Assert.Throws<DefaultException>(() => FiscalAdjustmentDocumentRules.Scaled(1.505m, 2, "x")).Message);
    }

    [Fact]
    public void NoteNumber_prefers_the_tax_document_number()
    {
        Assert.Equal("123", FiscalAdjustmentDocumentRules.NoteNumber(new SalesInvoice { CardCode = "C0001", TaxDocumentNumber = "123", InvoiceNumber = "V1" }));
        Assert.Equal("V1", FiscalAdjustmentDocumentRules.NoteNumber(new SalesInvoice { CardCode = "C0001", InvoiceNumber = "V1" }));
    }

    private static SalesInvoice Origin(bool draft) => new()
    {
        Key = Guid.NewGuid(), CardCode = "C0001", InvoiceType = SalesInvoiceType.Normal, InvoiceStatus = InvoiceStatus.Confirmed,
        TaxDocumentNumber = "55", SapDocEntry = 10, SapDraftEntry = draft ? 9 : null,
    };

    [Fact]
    public void EnsureCitedNote_requiring_siagro_issued_refuses_without_draft()
    {
        var ex = Assert.Throws<DefaultException>(
            () => FiscalAdjustmentDocumentRules.EnsureCitedNote(Origin(draft: false), "55", requireSiagroIssued: true));
        Assert.Equal("A NF 55 não foi emitida pelo Siagro: a devolução fiscal própria precisa de nota emitida por ele.", ex.Message);
    }

    [Fact]
    public void EnsureCitedNote_not_requiring_it_passes_without_draft()
    {
        FiscalAdjustmentDocumentRules.EnsureCitedNote(Origin(draft: false), "55", requireSiagroIssued: false);
        FiscalAdjustmentDocumentRules.EnsureCitedNote(Origin(draft: true), "55", requireSiagroIssued: true);
    }
}
