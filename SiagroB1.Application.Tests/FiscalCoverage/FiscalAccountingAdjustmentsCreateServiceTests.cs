using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 9 (§5.3): gravar e estornar o ajuste contábil da divergência definitiva (entrega Closed com
/// Real ≠ Fiscal). Cenário: contrato CV000045 a R$ 0,90/kg; entrega Closed de 40.000 kg (NF R$ 36.000,00) com 39.500 kg
/// entregues: saldo −500 kg / −R$ 450,00.
/// </summary>
public class FiscalAccountingAdjustmentsCreateServiceTests
{
    private const string User = "maria";

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    internal static async Task<(FiscalCoverageSeed Seed, SalesInvoice Delivery)> ScenarioAsync(
        SalesInvoiceDeliveryStatus status = SalesInvoiceDeliveryStatus.Closed, decimal delivered = 39_500m)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Contract45.Price = 0.90m;
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).FiscalAdjustmentsEnabled = true;
        await seed.Db.SaveChangesAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = delivered;
        item.DeliveryStatus = status;
        await db.SaveChangesAsync();
        return (seed, delivery);
    }

    internal static FiscalAccountingAdjustmentsCreateService Service(FiscalCoverageSeed seed, string erp = "SAPB1")
    {
        var db = seed.NewDb();
        var summary = new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestConfiguration.Erp(erp), new FakeUserPermissions());
        return new FiscalAccountingAdjustmentsCreateService(seed.NewDb().Context, TestConfiguration.Erp(erp),
            new FakeNfeNumberReservationService { NonReentrant = true }, summary);
    }

    private static FiscalCoverageSummaryService Summary(FiscalCoverageSeed seed, params string[] granted)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestConfiguration.Erp("SAPB1"), new FakeUserPermissions(granted));
    }

    internal static FiscalAccountingAdjustmentRequest Request(FiscalCoverageSeed seed, SalesInvoice delivery, decimal kg = -500m,
        decimal amount = -450m, string? reason = "Quebra aceita", string? reference = "LC 4512") =>
        new(ItemOf(delivery), seed.Contract45.Key, kg, amount, reason, reference);

    private static async Task<string> RefusedAsync(FiscalCoverageSeed seed, FiscalAccountingAdjustmentRequest request, string erp = "SAPB1") =>
        (await Assert.ThrowsAsync<DefaultException>(() => Service(seed, erp).ExecuteAsync(request, User))).Message;

    private static async Task<List<FiscalCoverageLink>> AdjustmentsAsync(FiscalCoverageSeed seed) =>
        (await seed.LinksAsync()).Where(l => l.Kind == FiscalCoverageKind.AccountingAdjustment).ToList();

    [Fact]
    public async Task Refuses_in_standalone()
    {
        var (seed, delivery) = await ScenarioAsync();
        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(seed, Request(seed, delivery), "STANDALONE"));
    }

    [Fact]
    public async Task Refuses_with_coverage_off()
    {
        var (seed, delivery) = await ScenarioAsync();
        var db = seed.NewDb();
        (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = false;
        await db.SaveChangesAsync();

        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(seed, Request(seed, delivery)));
    }

    private static async Task SetAdjustmentsKeyAsync(FiscalCoverageSeed seed, bool enabled)
    {
        var db = seed.NewDb();
        (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalAdjustmentsEnabled = enabled;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Refuses_with_adjustments_key_off()
    {
        var (seed, delivery) = await ScenarioAsync();
        await SetAdjustmentsKeyAsync(seed, false);

        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(seed, Request(seed, delivery)));
        Assert.Empty(await AdjustmentsAsync(seed));
    }

    [Fact]
    public async Task Reverse_works_with_adjustments_key_off()
    {
        var (seed, delivery) = await ScenarioAsync();
        var key = await Service(seed).ExecuteAsync(Request(seed, delivery), User);
        await SetAdjustmentsKeyAsync(seed, false);

        await new FiscalCoverageReverseLinkService(seed.NewDb().Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService { NonReentrant = true }).ExecuteAsync(key, "Lançamento errado", User);

        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await AdjustmentsAsync(seed)).Status);
        var pair = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((-500m, -450m), (pair!.BalanceQuantity, pair.BalanceAmount));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reason_is_required(string? reason)
    {
        var (seed, delivery) = await ScenarioAsync();
        Assert.Equal("Informe o motivo do ajuste contábil.", await RefusedAsync(seed, Request(seed, delivery, reason: reason)));
    }

    [Fact]
    public async Task Reason_has_at_most_500_characters()
    {
        var (seed, delivery) = await ScenarioAsync();

        Assert.Equal("O motivo do ajuste contábil deve ter até 500 caracteres.",
            await RefusedAsync(seed, Request(seed, delivery, reason: new string('a', 501))));
        // Aparado: 500 letras cercadas de espaços valem.
        await Service(seed).ExecuteAsync(Request(seed, delivery, reason: "  " + new string('a', 500) + "  "), User);
        Assert.Equal(new string('a', 500), Assert.Single(await AdjustmentsAsync(seed)).AdjustmentReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Reference_is_required(string? reference)
    {
        var (seed, delivery) = await ScenarioAsync();
        Assert.Equal("Informe a referência do lançamento contábil.",
            await RefusedAsync(seed, Request(seed, delivery, reference: reference)));
    }

    [Fact]
    public async Task Reference_has_at_most_100_characters()
    {
        var (seed, delivery) = await ScenarioAsync();

        Assert.Equal("A referência do lançamento contábil deve ter até 100 caracteres.",
            await RefusedAsync(seed, Request(seed, delivery, reference: new string('r', 101))));
        await Service(seed).ExecuteAsync(Request(seed, delivery, reference: " " + new string('r', 100) + " "), User);
        Assert.Equal(new string('r', 100), Assert.Single(await AdjustmentsAsync(seed)).AccountingReference);
    }

    [Fact]
    public async Task Quantity_has_at_most_3_decimals_and_amount_2()
    {
        var (seed, delivery) = await ScenarioAsync();

        Assert.Equal("Informe a quantidade com até 3 casas decimais.", await RefusedAsync(seed, Request(seed, delivery, kg: -500.0001m)));
        Assert.Equal("Informe o valor com até 2 casas decimais.", await RefusedAsync(seed, Request(seed, delivery, amount: -450.001m)));
        Assert.Empty(await AdjustmentsAsync(seed));
    }

    [Fact]
    public async Task Both_zero_is_refused()
    {
        var (seed, delivery) = await ScenarioAsync();
        Assert.Equal("Informe kg ou valor do ajuste contábil.", await RefusedAsync(seed, Request(seed, delivery, 0m, 0m)));
    }

    [Fact]
    public async Task Unknown_delivery_is_refused_with_not_found()
    {
        var (seed, _) = await ScenarioAsync();
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(seed).ExecuteAsync(new FiscalAccountingAdjustmentRequest(Guid.NewGuid(), seed.Contract45.Key, -1m, -1m, "x", "y"), User));
    }

    [Fact]
    public async Task Delivery_without_volume_in_the_contract_is_refused()
    {
        var (seed, delivery) = await ScenarioAsync();
        var message = await RefusedAsync(seed, new FiscalAccountingAdjustmentRequest(ItemOf(delivery), seed.Contract46.Key, -1m, -1m, "x", "y"));
        Assert.Equal($"A entrega do documento {delivery.InvoiceNumber} não tem volume no contrato CV000046.", message);
    }

    [Fact]
    public async Task Delivery_document_that_cannot_be_delivery_is_refused()
    {
        var (seed, delivery) = await ScenarioAsync();
        var db = seed.NewDb();
        (await db.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        Assert.Equal($"O documento {delivery.InvoiceNumber} da entrega não está confirmado.",
            await RefusedAsync(seed, Request(seed, delivery)));
    }

    [Fact]
    public async Task Delivery_not_closed_has_no_definitive_assessment()
    {
        var (seed, delivery) = await ScenarioAsync(SalesInvoiceDeliveryStatus.Open);
        Assert.Equal(
            $"A entrega {delivery.InvoiceNumber} não tem apuração definitiva: o ajuste contábil só vale depois da conferência de entrega.",
            await RefusedAsync(seed, Request(seed, delivery)));
        Assert.Empty(await AdjustmentsAsync(seed));
    }

    [Fact]
    public async Task Pair_without_balance_is_refused()
    {
        var (seed, delivery) = await ScenarioAsync(delivered: 40_000m);
        Assert.Equal($"A entrega {delivery.InvoiceNumber} no contrato CV000045 não tem saldo a ajustar.",
            await RefusedAsync(seed, Request(seed, delivery)));
    }

    [Fact]
    public async Task Default_is_pair_balance_and_zeroes_it()
    {
        var (seed, delivery) = await ScenarioAsync();
        var before = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.NotNull(before);

        var key = await Service(seed).ExecuteAsync(Request(seed, delivery, before.BalanceQuantity!.Value, before.BalanceAmount!.Value), User);

        var link = Assert.Single(await AdjustmentsAsync(seed));
        Assert.Equal(key, link.Key);
        Assert.Null(link.SalesInvoiceItemKey);
        Assert.Equal((FiscalCoverageKind.AccountingAdjustment, FiscalCoverageOrigin.Manual, FiscalCoverageStatus.Active),
            (link.Kind, link.Origin, link.Status));
        Assert.Equal((seed.Contract45.Key, ItemOf(delivery), seed.Load.Key), (link.SalesContractKey, link.DeliveryItemKey, link.ShipmentLoadKey));
        Assert.Equal((-500m, -450m), (link.Quantity, link.Amount));
        Assert.Equal(("Quebra aceita", "LC 4512", User), (link.AdjustmentReason, link.AccountingReference, link.CreatedBy));

        var after = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((0m, 0m), (after!.BalanceQuantity, after.BalanceAmount));
        Assert.Equal((-500m, -450m), (after.AccountingAdjustmentQuantity, after.AccountingAdjustmentAmount));
    }

    [Fact]
    public async Task Partial_then_second_adjustment()
    {
        var (seed, delivery) = await ScenarioAsync();

        await Service(seed).ExecuteAsync(Request(seed, delivery, -200m, -180m), User);
        var middle = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((-300m, -270m), (middle!.BalanceQuantity, middle.BalanceAmount));

        await Service(seed).ExecuteAsync(Request(seed, delivery, -300m, -270m, "Segunda parte", "LC 4513"), User);
        var after = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((0m, 0m), (after!.BalanceQuantity, after.BalanceAmount));
        Assert.Equal(2, (await AdjustmentsAsync(seed)).Count);
    }

    [Fact]
    public async Task Opposite_sign_to_balance_is_accepted()
    {
        var (seed, delivery) = await ScenarioAsync();

        await Service(seed).ExecuteAsync(Request(seed, delivery, 500m, 450m), User);

        var link = Assert.Single(await AdjustmentsAsync(seed));
        Assert.Equal((500m, 450m), (link.Quantity, link.Amount));
        var pair = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((-1_000m, -900m), (pair!.BalanceQuantity, pair.BalanceAmount));
    }

    [Fact]
    public async Task Only_amount_or_only_kg_is_accepted()
    {
        var (seed, delivery) = await ScenarioAsync();

        await Service(seed).ExecuteAsync(Request(seed, delivery, 0m, -450m), User);
        await Service(seed).ExecuteAsync(Request(seed, delivery, -500m, 0m), User);

        Assert.Equal(2, (await AdjustmentsAsync(seed)).Count);
    }

    [Fact]
    public async Task Reverse_needs_adjustment_permission()
    {
        var (seed, delivery) = await ScenarioAsync();
        var key = await Service(seed).ExecuteAsync(Request(seed, delivery), User);

        var coverageOnly = await Summary(seed, PermissionCodes.FiscalCoverageManage).AuthorizeReverseAsync(key, User);
        var adjustments = await Summary(seed, PermissionCodes.FiscalAdjustmentManage).AuthorizeReverseAsync(key, User);

        Assert.Equal((false, true), coverageOnly);
        Assert.Equal((true, true), adjustments);
    }

    [Fact]
    public async Task Reverse_reopens_balance()
    {
        var (seed, delivery) = await ScenarioAsync();
        var key = await Service(seed).ExecuteAsync(Request(seed, delivery), User);

        await new FiscalCoverageReverseLinkService(seed.NewDb().Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService { NonReentrant = true }).ExecuteAsync(key, "Lançamento errado", User);

        var pair = await Summary(seed).PairAsync(ItemOf(delivery), seed.Contract45.Key);
        Assert.Equal((-500m, -450m), (pair!.BalanceQuantity, pair.BalanceAmount));
        Assert.Equal((0m, 0m), (pair.AccountingAdjustmentQuantity, pair.AccountingAdjustmentAmount));
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await AdjustmentsAsync(seed)).Status);
    }

    [Fact]
    public async Task Creates_no_title_and_no_sap_document()
    {
        var (seed, delivery) = await ScenarioAsync();
        var before = (await seed.NewDb().Context.FinancialDocuments.CountAsync(), await seed.NewDb().Context.SalesInvoices.CountAsync());

        await Service(seed).ExecuteAsync(Request(seed, delivery), User);

        var after = (await seed.NewDb().Context.FinancialDocuments.CountAsync(), await seed.NewDb().Context.SalesInvoices.CountAsync());
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Takes_the_delivery_document_lock_only()
    {
        var (seed, delivery) = await ScenarioAsync();
        var locks = new FakeNfeNumberReservationService { NonReentrant = true };
        var db = seed.NewDb();
        var summary = new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestConfiguration.Erp("SAPB1"), new FakeUserPermissions());

        await new FiscalAccountingAdjustmentsCreateService(seed.NewDb().Context, TestConfiguration.Erp("SAPB1"), locks, summary)
            .ExecuteAsync(Request(seed, delivery), User);

        Assert.Equal(1, locks.LockAttempts);
        Assert.Equal(0, locks.LocksHeld);
    }
}
