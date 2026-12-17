using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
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

    /// <summary>Roda <paramref name="action"/> uma vez, dentro da primeira gravação do contexto do faturamento.</summary>
    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await action();
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false, true, "SAPB1")]
    [InlineData(true, true, "STANDALONE")]
    public async Task Without_advance_billing_a_load_saved_meanwhile_does_not_bring_the_billing_down(
        bool advance, bool coverage, string erp)
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: advance, coverageEnabled: coverage, erp: erp);
        await s.ShipAsync(30_000m);

        // Outra operação grava a linha da carga entre a guarda e o recálculo (nova RowVersion), como antes desta tarefa.
        var other = new BeforeFirstSave(() => s.ChangeAsync((_, load) => load.UpdatedAt = DateTime.Now));
        await s.Billing(s.NewDb(other)).ExecuteAsync(s.Invoice(30_000m, s.Release.Key), "tester");

        Assert.True(other.Fired);
        await using var read = s.Read();
        Assert.Single(await read.SalesInvoices.AsNoTracking().ToListAsync());
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await read.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
    }

    private const string AdvanceNotShipped =
        "A carga CG000001 já tem NF antecipada e ainda não foi expedida. Vincule os romaneios antes de faturar.";

    [Fact]
    public async Task AdvanceInvoiced_load_with_the_feature_off_asks_for_the_shipment()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);
        await s.ChangeAsync((context, _) => context.SapIntegrationSettings.Single().AdvanceBillingEnabled = false);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(1_000m));
        Assert.Equal(AdvanceNotShipped, e.Message);
    }

    [Fact]
    public async Task AdvanceInvoiced_load_through_the_sap_link_asks_for_the_shipment()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);

        // O vínculo de NF do SAP não passa a liberação.
        var guard = new ShipmentLoadsBillingGuardService(s.NewDb().Context, TestConfiguration.Erp("SAPB1"));
        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            guard.EnsureCanBillAsync(s.Load.Key, 1_000m, AdvanceBillingScenario.Carrier));
        Assert.Equal(AdvanceNotShipped, e.Message);
    }

    [Fact]
    public async Task Fully_returned_advance_note_frees_the_planned()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var note = await s.BillAsync(40_000m);

        // Devolução confirmada da NF inteira; a NF fica Devolvida (continua "viva" para o recálculo).
        var db = s.NewDb();
        var stored = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == note.Key);
        stored.InvoiceStatus = InvoiceStatus.Returned;
        var returnDoc = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = AdvanceBillingScenario.CardCode, BranchCode = "01",
            InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Confirmed, SalesInvoiceOriginKey = note.Key,
            InvoiceDate = new DateTime(2026, 12, 17),
        };
        returnDoc.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 40_000m,
            UnitPrice = AdvanceBillingScenario.Price, SalesInvoiceItemOriginKey = stored.Items.Single().Key,
        });
        db.Context.SalesInvoices.Add(returnDoc);
        await db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, s.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();

        Assert.Equal(ShipmentLoadStatus.Planned, (await s.LoadAsync()).Status);
        Assert.Equal(40_000m, await ShipmentLoadAdvanceBilling.RemainingForReleaseAsync(s.Read(), s.Load.Key, s.Release.Key));
        Assert.Equal(0m, await ShipmentLoadAdvanceBilling.BilledInAdvanceAsync(s.Read(), s.Load.Key, s.Release.Key));

        // Nova NF antecipada pelo planejado inteiro.
        var again = await s.BillAsync(40_000m);
        await using var read = s.Read();
        Assert.True((await read.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == again.Key)).IsAdvanceBilling);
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
