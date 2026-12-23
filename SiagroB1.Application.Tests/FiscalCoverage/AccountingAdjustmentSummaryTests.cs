using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 8 (§5.3, §5.4): o ajuste contábil (vínculo sem linha de documento) entra no resumo numa soma
/// própria — Saldo = Real − Fiscal − Ajuste contábil —, o Fiscal continua só NF e a tolerância olha o Saldo novo. Os
/// ajustes são gravados à mão: o serviço que os cria é da tarefa 9.
/// </summary>
public class AccountingAdjustmentSummaryTests
{
    private const string User = "maria";

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static FiscalCoverageSummaryService Summary(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestConfiguration.Erp("SAPB1"), new FakeUserPermissions());
    }

    /// <summary>
    /// Contrato CV000045 a R$ 0,90/kg; entrega Closed de 40.000 kg (NF R$ 36.000,00, autorizada) com 39.500 kg entregues:
    /// Real 39.500 kg / R$ 35.550,00, saldo −500 kg / −R$ 450,00.
    /// </summary>
    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice Delivery)> ScenarioAsync(
        Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Contract45.Price = 0.90m;
        await seed.Db.SaveChangesAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, configure);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = 39_500m;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
        return (seed, delivery);
    }

    private static async Task<FiscalCoverageLink> AddAdjustmentAsync(FiscalCoverageSeed seed, SalesInvoice delivery,
        decimal kg = -500m, decimal amount = -450m, FiscalCoverageStatus status = FiscalCoverageStatus.Active)
    {
        var db = seed.NewDb();
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = null, SalesContractKey = seed.Contract45.Key, DeliveryItemKey = ItemOf(delivery),
            ShipmentLoadKey = seed.Load.Key, Quantity = kg, Amount = amount, Kind = FiscalCoverageKind.AccountingAdjustment,
            Origin = FiscalCoverageOrigin.Manual, Status = status, CreatedAt = DateTime.Now, CreatedBy = User,
            AdjustmentReason = "Quebra aceita", AccountingReference = "LC 4512",
        };
        if (status == FiscalCoverageStatus.Reversed)
        {
            link.ReversedAt = DateTime.Now;
            link.ReversedBy = User;
            link.ReversalReason = "Lançamento errado";
            link.ReversedManually = true;
        }
        db.Context.FiscalCoverageLinks.Add(link);
        await db.SaveChangesAsync();
        return link;
    }

    private static void AssertZeroed(FiscalCoverageSummaryDto summary)
    {
        Assert.Equal((40_000m, 36_000m), (summary.FiscalQuantity, summary.FiscalAmount));
        Assert.Equal((-500m, -450m), (summary.AccountingAdjustmentQuantity, summary.AccountingAdjustmentAmount));
        Assert.Equal((39_500m, 35_550m), (summary.RealQuantity, summary.RealAmount));
        Assert.Equal((0m, 0m), (summary.BalanceQuantity, summary.BalanceAmount));
        Assert.True(summary.WithinTolerance);
        // O faturado e o ajuste fiscal da parte A não mudam.
        Assert.Equal((40_000m, 36_000m), (summary.InvoicedQuantity, summary.InvoicedAmount));
        Assert.Equal((0m, 0m), (summary.AdjustmentQuantity, summary.AdjustmentAmount));

        var row = Assert.Single(summary.Deliveries);
        Assert.Equal((40_000m, 36_000m), (row.FiscalQuantity, row.FiscalAmount));
        Assert.Equal((-500m, -450m), (row.AccountingAdjustmentQuantity, row.AccountingAdjustmentAmount));
        Assert.Equal((0m, 0m), (row.BalanceQuantity, row.BalanceAmount));
        Assert.Equal((0m, 0m), (row.AdjustmentQuantity, row.AdjustmentAmount));
    }

    [Fact]
    public async Task Without_accounting_adjustment_balance_is_short()
    {
        var (seed, _) = await ScenarioAsync();

        var load = await Summary(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal((-500m, -450m), (load.BalanceQuantity, load.BalanceAmount));
        Assert.Equal((0m, 0m), (load.AccountingAdjustmentQuantity, load.AccountingAdjustmentAmount));
        Assert.False(load.WithinTolerance);
    }

    [Fact]
    public async Task Accounting_adjustment_zeroes_balance_and_keeps_fiscal()
    {
        var (seed, delivery) = await ScenarioAsync();
        await AddAdjustmentAsync(seed, delivery);

        AssertZeroed(await Summary(seed).ForLoadAsync(seed.Load.Key));
        AssertZeroed(await Summary(seed).ForContractAsync(seed.Contract45.Key));
    }

    [Fact]
    public async Task Reversed_accounting_adjustment_does_not_count()
    {
        var (seed, delivery) = await ScenarioAsync();
        await AddAdjustmentAsync(seed, delivery, status: FiscalCoverageStatus.Reversed);

        foreach (var summary in new[]
                 {
                     await Summary(seed).ForLoadAsync(seed.Load.Key),
                     await Summary(seed).ForContractAsync(seed.Contract45.Key),
                     await Summary(seed).ForInvoiceAsync(delivery.Key),
                 })
        {
            Assert.Equal((0m, 0m), (summary.AccountingAdjustmentQuantity, summary.AccountingAdjustmentAmount));
            Assert.Equal((-500m, -450m), (summary.BalanceQuantity, summary.BalanceAmount));
            Assert.False(summary.WithinTolerance);
            var row = Assert.Single(summary.Deliveries);
            Assert.Equal((0m, 0m), (row.AccountingAdjustmentQuantity, row.AccountingAdjustmentAmount));
            Assert.Equal((-500m, -450m), (row.BalanceQuantity, row.BalanceAmount));
            // O histórico estornado segue na lista, como nos outros vínculos.
            Assert.Single(summary.Links, l => l is { Kind: "AccountingAdjustment", Status: "Reversed" });
        }
    }

    [Fact]
    public async Task Links_list_shows_accounting_adjustment_with_reason_and_reference()
    {
        var (seed, delivery) = await ScenarioAsync();
        var adjustment = await AddAdjustmentAsync(seed, delivery);

        var load = await Summary(seed).ForLoadAsync(seed.Load.Key);
        var contract = await Summary(seed).ForContractAsync(seed.Contract45.Key);

        foreach (var summary in new[] { load, contract })
        {
            Assert.Equal(2, summary.Links.Count);
            var link = Assert.Single(summary.Links, l => l.Kind == "AccountingAdjustment");
            Assert.Equal(adjustment.Key, link.Key);
            Assert.True(link.IsAdjustment);
            Assert.Equal((Guid.Empty, Guid.Empty), (link.SalesInvoiceKey, link.SalesInvoiceItemKey));
            Assert.Equal((string.Empty, string.Empty, string.Empty), (link.InvoiceNumber, link.TaxDocumentNumber, link.AccessKey));
            Assert.Equal((ItemOf(delivery), seed.Contract45.Key, seed.Load.Key), (link.DeliveryItemKey, link.SalesContractKey, link.ShipmentLoadKey));
            Assert.Equal(("CV000045", "CG000001"), (link.ContractCode, link.LoadCode));
            Assert.Equal(("Manual", "Active"), (link.Origin, link.Status));
            Assert.Equal((-500m, -450m), (link.Quantity, link.Amount));
            Assert.Equal(("Quebra aceita", "LC 4512"), (link.AdjustmentReason, link.AccountingReference));
            Assert.Equal(User, link.CreatedBy);

            var invoiceLink = Assert.Single(summary.Links, l => l.Kind == "Invoice");
            Assert.False(invoiceLink.IsAdjustment);
            Assert.Null(invoiceLink.AdjustmentReason);
            Assert.Null(invoiceLink.AccountingReference);
        }
    }

    [Fact]
    public async Task Invoice_summary_shows_accounting_adjustment_of_its_delivery()
    {
        var (seed, delivery) = await ScenarioAsync();
        await AddAdjustmentAsync(seed, delivery);

        var summary = await Summary(seed).ForInvoiceAsync(delivery.Key);

        AssertZeroed(summary);
        Assert.False(summary.IssuedByCustomer);
        Assert.Single(summary.Links, l => l.Kind == "AccountingAdjustment");
        Assert.Single(summary.Links, l => l.Kind == "Invoice");
        // Sem linha de documento: o saldo das linhas da NF não muda.
        var line = Assert.Single(summary.LineBalances);
        Assert.Equal((40_000m, 36_000m), (line.LinkedQuantity, line.LinkedAmount));
    }

    [Fact]
    public async Task Delivery_with_only_accounting_adjustment_appears_in_load_and_contract()
    {
        // Entrega "Sem NF" (nenhum vínculo de NF) fora da carga: só o ajuste contábil a liga à carga.
        var (seed, delivery) = await ScenarioAsync((invoice, _) =>
        {
            invoice.ShipmentLoadKey = null;
            invoice.WithoutTaxDocument = true;
        });
        Assert.Empty(await seed.LinksAsync());
        await AddAdjustmentAsync(seed, delivery, 39_500m, 35_550m);

        foreach (var summary in new[]
                 {
                     await Summary(seed).ForLoadAsync(seed.Load.Key),
                     await Summary(seed).ForContractAsync(seed.Contract45.Key),
                 })
        {
            var row = Assert.Single(summary.Deliveries);
            Assert.Equal((ItemOf(delivery), seed.Contract45.Key), (row.DeliveryItemKey, row.SalesContractKey));
            Assert.Equal((39_500m, 35_550m), (row.RealQuantity, row.RealAmount));
            Assert.Equal((0m, 0m), (row.FiscalQuantity, row.FiscalAmount));
            Assert.Equal((39_500m, 35_550m), (row.AccountingAdjustmentQuantity, row.AccountingAdjustmentAmount));
            Assert.Equal((0m, 0m), (row.BalanceQuantity, row.BalanceAmount));
            Assert.Equal((0m, 0m), (summary.BalanceQuantity, summary.BalanceAmount));
            Assert.Equal((0m, 0m), (summary.InvoicedQuantity, summary.InvoicedAmount));
            Assert.True(summary.WithinTolerance);
        }
    }

    [Fact]
    public async Task PairAsync_returns_pair_balance()
    {
        var (seed, delivery) = await ScenarioAsync();
        await AddAdjustmentAsync(seed, delivery);

        var pair = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);

        Assert.NotNull(pair);
        Assert.Equal(CoverageAssessment.Final, pair.Assessment);
        Assert.Equal((39_500m, 35_550m), (pair.RealQuantity, pair.RealAmount));
        Assert.Equal((40_000m, 36_000m), (pair.FiscalQuantity, pair.FiscalAmount));
        Assert.Equal((-500m, -450m), (pair.AccountingAdjustmentQuantity, pair.AccountingAdjustmentAmount));
        Assert.Equal((0m, 0m), (pair.BalanceQuantity, pair.BalanceAmount));

        // Sem o par (a entrega não está no CV000046) ou entrega inexistente: nula.
        Assert.Null(await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract46.Key));
        Assert.Null(await Summary(seed).PairAsync(Guid.NewGuid(), seed.Contract45.Key));
    }

    [Fact]
    public async Task PairAsync_is_null_with_coverage_off()
    {
        var (seed, delivery) = await ScenarioAsync();
        var db = seed.NewDb();
        (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = false;
        await db.SaveChangesAsync();

        Assert.Null(await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key));
    }
}
