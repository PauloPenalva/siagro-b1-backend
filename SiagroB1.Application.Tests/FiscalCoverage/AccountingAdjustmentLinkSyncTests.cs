using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.FiscalCoverage;
using Scenario = SiagroB1.Application.Tests.FiscalCoverage.FiscalAccountingAdjustmentsCreateServiceTests;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 10: o ajuste contábil segue a entrega. Entrega cancelada ou com a confirmação estornada →
/// estornado pelo sistema com "Entrega cancelada"; entrega realocada (o par entrega+contrato perdeu volume) → estornado com
/// "Entrega realocada", nunca recriado; entrega reaberta (sai de <c>Closed</c>) → fica vigente. O ajuste é gravado pelo
/// serviço da tarefa 9 (cenário de <see cref="FiscalAccountingAdjustmentsCreateServiceTests"/>: entrega Closed de 40.000 kg
/// no CV000045, saldo −500 kg / −R$ 450,00).
/// </summary>
public class AccountingAdjustmentLinkSyncTests
{
    private const string User = "maria";

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice Delivery, Guid Adjustment)> AdjustedAsync()
    {
        var (seed, delivery) = await Scenario.ScenarioAsync();
        var key = await Scenario.Service(seed).ExecuteAsync(Scenario.Request(seed, delivery), User);
        return (seed, delivery, key);
    }

    private static async Task<FiscalCoverageLink> LinkAsync(FiscalCoverageSeed seed, Guid key) =>
        (await seed.LinksAsync()).Single(l => l.Key == key);

    private static Task MoveAsync(FiscalCoverageSeed seed, SalesInvoice invoice, SalesContract from, SalesContract to, decimal volume)
    {
        var db = seed.NewDb();
        return new SalesContractsReallocationCreateService(db, new SalesShipmentReleaseMovementGuardService(db.Context))
            .ExecuteWithTransactionAsync(ItemOf(invoice), from.Key, to.Key, null, volume, User);
    }

    private static void AssertReversedBySystem(FiscalCoverageLink link, string reason)
    {
        Assert.Equal((FiscalCoverageStatus.Reversed, reason, false), (link.Status, link.ReversalReason, link.ReversedManually));
        Assert.NotNull(link.ReversedAt);
        Assert.False(string.IsNullOrWhiteSpace(link.ReversedBy));
        // Estorno nunca mexe em kg/R$.
        Assert.Equal((-500m, -450m, FiscalCoverageKind.AccountingAdjustment), (link.Quantity, link.Amount, link.Kind));
    }

    private static void AssertActive(FiscalCoverageLink link)
    {
        Assert.Equal((FiscalCoverageStatus.Active, null), (link.Status, link.ReversalReason));
        Assert.Null(link.ReversedAt);
    }

    // ---------------------------------------------------------------- entrega cancelada

    [Fact]
    public async Task Cancelled_delivery_reverses_accounting_adjustment()
    {
        var (seed, delivery, adjustment) = await AdjustedAsync();

        // Cancelamento da NF da entrega pelo caminho real: NF-e cancelada, depois o documento.
        var db = seed.NewDb();
        (await db.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).NfeStatus = NfeStatus.Cancelled;
        await db.SaveChangesAsync();
        await SalesInvoices.SalesInvoicesCancelServiceTests.Service(seed.NewDb()).CancelAfterNfeAsync(delivery.Key, User);

        AssertReversedBySystem(await LinkAsync(seed, adjustment), FiscalCoverageRules.DeliveryCancelledReason);
        Assert.Equal(FiscalCoverageStatus.Reversed,
            (await seed.LinksAsync()).Single(l => l.SalesInvoiceItemKey == ItemOf(delivery)).Status);
    }

    [Fact]
    public async Task Reversed_delivery_confirmation_reverses_accounting_adjustment()
    {
        var (seed, delivery, adjustment) = await AdjustedAsync();
        // Documento com NF-e emitida pelo Siagro não estorna a confirmação (só cancela): a entrega passa a ter a NF
        // informada à mão, com a chave conferida, que é o caso em que o estorno da confirmação existe.
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key);
        invoice.NfeStatus = NfeStatus.None;
        invoice.FiscalKeyVerifiedAt = DateTime.Now;
        await db.SaveChangesAsync();
        AssertActive(await LinkAsync(seed, adjustment));

        await seed.ReverseConfirmationAsync(delivery.Key, User);

        AssertReversedBySystem(await LinkAsync(seed, adjustment), FiscalCoverageRules.DeliveryCancelledReason);
    }

    // ---------------------------------------------------------------- entrega realocada

    [Fact]
    public async Task Moved_delivery_reverses_accounting_adjustment_without_recreating()
    {
        var (seed, delivery, adjustment) = await AdjustedAsync();
        var invoiceLink = (await seed.LinksAsync()).Single(l => l.SalesInvoiceItemKey == ItemOf(delivery));

        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);

        var links = await seed.LinksAsync();
        AssertReversedBySystem(links.Single(l => l.Key == adjustment), FiscalCoverageRules.DeliveryReallocatedReason);
        Assert.Single(links, l => l.Kind == FiscalCoverageKind.AccountingAdjustment);
        Assert.DoesNotContain(links, l => l.ReplacesLinkKey == adjustment);

        // O vínculo da NF se moveu como na parte A: 30.000 kg no CV000045 e 10.000 no CV000046.
        Assert.Equal((FiscalCoverageStatus.Reversed, "Entrega movida do contrato CV000045 para o CV000046"),
            (links.Single(l => l.Key == invoiceLink.Key).Status, links.Single(l => l.Key == invoiceLink.Key).ReversalReason));
        var live = links.Where(l => l.Kind == FiscalCoverageKind.Invoice && l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(30_000m, live.Single(l => l.SalesContractKey == seed.Contract45.Key).Quantity);
        Assert.Equal(10_000m, live.Single(l => l.SalesContractKey == seed.Contract46.Key).Quantity);
    }

    private static Task<Guid> AdjustAsync(FiscalCoverageSeed seed, SalesInvoice delivery, SalesContract contract, string reference) =>
        Scenario.Service(seed).ExecuteAsync(
            new Domain.Dtos.FiscalAccountingAdjustmentRequest(ItemOf(delivery), contract.Key, -100m, -90m, "Quebra", reference), User);

    /// <summary>Estornado pelo sistema com "Entrega realocada", kg/R$ do pedido (−100 kg / −R$ 90,00) intactos.</summary>
    private static void AssertReallocated(FiscalCoverageLink link)
    {
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryReallocatedReason, false, -100m, -90m),
            (link.Status, link.ReversalReason, link.ReversedManually, link.Quantity, link.Amount));
        Assert.NotNull(link.ReversedAt);
    }

    /// <summary>Terceiro contrato do mesmo cliente e produto (o cenário compartilhado só tem o 45 e o 46).</summary>
    private static async Task<SalesContract> Contract47Async(FiscalCoverageSeed seed)
    {
        var contract = new SalesContract
        {
            Key = Guid.NewGuid(), Code = "CV000047", BranchCode = "01", CardCode = FiscalCoverageSeed.Customer,
            ItemCode = FiscalCoverageSeed.Product, UnitOfMeasureCode = "KG", HarvestSeasonCode = "26/27", Volume = 500_000m,
            TotalVolume = 500_000m, Price = 2.20m, Type = ContractType.Fixed, Status = ContractStatus.Approved,
            DeliveryStartDate = new DateTime(2026, 12, 1), DeliveryEndDate = new DateTime(2027, 3, 31),
        };
        var db = seed.NewDb();
        db.Context.SalesContracts.Add(contract);
        await db.SaveChangesAsync();
        return contract;
    }

    /// <summary>Só o par cujo volume a realocação não muda fica: a entrega no CV000047 não é tocada por 45 → 46.</summary>
    [Fact]
    public async Task Moved_delivery_keeps_accounting_adjustment_of_untouched_pair()
    {
        var (seed, delivery, first) = await AdjustedAsync();
        var contract47 = await Contract47Async(seed);
        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);
        await MoveAsync(seed, delivery, seed.Contract45, contract47, 10_000m);
        Assert.Equal(FiscalCoverageStatus.Reversed, (await LinkAsync(seed, first)).Status);

        var on45 = await AdjustAsync(seed, delivery, seed.Contract45, "LC 8");
        var on46 = await AdjustAsync(seed, delivery, seed.Contract46, "LC 9");
        var on47 = await AdjustAsync(seed, delivery, contract47, "LC 10");

        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 5_000m);

        AssertReallocated(await LinkAsync(seed, on45)); // perdeu
        AssertReallocated(await LinkAsync(seed, on46)); // ganhou
        var kept = await LinkAsync(seed, on47);
        Assert.Equal((FiscalCoverageStatus.Active, null, -100m, -90m), (kept.Status, kept.ReversalReason, kept.Quantity, kept.Amount));
        Assert.Null(kept.ReversedAt);
    }

    /// <summary>45+46 → 45: o par que GANHA volume também tem a apuração mudada; estornado, nada recriado.</summary>
    [Fact]
    public async Task Moved_delivery_reverses_accounting_adjustment_of_gaining_pair()
    {
        var (seed, delivery, _) = await AdjustedAsync();
        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);
        var on45 = await AdjustAsync(seed, delivery, seed.Contract45, "LC 8");
        var before = (await seed.LinksAsync()).Count(l => l.Kind == FiscalCoverageKind.AccountingAdjustment);

        await MoveAsync(seed, delivery, seed.Contract46, seed.Contract45, 10_000m);

        var links = await seed.LinksAsync();
        AssertReallocated(links.Single(l => l.Key == on45));
        Assert.Equal(before, links.Count(l => l.Kind == FiscalCoverageKind.AccountingAdjustment));
        Assert.DoesNotContain(links, l => l.ReplacesLinkKey == on45);
        Assert.DoesNotContain(links, l => l.Kind == FiscalCoverageKind.AccountingAdjustment && l.Status == FiscalCoverageStatus.Active);
    }

    /// <summary>Desfazer a realocação 45 → 46 move de volta: o 46 perde e o 45 ganha — os dois ajustes são estornados.</summary>
    [Fact]
    public async Task Undone_move_reverses_accounting_adjustments_of_both_pairs()
    {
        var (seed, delivery, _) = await AdjustedAsync();
        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);
        var on45 = await AdjustAsync(seed, delivery, seed.Contract45, "LC 8");
        var on46 = await AdjustAsync(seed, delivery, seed.Contract46, "LC 9");

        var db = seed.NewDb();
        var last = await db.Context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.ReallocationGroupKey != null)
            .OrderByDescending(a => a.ApprovedAt)
            .FirstAsync();
        await new SalesContractsReallocationDeleteService(db, NullLogger<SalesContractsReallocationDeleteService>.Instance)
            .ExecuteWithTransactionAsync(last.Key, User);

        AssertReallocated(await LinkAsync(seed, on46));
        AssertReallocated(await LinkAsync(seed, on45));
    }

    // ---------------------------------------------------------------- varredura

    /// <summary>
    /// Documento da entrega cancelado direto no banco (sem o interceptor), com o vínculo da própria NF já estornado: a
    /// varredura acha a entrega pelo ajuste contábil vigente e o estorna com "Entrega cancelada".
    /// </summary>
    [Fact]
    public async Task Sweep_reverses_accounting_adjustment_of_dead_delivery()
    {
        var (seed, delivery, adjustment) = await AdjustedAsync();
        {
            var behind = TestDb.CreateUnitOfWork(seed.DatabaseName);
            var own = await behind.Context.FiscalCoverageLinks.SingleAsync(l => l.SalesInvoiceItemKey == ItemOf(delivery));
            own.Status = FiscalCoverageStatus.Reversed;
            own.ReversedAt = DateTime.Now;
            own.ReversedBy = User;
            own.ReversalReason = "engano";
            own.ReversedManually = true;
            (await behind.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
            await behind.SaveChangesAsync();
        }
        AssertActive(await LinkAsync(seed, adjustment));

        await new Services.FiscalCoverage.FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None);

        AssertReversedBySystem(await LinkAsync(seed, adjustment), FiscalCoverageRules.DeliveryCancelledReason);
    }

    // ---------------------------------------------------------------- entrega reaberta

    [Fact]
    public async Task Reopened_delivery_keeps_accounting_adjustment()
    {
        var (seed, delivery, adjustment) = await AdjustedAsync();

        var db = seed.NewDb();
        (await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery))).DeliveryStatus = SalesInvoiceDeliveryStatus.Open;
        await db.SaveChangesAsync();

        AssertActive(await LinkAsync(seed, adjustment));
    }
}
