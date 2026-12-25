using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

public class PurchaseCoverageRulesTests
{
    private static PurchaseInvoice Invoice(InvoiceStatus status, NfeStatus nfe = NfeStatus.None) =>
        new() { CardCode = "F0001", InvoiceStatus = status, NfeStatus = nfe };

    [Fact]
    public void Confirmed_is_active() =>
        Assert.Equal((CoverageDocumentState.Active, (string?)null), PurchaseCoverageRules.StateOf(Invoice(InvoiceStatus.Confirmed)));

    [Fact]
    public void Pending_is_pending() =>
        Assert.Equal((CoverageDocumentState.Pending, (string?)null), PurchaseCoverageRules.StateOf(Invoice(InvoiceStatus.Pending)));

    [Fact]
    public void Returned_is_active() =>
        Assert.Equal((CoverageDocumentState.Active, (string?)null), PurchaseCoverageRules.StateOf(Invoice(InvoiceStatus.Returned)));

    [Theory]
    [InlineData(InvoiceStatus.Cancelled, NfeStatus.None)]
    [InlineData(InvoiceStatus.Confirmed, NfeStatus.Cancelled)]
    [InlineData(InvoiceStatus.Confirmed, NfeStatus.Denied)]
    [InlineData(InvoiceStatus.Confirmed, NfeStatus.Voided)]
    [InlineData(InvoiceStatus.Pending, NfeStatus.Denied)]
    public void Cancelled_document_or_dead_nfe_is_dead(InvoiceStatus status, NfeStatus nfe) =>
        Assert.Equal((CoverageDocumentState.Dead, "NF cancelada"), PurchaseCoverageRules.StateOf(Invoice(status, nfe)));

    [Fact]
    public async Task Line_amount_is_the_line_total()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        Assert.Equal(60_000.00m, PurchaseCoverageRules.LineAmount(line));
    }

    [Fact]
    public async Task Line_kg_uses_the_commercial_factor()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(500m, "SC60");
        var complement = new ItemComplement { ItemCode = "SOJA", CommercialUnitOfMeasureCode = "SC60", CommercialFactor = 60m };

        Assert.Equal(30_000.000m, PurchaseCoverageRules.LineKg(line, complement));
    }

    [Fact]
    public async Task Line_kg_is_null_without_a_factor()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(500m, "SC60");

        Assert.Null(PurchaseCoverageRules.LineKg(line, null));
    }

    [Fact]
    public async Task Line_kg_in_kg_is_the_quantity_rounded_to_even()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(10.0005m);

        Assert.Equal(10.000m, PurchaseCoverageRules.LineKg(line, null));
    }

    [Fact]
    public async Task Live_has_only_purchase_links_that_are_not_reversed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var active = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m);
        var pending = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m, status: FiscalCoverageStatus.Pending);
        await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m, status: FiscalCoverageStatus.Reversed);
        seed.Db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink
            { Key = Guid.NewGuid(), Side = FiscalCoverageSide.Sale, Status = FiscalCoverageStatus.Active, CreatedBy = "t" });
        await seed.Db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        var keys = PurchaseCoverageRules.Live(fresh).Select(l => l.Key).ToList();

        Assert.Equal(new[] { active.Key, pending.Key }.Order(), keys.Order());
    }

    [Fact]
    public void Reverse_marks_the_link_and_keeps_its_values()
    {
        var link = new FiscalCoverageLink { Status = FiscalCoverageStatus.Active, Quantity = 5m, Amount = 10m };
        var now = new DateTime(2026, 12, 24, 10, 0, 0);

        PurchaseCoverageRules.Reverse(link, now, "ana", PurchaseCoverageRules.DistributedReason, manually: true);

        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal(now, link.ReversedAt);
        Assert.Equal("ana", link.ReversedBy);
        Assert.Equal("Distribuído nas entregas", link.ReversalReason);
        Assert.True(link.ReversedManually);
        Assert.Equal((5m, 10m), (link.Quantity, link.Amount));
    }

    [Fact]
    public void Reverse_by_the_system_is_not_manual()
    {
        var link = new FiscalCoverageLink { Status = FiscalCoverageStatus.Pending };

        PurchaseCoverageRules.Reverse(link, DateTime.Now, PurchaseCoverageRules.ConversionUser, "NF cancelada", manually: false);

        Assert.False(link.ReversedManually);
    }

    [Fact]
    public void Swap_refusal_has_the_exact_text() =>
        Assert.Equal(
            "O romaneio RM1 tem a NF 123-1 vinculada ao contrato PC-1. Estorne o vínculo de cobertura antes de continuar.",
            PurchaseCoverageRules.SwapRefusal("RM1", "123-1", "PC-1"));
}
