using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Conferência do total da contra-nota: o <c>DocTotal</c> do SAP é líquido da retenção (<c>WTAmount</c>).</summary>
public class SapCounterNoteTotalCheckTests
{
    private static readonly IReadOnlySet<int> FreeOfCharge = new HashSet<int> { 56 };

    private static SapDocumentResult Draft(decimal docTotal, decimal? wtAmount, params decimal?[] lineTotals) =>
        new(140000, null, docTotal, null, null,
            lineTotals.Select(t => new SapDocumentLineResult("1102-F01", "1102", t)).ToList(), WTAmount: wtAmount);

    private static string? Evaluate(SapDocumentResult draft, params PurchaseInvoiceItem[] lines) =>
        SapCounterNoteTotalCheck.Evaluate(draft, lines, FreeOfCharge);

    [Fact]
    public void Probe_values_pass()
    {
        Assert.Null(Evaluate(Draft(122.96m, 2.04m, 125m), Line("P000803", 1m, 125m, 146)));
    }

    [Fact]
    public void Net_total_without_withholding_amount_is_refused_with_both_values()
    {
        var message = Evaluate(Draft(122.96m, null, 125m), Line("P000803", 1m, 125m, 146));

        Assert.Equal(string.Format(SapCounterNoteTotalCheck.MismatchMessage, 122.96m, 125m), message);
    }

    [Fact]
    public void Free_of_charge_line_stays_out_of_the_document_total()
    {
        Assert.Null(Evaluate(Draft(3_934.80m, 65.20m, 4_000m, 6_000m),
            Line("P000803", 1m, 4_000m, 146), Line("P000900", 1m, 6_000m, 56)));
    }

    [Fact]
    public void Wrong_total_is_refused()
    {
        Assert.NotNull(Evaluate(Draft(10_000m, 65.20m, 4_000m, 6_000m),
            Line("P000803", 1m, 4_000m, 146), Line("P000900", 1m, 6_000m, 56)));
    }
}
