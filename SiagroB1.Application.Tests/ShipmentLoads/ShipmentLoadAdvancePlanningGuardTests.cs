using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §7.1 (revisão da tarefa 8): o planejado da liberação faturada antecipadamente não pode sumir nem ficar abaixo
/// do faturado; e a gravação antecipada da carga (trava de concorrência) só existe com a emissão antecipada ligada.
/// </summary>
public class ShipmentLoadAdvancePlanningGuardTests
{
    private static ShipmentLoadsPlannedContractRemoveService Remove(AdvanceBillingScenario s)
    {
        var context = s.NewDb().Context;
        return new ShipmentLoadsPlannedContractRemoveService(
            context, new ShipmentLoadsChangeLogService(context), NullLogger<ShipmentLoadsPlannedContractRemoveService>.Instance);
    }

    private static async Task<Guid> PlannedRowAsync(AdvanceBillingScenario s, Guid releaseKey)
    {
        await using var read = s.Read();
        return await read.ShipmentLoadsPlannedSalesContracts.AsNoTracking()
            .Where(p => p.SalesShipmentReleaseKey == releaseKey).Select(p => p.Key!.Value).SingleAsync();
    }

    private static async Task AddOtherPlannedAsync(AdvanceBillingScenario s)
    {
        var db = s.NewDb();
        db.Context.ShipmentLoadsPlannedSalesContracts.Add(new ShipmentLoadPlannedSalesContract
        {
            Key = Guid.NewGuid(), ShipmentLoadKey = s.Load.Key, ContractKey = s.Contract.Key,
            SalesShipmentReleaseKey = s.OtherRelease.Key, PlannedQuantity = 10_000m, CreatedBy = "tester",
        });
        await db.SaveChangesAsync();
    }

    private string RemoveMessage(AdvanceBillingScenario s) =>
        $"A liberação do contrato {s.Contract.Code} já tem NF antecipada nesta carga. Cancele a NF antes de retirá-la.";

    [Fact]
    public async Task Removing_a_planned_release_billed_in_advance_is_refused()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await AddOtherPlannedAsync(s);
        var invoice = await s.BillAsync(25_000m);

        var billedRow = await PlannedRowAsync(s, s.Release.Key);
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            Remove(s).ExecuteAsync(PlannedContractType.Sales, billedRow, "tester"));
        Assert.Equal(RemoveMessage(s), e.Message);

        // A liberação planejada sem NF antecipada sai normalmente.
        await Remove(s).ExecuteAsync(PlannedContractType.Sales, await PlannedRowAsync(s, s.OtherRelease.Key), "tester");

        await using (var read = s.Read())
            Assert.Equal(s.Release.Key,
                (await read.ShipmentLoadsPlannedSalesContracts.AsNoTracking().SingleAsync()).SalesShipmentReleaseKey);

        // Cancelada a NF, a liberação pode sair.
        await SalesInvoices.SalesInvoicesCancelServiceTests.Service(s.NewDb()).ExecuteAsync(invoice.Key, "tester");
        await Remove(s).ExecuteAsync(PlannedContractType.Sales, await PlannedRowAsync(s, s.Release.Key), "tester");

        await using var after = s.Read();
        Assert.Empty(await after.ShipmentLoadsPlannedSalesContracts.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(20_000.0, true)]
    [InlineData(null, true)]
    [InlineData(24_999.99, true)]
    [InlineData(25_000.0, false)]
    [InlineData(30_000.0, false)]
    public async Task Planned_quantity_cannot_go_below_the_advance_billed(double? quantity, bool refused)
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);
        var context = s.NewDb().Context;

        var change = () => ShipmentLoadAdvanceBilling.EnsurePlannedQuantityAsync(
            context, s.Load.Key, s.Release.Key, s.Contract.Code, (decimal?)quantity);

        if (refused)
        {
            var e = await Assert.ThrowsAsync<ApplicationException>(change);
            Assert.Equal(
                $"A quantidade planejada do contrato {s.Contract.Code} não pode ficar abaixo do já faturado " +
                "antecipadamente (25.000,000 KG).", e.Message);
        }
        else
            await change();
    }

    [Fact]
    public async Task Planned_quantity_is_free_without_an_advance_note()
    {
        var s = await AdvanceBillingScenario.CreateAsync();

        await ShipmentLoadAdvanceBilling.EnsurePlannedQuantityAsync(
            s.NewDb().Context, s.Load.Key, s.Release.Key, s.Contract.Code, null);
    }

    [Fact]
    public async Task Deleting_the_release_billed_in_advance_is_refused()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);

        // A exclusão só aceita liberação Pendente: forçada aqui para provar a trava nova, não a de status.
        var db = s.NewDb();
        (await db.Context.SalesShipmentReleases.SingleAsync(r => r.Key == s.Release.Key)).Status = ReleaseStatus.Pending;
        await db.SaveChangesAsync();

        var service = new SalesShipmentReleasesDeleteService(s.NewDb(), NullLogger<SalesShipmentReleasesDeleteService>.Instance);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => service.ExecuteAsync(s.Release.Key));
        Assert.Equal(RemoveMessage(s), e.Message);
    }

    [Fact]
    public async Task Deleting_the_contract_billed_in_advance_is_refused()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);

        var db = s.NewDb();
        (await db.Context.SalesContracts.SingleAsync()).Status = ContractStatus.Draft;
        db.Context.FiscalCoverageLinks.RemoveRange(await db.Context.FiscalCoverageLinks.ToListAsync());
        await db.SaveChangesAsync();

        var context = s.NewDb().Context;
        var service = new SalesContractsDeleteService(context, null!, NullLogger<SalesContractsDeleteService>.Instance);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => service.ExecuteAsync(s.Contract.Key, "tester"));
        Assert.Equal(RemoveMessage(s), e.Message);
    }

    [Fact]
    public async Task Remaining_for_release_is_never_negative()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        // Planejado abaixo do faturado (dado antigo ou gravado por fora das telas).
        var db = s.NewDb();
        (await db.Context.ShipmentLoadsPlannedSalesContracts.SingleAsync()).PlannedQuantity = 30_000m;
        await db.SaveChangesAsync();

        Assert.Equal(0m, await ShipmentLoadAdvanceBilling.RemainingForReleaseAsync(s.Read(), s.Load.Key, s.Release.Key));
    }

    /// <summary>Registra, por SaveChanges, os tipos gravados (Added/Modified/Deleted).</summary>
    private sealed class SaveRecorder : SaveChangesInterceptor
    {
        public List<HashSet<Type>> Saves { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves.Add(eventData.Context!.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(e => e.Entity.GetType()).ToHashSet());
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false, true, "SAPB1")]
    [InlineData(true, false, "SAPB1")]
    [InlineData(true, true, "STANDALONE")]
    public async Task Without_advance_billing_the_load_is_not_written_before_the_document(
        bool advance, bool coverage, string erp)
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: advance, coverageEnabled: coverage, erp: erp);
        await s.ShipAsync(30_000m);

        var recorder = new SaveRecorder();
        await s.Billing(s.NewDb(recorder)).ExecuteAsync(s.Invoice(30_000m, s.Release.Key), "tester");

        // Como antes da tarefa: a primeira gravação é a do documento, e a carga só é gravada depois dela.
        Assert.Contains(typeof(SalesInvoice), recorder.Saves[0]);
        Assert.DoesNotContain(typeof(ShipmentLoad), recorder.Saves[0]);
    }

    [Fact]
    public async Task With_advance_billing_the_load_is_written_first_and_alone()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ShipAsync(30_000m);

        var recorder = new SaveRecorder();
        await s.Billing(s.NewDb(recorder)).ExecuteAsync(s.Invoice(30_000m, s.Release.Key), "tester");

        Assert.Equal([typeof(ShipmentLoad)], recorder.Saves[0]);
        Assert.Contains(typeof(SalesInvoice), recorder.Saves[1]);
    }
}
