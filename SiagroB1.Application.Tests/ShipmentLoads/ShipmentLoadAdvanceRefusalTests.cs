using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesInvoices.Factories;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §7.4: a NF antecipada pode ser maior que o que saiu. A recusa devolve ao destino o EXPEDIDO que cabe a cada
/// NF (<see cref="ShipmentLoadShippedShare"/>), nunca a quantidade da NF; a devolução fiscal, o contrato e a liberação
/// continuam na quantidade da NF. NF de 40.000 e 38.000 expedidos em todos os cenários.
/// </summary>
public class ShipmentLoadAdvanceRefusalTests
{
    private const string Destination = "ARM99";

    private static IBusinessPartnerService Partners() => new FakeBusinessPartnerService(
        names: new Dictionary<string, string>
        {
            [AdvanceBillingScenario.CardCode] = "CLIENTE TESTE", [AdvanceBillingScenario.Carrier] = "TRANSPORTES TESTE LTDA",
        },
        states: new Dictionary<string, string> { [AdvanceBillingScenario.CardCode] = "RS" });

    private static FakeItemService Items() => new(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" });

    private static FakeWarehouseService Warehouses() =>
        new(new Dictionary<string, string> { ["ARM01"] = "ARMAZEM ORIGEM", [Destination] = "ARMAZEM RETAGUARDA" });

    private static SalesInvoicesCreateService Create(UnitOfWork db)
    {
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var partners = Partners();
        return new SalesInvoicesCreateService(
            db, partners, Items(), new FakeDocNumberSequenceService(), new SalesInvoicesUsageGuardService(usages),
            new SalesInvoicesCfopResolveService(db, usages, partners), TaxTestServices.InactiveApply(db),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesCreateService>.Instance);
    }

    private static ShipmentLoadRefusalEffectsService Effects(UnitOfWork db) =>
        new(db,
            new StorageTransactionsCreateService(
                db, new FakeDocNumberSequenceService(), Partners(), Items(), Warehouses(),
                new ShipmentReleasesRecalculateShippedService(db.Context), new ShipmentReleaseMovementGuardService(db.Context),
                NullLogger<StorageTransactionsCreateService>.Instance),
            new StorageTransactionsConfirmedService(
                db, new FakeStringLocalizer<Resource>(), new ShipmentReleasesRecalculateShippedService(db.Context),
                new ShipmentReleaseMovementGuardService(db.Context), NullLogger<StorageTransactionsConfirmedService>.Instance),
            new ShipmentLoadsMovementLogService(db.Context),
            new ShipmentReleasesFromReturnService(db.Context));

    private static SalesInvoicesConfirmService Confirm(UnitOfWork db, ShipmentLoadRefusalCompleteService? complete = null) =>
        new(db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesInvoicesUsageGuardService(new UsageService(db, NullLogger<UsageService>.Instance)),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>(),
            refusalComplete: complete);

    private static ShipmentLoadsRefuseService Refuse(UnitOfWork db) =>
        new(db, Create(db), Confirm(db), Effects(db), new ShipmentLoadsMovementLogService(db.Context), Warehouses(),
            NullLogger<ShipmentLoadsRefuseService>.Instance);

    private static SalesInvoicesReverseConfirmService Reverse(UnitOfWork db) =>
        new(db,
            new SalesContractsAllocationDeleteForInvoiceService(db),
            new ShipmentReleasesRecalculateShippedService(db.Context),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>());

    private static async Task RefuseAsync(
        AdvanceBillingScenario s, RefusalDestination destination, params (Guid Key, decimal Quantity)[] lines)
    {
        var warehouse = destination is RefusalDestination.Warehouse or RefusalDestination.Transshipment ? Destination : null;
        await Refuse(s.NewDb()).ExecuteAsync(new RefusalRequest(
            s.Load.Key, lines.Select(l => new RefusalLine(l.Key, l.Quantity)).ToList(), destination, warehouse,
            "Recusado por umidade",
            destination == RefusalDestination.TransitLoss ? TransitLossReason.Accident : null), "tester");
    }

    private static async Task<List<StorageTransaction>> EntriesAsync(AdvanceBillingScenario s, StorageTransactionType type)
    {
        await using var read = s.Read();
        return await read.StorageTransactions.AsNoTracking()
            .Where(x => x.TransactionType == type && x.RefusedFromShipmentLoadKey == s.Load.Key)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync();
    }

    private static async Task<List<SalesInvoice>> ReturnsAsync(AdvanceBillingScenario s)
    {
        await using var read = s.Read();
        return await read.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return)
            .OrderBy(i => i.CreatedAt)
            .ToListAsync();
    }

    [Fact]
    public async Task Full_refusal_returns_what_was_shipped()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 40_000m));

        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(38_000m, entry.NetWeight);
        Assert.Equal(StorageTransactionsStatus.Confirmed, entry.TransactionStatus);

        // A devolução fiscal fica na quantidade da NF; contrato e liberação recebem de volta o que a NF consumiu.
        var fiscalReturn = Assert.Single(await ReturnsAsync(s));
        Assert.Equal(40_000m, fiscalReturn.Items.Sum(i => i.Quantity));
        await using (var read = s.Read())
        {
            Assert.Equal(0m, (await read.SalesShipmentReleases.AsNoTracking().SingleAsync(r => r.Key == s.Release.Key)).ShippedQuantity);
            Assert.Equal(0m, await read.SalesContractsAllocations.SumAsync(a => a.Volume));
        }

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(38_000m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(0m, load.AvailableQuantity);
    }

    [Fact]
    public async Task Full_refusal_of_both_notes_never_exceeds_the_shipped()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var first = await s.BillAsync(20_000m);
        var second = await s.BillAsync(20_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Warehouse, (first.Key, 20_000m), (second.Key, 20_000m));

        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(38_000m, entry.NetWeight);
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Full_refusal_of_both_notes_one_by_one_moves_19000_each()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var first = await s.BillAsync(20_000m);
        var second = await s.BillAsync(20_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Warehouse, (first.Key, 20_000m));
        Assert.Equal(1_000m, (await s.LoadAsync()).InvoiceExcessQuantity);
        await RefuseAsync(s, RefusalDestination.Warehouse, (second.Key, 20_000m));

        Assert.Equal([19_000m, 19_000m], (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Select(e => e.NetWeight));
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(38_000m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Partial_refusal_moves_only_the_informed()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 10_000m));

        Assert.Equal(10_000m, Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).NetWeight);
        var load = await s.LoadAsync();
        // A carga mista com devolução ao armazém fica Devolvida, como hoje; a sobra continua: 38.000 − 10.000 − 30.000.
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);

        // A recusa que completa a NF leva o expedido que sobrou para ela: 38.000 − 10.000, não os 30.000 da NF.
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 30_000m));

        Assert.Equal([10_000m, 28_000m], (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Select(e => e.NetWeight));
        load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(38_000m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Partial_refusal_above_the_shipped_moves_only_what_left()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 39_000m));
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 1_000m));

        Assert.Equal(38_000m, Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).NetWeight);
        Assert.Equal(2, (await ReturnsAsync(s)).Count);
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(0m, load.AvailableQuantity);
        await AssertNothingMovedLoggedAsync(s);
    }

    /// <summary>A recusa que não move nada deixa a linha na movimentação da carga, com quantidade zero.</summary>
    private static async Task AssertNothingMovedLoggedAsync(AdvanceBillingScenario s)
    {
        await using var read = s.Read();
        var movement = Assert.Single(await read.ShipmentLoadMovements.AsNoTracking()
            .Where(m => m.ShipmentLoadKey == s.Load.Key && m.MovementType == ShipmentLoadMovementType.ReturnedToWarehouse
                        && m.Quantity == 0m)
            .ToListAsync());
        Assert.StartsWith(ShipmentLoadRefusalRules.NothingMovedText, movement.Description);
    }

    /// <summary>
    /// Recusa concluída que não moveu nada (sem romaneio): cancelar a NF-e da devolução a desfaz normalmente — não
    /// responde que o volume foi faturado de novo, porque nada saiu da carga por ela.
    /// </summary>
    [Fact]
    public async Task Reopening_a_refusal_that_moved_nothing_undoes_it()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 39_000m));
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 1_000m));

        var db = s.NewDb();
        var refusal = new ShipmentLoadRefusal
        {
            ShipmentLoadKey = s.Load.Key, Destination = RefusalDestination.Warehouse, DestinationWarehouseCode = Destination,
            Reason = "Recusado", Status = ShipmentLoadRefusalStatus.Completed, CreatedBy = "tester",
            CompletedAt = DateTime.Now, CompletedBy = "tester",
        };
        db.Context.ShipmentLoadRefusals.Add(refusal);
        var last = (await ReturnsAsync(s))[1];
        var tracked = await db.Context.SalesInvoices.SingleAsync(i => i.Key == last.Key);
        tracked.ShipmentLoadRefusalKey = refusal.Key;
        await db.SaveChangesAsync();

        var outcome = await new ShipmentLoadRefusalReopenService(
                db, new ShipmentReleasesRecalculateShippedService(db.Context), new ShipmentLoadsMovementLogService(db.Context))
            .ReopenAsync(tracked, "tester");

        Assert.NotNull(outcome);
        Assert.Null(outcome.KeptReason);
        Assert.Null(outcome.EntryKey);
        await using var read = s.Read();
        Assert.Equal(ShipmentLoadRefusalStatus.Pending,
            (await read.ShipmentLoadRefusals.AsNoTracking().SingleAsync(r => r.Key == refusal.Key)).Status);
        // O romaneio da recusa anterior (38.000) não é tocado.
        Assert.Equal(StorageTransactionsStatus.Confirmed,
            Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).TransactionStatus);
    }

    [Fact]
    public async Task Transshipment_and_transit_loss_follow_the_same_rule()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.Transshipment, (note.Key, 40_000m));

        await using (var read = s.Read())
            Assert.Equal(38_000m, (await read.ShipmentLoadsTransshipments.AsNoTracking().SingleAsync()).OutgoingQuantity);
        var load = await s.LoadAsync();
        Assert.Equal(38_000m, load.TransshippedQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);

        var loss = await AdvanceBillingScenario.CreateAsync();
        var lossNote = await loss.BillAsync(40_000m);
        await loss.ShipAsync(38_000m);
        await RefuseAsync(loss, RefusalDestination.TransitLoss, (lossNote.Key, 40_000m));

        Assert.Equal(38_000m, Assert.Single(await EntriesAsync(loss, StorageTransactionType.TransitLoss)).NetWeight);
        load = await loss.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.TransitLoss, load.Status);
        Assert.Equal(38_000m, load.TransitLossQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Rebilling_moves_nothing_and_the_new_note_takes_the_shipped()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);

        await RefuseAsync(s, RefusalDestination.Rebilling, (note.Key, 40_000m));

        Assert.Empty(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        var load = await s.LoadAsync();
        Assert.Equal(38_000m, load.AvailableQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);

        var rebilled = await s.BillAsync(38_000m);
        await using var read = s.Read();
        var shares = await ShipmentLoadShippedShare.CalculateAsync(read, s.Load.Key);
        Assert.Equal(38_000m, shares[rebilled.Key]);
        Assert.Equal(0m, shares[note.Key]);
    }

    [Fact]
    public async Task Reversing_the_refusal_restores_the_load()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 40_000m));

        await Reverse(s.NewDb()).ExecuteAsync(Assert.Single(await ReturnsAsync(s)).Key, "tester");

        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(StorageTransactionsStatus.Cancelled, entry.TransactionStatus);
        Assert.Equal(38_000m, entry.NetWeight);
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(0m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Reversing_the_transit_loss_restores_the_load()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.TransitLoss, (note.Key, 40_000m));

        await Reverse(s.NewDb()).ExecuteAsync(Assert.Single(await ReturnsAsync(s)).Key, "tester");

        Assert.Equal(StorageTransactionsStatus.Cancelled,
            Assert.Single(await EntriesAsync(s, StorageTransactionType.TransitLoss)).TransactionStatus);
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(0m, load.TransitLossQuantity);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);
    }

    /// <summary>
    /// Recusa Pendente (dois tempos, legado): a conclusão, depois de as devoluções confirmadas já terem mudado as bases,
    /// chega ao mesmo expedido que a recusa na hora — ela ignora as devoluções da própria recusa.
    /// </summary>
    [Fact]
    public async Task Pending_refusal_completes_with_the_shipped_share()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 10_000m));

        var db = s.NewDb();
        var refusal = new ShipmentLoadRefusal
        {
            ShipmentLoadKey = s.Load.Key, Destination = RefusalDestination.Warehouse, DestinationWarehouseCode = Destination,
            DestinationWarehouseName = "ARMAZEM RETAGUARDA", Reason = "Recusado", CreatedBy = "tester",
        };
        db.Context.ShipmentLoadRefusals.Add(refusal);
        await db.SaveChangesAsync();

        var origin = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == note.Key);
        var returned = SalesInvoiceReturnFactory.CreateFrom(
            origin, "tester", new Dictionary<Guid, decimal> { [origin.Items.Single().Key!.Value] = 30_000m });
        await Create(db).ExecuteAsync(returned, "tester", CommitMode.Deferred);
        returned.ShipmentLoadRefusalKey = refusal.Key;
        await db.SaveChangesAsync();

        var confirmDb = s.NewDb();
        await Confirm(confirmDb, new ShipmentLoadRefusalCompleteService(
                confirmDb, Effects(confirmDb), new ShipmentLoadsMovementLogService(confirmDb.Context)))
            .ExecuteAsync(returned.Key, "tester");

        Assert.Equal([10_000m, 28_000m], (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Select(e => e.NetWeight));
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    /// <summary>Conclusão em dois tempos sem nada a mover (o expedido já voltou todo): só a linha zerada na movimentação.</summary>
    [Fact]
    public async Task Pending_refusal_with_nothing_left_to_move_logs_a_zero_movement()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);
        await s.ShipAsync(38_000m);
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 39_000m));

        var db = s.NewDb();
        var refusal = new ShipmentLoadRefusal
        {
            ShipmentLoadKey = s.Load.Key, Destination = RefusalDestination.Warehouse, DestinationWarehouseCode = Destination,
            DestinationWarehouseName = "ARMAZEM RETAGUARDA", Reason = "Recusado", CreatedBy = "tester",
        };
        db.Context.ShipmentLoadRefusals.Add(refusal);
        await db.SaveChangesAsync();
        var origin = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == note.Key);
        var returned = SalesInvoiceReturnFactory.CreateFrom(
            origin, "tester", new Dictionary<Guid, decimal> { [origin.Items.Single().Key!.Value] = 1_000m });
        await Create(db).ExecuteAsync(returned, "tester", CommitMode.Deferred);
        returned.ShipmentLoadRefusalKey = refusal.Key;
        await db.SaveChangesAsync();

        var confirmDb = s.NewDb();
        await Confirm(confirmDb, new ShipmentLoadRefusalCompleteService(
                confirmDb, Effects(confirmDb), new ShipmentLoadsMovementLogService(confirmDb.Context)))
            .ExecuteAsync(returned.Key, "tester");

        Assert.Equal(38_000m, Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).NetWeight);
        Assert.Equal(ShipmentLoadStatus.Returned, (await s.LoadAsync()).Status);
        await AssertNothingMovedLoggedAsync(s);
    }

    [Fact]
    public async Task Load_without_advance_note_is_unchanged()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ShipAsync(40_000m);
        var note = await s.BillAsync(40_000m);
        Assert.False(note.IsAdvanceBilling);

        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 10_000m));
        await RefuseAsync(s, RefusalDestination.Warehouse, (note.Key, 30_000m));

        Assert.Equal([10_000m, 30_000m], (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Select(e => e.NetWeight));
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(40_000m, load.ReturnedToWarehouseQuantity);
    }
}
