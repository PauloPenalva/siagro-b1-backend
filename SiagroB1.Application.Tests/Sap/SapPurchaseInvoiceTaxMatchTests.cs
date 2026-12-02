using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Revisão final BE-I3(b): o imposto lido do SAP casava com as linhas do documento só pela POSIÇÃO. Linha removida e
/// recriada muda a ordem (a adoção casa como multiconjunto e aceita), e o aviso "use Atualizar situação" nunca saía. Sem
/// casar pela posição, casa por (item, quantidade, total da linha).
/// </summary>
public class SapPurchaseInvoiceTaxMatchTests
{
    private static PurchaseInvoiceItem Line(string item, decimal quantity, decimal price) =>
        new() { Key = Guid.NewGuid(), ItemCode = item, Quantity = quantity, UnitPrice = price };

    private static SapPurchaseLineTaxes Sap(int lineNum, string item, decimal quantity, decimal total, decimal icmsValue) =>
        new(lineNum, item, "1102-F01", "1102", "0.00", "50", "50", new SapTaxAmount(total, 12m, icmsValue), default, default,
            quantity, total);

    [Fact]
    public void Lines_in_another_order_match_by_item_quantity_and_total()
    {
        var trigo = Line("TRIGO", 1000m, 1.5m);
        var milho = Line("MILHO", 500m, 1.2m);
        // No SAP o MILHO é a linha 0 (o documento foi editado: o TRIGO foi removido e incluído de novo).
        IReadOnlyList<SapPurchaseLineTaxes> taxes = [Sap(0, "MILHO", 500m, 600m, 72m), Sap(1, "TRIGO", 1000m, 1500m, 180m)];

        Assert.True(SapPurchaseInvoicePostService.TryApplyTaxes([trigo, milho], taxes));

        Assert.Equal((180m, "00"), (trigo.IcmsValue, trigo.CstIcms));
        Assert.Equal(72m, milho.IcmsValue);
    }

    [Fact]
    public void Lines_that_match_neither_by_position_nor_by_content_apply_nothing()
    {
        var trigo = Line("TRIGO", 1000m, 1.5m);
        IReadOnlyList<SapPurchaseLineTaxes> taxes = [Sap(0, "MILHO", 1000m, 1500m, 180m)];

        Assert.False(SapPurchaseInvoicePostService.TryApplyTaxes([trigo], taxes));

        Assert.Null(trigo.SapTaxCode);
        Assert.Equal(0m, trigo.IcmsValue);
    }

    [Fact]
    public void Same_order_still_matches_by_position()
    {
        var trigo = Line("TRIGO", 1000m, 1.5m);
        IReadOnlyList<SapPurchaseLineTaxes> taxes = [Sap(0, "TRIGO", 1000m, 1500m, 180m)];

        Assert.True(SapPurchaseInvoicePostService.TryApplyTaxes([trigo], taxes));
        Assert.Equal("1102-F01", trigo.SapTaxCode);
    }
}
