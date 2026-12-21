using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Conferência do total do esboço da nota de entrada (GAC-1226 fatia 3, spec §6.2 passo 3): o <c>DocTotal</c> do SAP
/// contra a soma das linhas com cobrança, e a soma dos <c>LineTotal</c> do SAP contra a soma de todas as linhas.
/// </summary>
public class SapPurchaseInvoiceTotalCheckTests
{
    private const int Purchase = 47;
    private const int Shipment = 56;
    private static readonly IReadOnlySet<int> FreeOfCharge = new HashSet<int> { Shipment };

    private static SapDocumentResult Draft(decimal docTotal, params decimal?[] lineTotals) =>
        new(131430, null, docTotal, 992115, "7", lineTotals.Select(t => new SapDocumentLineResult("1101-001", "1102", t)).ToList());

    private static string? Evaluate(SapDocumentResult draft, params PurchaseInvoiceItem[] lines) =>
        SapPurchaseInvoiceTotalCheck.Evaluate(draft, lines, FreeOfCharge);

    private static string Mismatch(decimal sap, decimal siagro) =>
        string.Format(SapPurchaseInvoiceTotalCheck.MismatchMessage, sap, siagro);

    [Fact]
    public void Purchase_with_matching_total_passes()
    {
        Assert.Null(Evaluate(Draft(10_000m, 10_000m), Line("P000803", 8_000m, 1.25m, Purchase)));
    }

    [Fact]
    public void Purchase_within_one_cent_passes()
    {
        Assert.Null(Evaluate(Draft(10_000.01m, 10_000.01m), Line("P000803", 8_000m, 1.25m, Purchase)));
    }

    [Fact]
    public void Purchase_two_cents_off_is_refused_with_both_values()
    {
        var message = Evaluate(Draft(10_000.02m, 10_000.02m), Line("P000803", 8_000m, 1.25m, Purchase));

        Assert.Equal(Mismatch(10_000.02m, 10_000m), message);
        Assert.EndsWith("Documento não confirmado.", message);
    }

    [Fact]
    public void Free_of_charge_shipment_with_zero_doc_total_and_full_line_passes()
    {
        Assert.Null(Evaluate(Draft(0m, 10_000m), Line("P000803", 8_000m, 1.25m, Shipment)));
    }

    [Fact]
    public void Free_of_charge_shipment_with_a_short_line_total_is_refused_with_the_line_sums()
    {
        var message = Evaluate(Draft(0m, 9_000m), Line("P000803", 8_000m, 1.25m, Shipment));

        Assert.Equal(Mismatch(9_000m, 10_000m), message);
    }

    [Fact]
    public void Free_of_charge_shipment_with_a_doc_total_is_refused()
    {
        Assert.Equal(Mismatch(10_000m, 0m), Evaluate(Draft(10_000m, 10_000m), Line("P000803", 8_000m, 1.25m, Shipment)));
    }

    [Fact]
    public void Missing_line_total_counts_as_zero()
    {
        Assert.Equal(Mismatch(0m, 10_000m), Evaluate(Draft(0m, (decimal?)null), Line("P000803", 8_000m, 1.25m, Shipment)));
    }

    // Review Focus 3: compra (47) de 4.000,00 + remessa (56) de 6.000,00 na mesma nota.
    private static PurchaseInvoiceItem[] Mixed() =>
        [Line("P000803", 3_200m, 1.25m, Purchase), Line("P000803", 4_800m, 1.25m, Shipment)];

    [Fact]
    public void Mixed_note_compares_doc_total_with_charged_lines_and_line_sums_with_all_lines()
    {
        Assert.Null(Evaluate(Draft(4_000m, 4_000m, 6_000m), Mixed()));
    }

    [Fact]
    public void Mixed_note_with_the_full_doc_total_is_refused()
    {
        Assert.Equal(Mismatch(10_000m, 4_000m), Evaluate(Draft(10_000m, 4_000m, 6_000m), Mixed()));
    }

    [Fact]
    public void Mixed_note_with_zero_doc_total_is_refused()
    {
        Assert.Equal(Mismatch(0m, 4_000m), Evaluate(Draft(0m, 4_000m, 6_000m), Mixed()));
    }

    [Fact]
    public void Mixed_note_with_right_doc_total_but_short_lines_is_refused_with_the_line_sums()
    {
        Assert.Equal(Mismatch(9_000m, 10_000m), Evaluate(Draft(4_000m, 4_000m, 5_000m), Mixed()));
    }

    [Fact]
    public void Line_without_usage_counts_as_charged()
    {
        Assert.Null(Evaluate(Draft(10_000m, 10_000m), Line("P000803", 8_000m, 1.25m, null)));
    }

    // --- Rodada 3 (P1): mesma causa na entrada, o preço vai ao SAP com 8 casas e ele grava 6 ---

    [Fact]
    public void Large_purchase_rounded_by_sap_to_six_price_decimals_passes()
    {
        // 80.000 × 1,98333333 = 158.666,67 no Siagro; o SAP calcula 158.666,64. Tolerância: 0,01 + 0,000001 × 80.000 = 0,09.
        Assert.Null(Evaluate(Draft(158_666.64m, 158_666.64m), Line("P000803", 80_000m, 1.98333333m, Purchase)));
    }

    [Fact]
    public void Forty_tonnes_one_real_off_is_refused()
    {
        var message = Evaluate(Draft(80_001m, 80_001m), Line("P000803", 40_000m, 2m, Purchase));

        Assert.Equal(Mismatch(80_001m, 80_000m), message);
    }

    [Fact]
    public void Line_match_of_the_read_back_uses_the_line_quantity_tolerance()
    {
        var line = Line("P000803", 80_000m, 1.98333333m, Purchase);

        Assert.True(SapPurchaseInvoiceReadBack.SameLines([line], [new SapPurchaseLineAmount(0, "P000803", 80_000m, 158_666.64m)]));
        Assert.True(SapPurchaseInvoiceReadBack.SameLineSums([line], [new SapPurchaseLineAmount(0, "P000803", 80_000m, 158_666.64m)]));
        Assert.False(SapPurchaseInvoiceReadBack.SameLines([line], [new SapPurchaseLineAmount(0, "P000803", 80_000m, 158_665.67m)]));
    }
}
