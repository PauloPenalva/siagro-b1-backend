using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 10 (desenho §7.5): a NF de produtor que fica no Siagro não carrega cobertura; antes da contranota o
/// usuário registra o PLANO na linha do produtor e o "Gerar contra-nota" o transforma em vínculo Pending da linha
/// correspondente, no mesmo SaveChanges do create da contranota.
/// </summary>
public class PurchaseCoveragePlanTests
{
    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private static PurchaseCoveragePlanService Service(PurchaseCoverageSeed seed, FakeNfeNumberReservationService? reservation = null,
        string erp = "SAPB1", bool? producer = true) =>
        new(seed.Db.Context, TestConfiguration.Erp(erp), reservation ?? new FakeNfeNumberReservationService(),
            new PurchaseCoverageCarrierResolver(seed.Db, producer is { } stays ? new FakeRuralProducerRule(stays) : null));

    private static PurchaseCoverageLinkRequest Request(PurchaseInvoiceItem line, PurchaseContract contract,
        decimal kg, decimal amount, StorageTransaction? tx = null) =>
        new(line.Key!.Value, contract.Key, tx?.Key, kg, amount);

    private static async Task<List<PurchaseCoveragePlan>> ReadPlansAsync(PurchaseCoverageSeed seed)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.PurchaseCoveragePlans.AsNoTracking().ToListAsync();
    }

    // ---------- SaveAsync ----------

    [Fact]
    public async Task Save_stores_a_rounded_plan_on_the_producer_line_without_creating_a_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 6_000m);

        var key = await Service(seed).SaveAsync(Request(line, seed.Contract1, 6_000.0004m, 12_000.004m, tx), "ana");

        var plan = Assert.Single(await ReadPlansAsync(seed));
        Assert.Equal(key, plan.Key);
        Assert.Equal(line.Key, plan.PurchaseInvoiceItemKey);
        Assert.Equal(seed.Contract1.Key, plan.PurchaseContractKey);
        Assert.Equal(tx.Key, plan.StorageTransactionKey);
        Assert.Equal((6_000m, 12_000m, "ana"), (plan.Quantity, plan.Amount, plan.CreatedBy));
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Save_again_the_same_contract_and_transaction_replaces_kg_and_amount()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var first = await Service(seed).SaveAsync(Request(line, seed.Contract1, 30_000m, 60_000m), "ana");

        // 30.000 kg já planejados: sem ignorar o próprio plano, regravar 25.000 estouraria o teto da linha.
        var second = await Service(seed).SaveAsync(Request(line, seed.Contract1, 25_000m, 50_000m), "bia");

        var plan = Assert.Single(await ReadPlansAsync(seed));
        Assert.Equal(first, second);
        Assert.Equal((25_000m, 50_000m), (plan.Quantity, plan.Amount));
    }

    [Fact]
    public async Task Save_same_contract_with_another_transaction_is_another_plan()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await Service(seed).SaveAsync(Request(line, seed.Contract1, 10_000m, 20_000m, tx), "ana");

        await Service(seed).SaveAsync(Request(line, seed.Contract1, 5_000m, 10_000m), "ana");

        Assert.Equal(2, (await ReadPlansAsync(seed)).Count);
    }

    [Fact]
    public async Task Plans_count_in_the_line_ceiling()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        await Service(seed).SaveAsync(Request(line, seed.Contract1, 20_000m, 40_000m), "ana");

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract2, 10_001m, 20_002m), "ana"));

        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.Single(await ReadPlansAsync(seed));
    }

    [Fact]
    public async Task Replacing_a_plan_still_respects_the_ceiling_against_the_other_plans()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        await Service(seed).SaveAsync(Request(line, seed.Contract1, 20_000m, 40_000m), "ana");
        await Service(seed).SaveAsync(Request(line, seed.Contract2, 5_000m, 10_000m), "ana");

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract2, 10_001m, 20_002m), "ana"));

        Assert.Equal(5_000m, (await ReadPlansAsync(seed)).Single(p => p.PurchaseContractKey == seed.Contract2.Key).Quantity);
    }

    [Fact]
    public async Task Save_applies_the_link_rules_such_as_the_contract_supplier()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await seed.Db.Context.BusinessPartners.AddAsync(new BusinessPartner { CardCode = "F0002", CardName = "Outro", TaxId = "98765432100", CardType = "S" });
        await seed.Db.SaveChangesAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var other = await seed.Db.Context.PurchaseContracts.SingleAsync(c => c.Key == seed.Contract2.Key);
        other.CardCode = "F0002";
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract2, 1_000m, 2_000m), "ana"));

        Assert.Equal("O contrato PC-2 é de outro fornecedor.", ex.Message);
        Assert.Empty(await ReadPlansAsync(seed));
    }

    [Fact]
    public async Task Save_with_zero_kg_or_amount_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract1, 0m, 2_000m), "ana"));

        Assert.Equal("Informe kg e valor maiores que zero.", ex.Message);
    }

    [Fact]
    public async Task Save_with_the_switch_off_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract1, 1_000m, 2_000m), "ana"));

        Assert.Equal(PurchaseCoverageCreateLinkService.DisabledMessage, ex.Message);
    }

    [Fact]
    public async Task Save_on_an_invoice_that_carries_its_own_coverage_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, producer: null).SaveAsync(Request(line, seed.Contract1, 1_000m, 2_000m), "ana"));

        Assert.Equal("Esta NF não usa plano de cobertura: vincule direto.", ex.Message);
        Assert.Empty(await ReadPlansAsync(seed));
    }

    [Fact]
    public async Task Save_on_a_producer_invoice_that_already_has_a_counter_note_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, line) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, line);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync(Request(line, seed.Contract1, 1_000m, 2_000m), "ana"));

        Assert.Equal("Esta NF não usa plano de cobertura: vincule direto.", ex.Message);
    }

    [Fact]
    public async Task Save_on_an_unknown_line_is_not_found()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).SaveAsync(
            new PurchaseCoverageLinkRequest(Guid.NewGuid(), seed.Contract1.Key, null, 1_000m, 2_000m), "ana"));

        Assert.Equal("Linha de documento de entrada não encontrada.", ex.Message);
    }

    [Fact]
    public async Task Save_takes_the_lock_once_on_the_producer_invoice_and_releases_it()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, line) = await seed.AddProducerInvoiceAsync();
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).SaveAsync(Request(line, seed.Contract1, 1_000m, 2_000m), "ana");

        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal([producer.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Save_with_a_busy_lock_refuses_before_validating_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();

        // Contrato inexistente seria recusado pela regra; com a trava ocupada, quem responde é a trava.
        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }).SaveAsync(
                new PurchaseCoverageLinkRequest(line.Key!.Value, Guid.NewGuid(), null, 1_000m, 2_000m), "ana"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
        Assert.Empty(await ReadPlansAsync(seed));
    }

    // ---------- RemoveAsync ----------

    [Fact]
    public async Task Remove_deletes_the_plan_under_the_producer_lock()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, line) = await seed.AddProducerInvoiceAsync();
        var plan = await seed.AddPlanAsync(line, seed.Contract1, 6_000m, 12_000m);
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).RemoveAsync(plan.Key);

        Assert.Empty(await ReadPlansAsync(seed));
        Assert.Equal([producer.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Remove_with_a_busy_lock_refuses_and_keeps_the_plan()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var plan = await seed.AddPlanAsync(line, seed.Contract1, 6_000m, 12_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }).RemoveAsync(plan.Key));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
        Assert.Single(await ReadPlansAsync(seed));
    }

    [Fact]
    public async Task Remove_of_an_unknown_plan_is_not_found()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).RemoveAsync(Guid.NewGuid()));

        Assert.Equal("Plano de cobertura não encontrado.", ex.Message);
    }

    // ---------- "Gerar contra-nota" ----------

    private const string ContractCode1 = "PC-1";
    private const string ContractCode2 = "PC-2";

    /// <summary>Unidade de trabalho que registra, a cada gravação, o que estava enfileirado, e pode derrubar a gravação.</summary>
    private sealed class RecordingUnitOfWork(UnitOfWork inner, bool failSave = false) : IUnitOfWork
    {
        public List<(int Links, int DeletedPlans)> Saves { get; } = [];
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();

        public Task SaveChangesAsync()
        {
            var entries = Context.ChangeTracker.Entries();
            Saves.Add((entries.Count(e => e.Entity is FiscalCoverageLink && e.State == EntityState.Added),
                entries.Count(e => e.Entity is PurchaseCoveragePlan && e.State == EntityState.Deleted)));
            return failSave ? throw new InvalidOperationException("queda no SaveChanges") : inner.SaveChangesAsync();
        }
    }

    /// <summary>Cenário SAPB1 da contra-nota (TRIGO 500 KG × R$ 125,00) com dois contratos aprovados do produtor e um romaneio no PC-1.</summary>
    private static async Task<(CounterNoteSapScenario S, PurchaseInvoiceItem ProducerLine, PurchaseContract C1, PurchaseContract C2,
        StorageTransaction Tx)> ScenarioAsync()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var context = s.Db.Context;
        PurchaseContract Contract(string code) => new()
        {
            Key = Guid.NewGuid(), Code = code, CardCode = PurchaseNfeTestSeed.Supplier, ItemCode = "TRIGO",
            UnitOfMeasureCode = "KG", HarvestSeasonCode = "25/26", Status = ContractStatus.Approved,
            TotalVolume = 1_000_000m, FreightTerms = FreightTerms.Cif, DeliveryLocationCode = "01",
        };
        var c1 = Contract(ContractCode1);
        var c2 = Contract(ContractCode2);
        context.PurchaseContracts.AddRange(c1, c2);
        var tx = new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "RM-PLAN-1", BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier,
            ItemCode = "TRIGO", UnitOfMeasureCode = "KG", WarehouseCode = "PORTO", TruckCode = "ABC1D23",
            TransactionType = StorageTransactionType.Purchase, TransactionStatus = StorageTransactionsStatus.Confirmed,
            TransactionDate = new DateTime(2026, 11, 29), GrossWeight = 300m, NetWeight = 300m,
        };
        context.StorageTransactions.Add(tx);
        // Revisão final I1: o plano é revalidado na transferência como vínculo — o romaneio precisa estar alocado no PC-1.
        context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = c1.Key, StorageTransactionKey = tx.Key, Volume = 300m });
        await s.Db.SaveChangesAsync();
        var line = (await s.LoadAsync(s.ProducerKey)).Items.Single();
        context.ChangeTracker.Clear();
        return (s, line, c1, c2, tx);
    }

    /// <summary>Plano gravado direto. Plano só existe com a cobertura de compra ligada (revisão final I1): liga a chave antes.</summary>
    private static async Task AddPlanAsync(CounterNoteSapScenario s, Guid lineKey, Guid contractKey, decimal kg, decimal amount,
        Guid? transactionKey = null)
    {
        await SwitchAsync(s, true);
        s.Db.Context.PurchaseCoveragePlans.Add(new PurchaseCoveragePlan
        {
            Key = Guid.NewGuid(), PurchaseInvoiceItemKey = lineKey, PurchaseContractKey = contractKey,
            StorageTransactionKey = transactionKey, Quantity = kg, Amount = amount, CreatedAt = DateTime.Now, CreatedBy = "teste",
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    private static async Task<(List<FiscalCoverageLink> Links, List<PurchaseCoveragePlan> Plans)> ReadAsync(CounterNoteSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return (await s.Db.Context.FiscalCoverageLinks.AsNoTracking().ToListAsync(),
            await s.Db.Context.PurchaseCoveragePlans.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Counter_note_creation_turns_each_plan_into_a_pending_link_and_deletes_the_plans_in_the_first_save()
    {
        var (s, producerLine, c1, c2, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        await AddPlanAsync(s, producerLine.Key!.Value, c2.Key, 200m, 25_000m);
        var unit = new RecordingUnitOfWork(s.Db);

        var note = await s.Service(unit: unit).ExecuteAsync(s.ProducerKey, "carla");

        var noteLine = note.Items.Single();
        var (links, plans) = await ReadAsync(s);
        Assert.Empty(plans);
        Assert.Equal(2, links.Count);
        Assert.All(links, l =>
        {
            Assert.Equal(noteLine.Key, l.PurchaseInvoiceItemKey);
            Assert.Equal((FiscalCoverageSide.Purchase, FiscalCoverageKind.Invoice, FiscalCoverageOrigin.Manual, FiscalCoverageStatus.Pending, "carla"),
                (l.Side, l.Kind, l.Origin, l.Status, l.CreatedBy));
        });
        var withTransaction = links.Single(l => l.PurchaseContractKey == c1.Key);
        Assert.Equal((tx.Key, 300m, 37_500m), (withTransaction.StorageTransactionKey, withTransaction.Quantity, withTransaction.Amount));
        var contractOnly = links.Single(l => l.PurchaseContractKey == c2.Key);
        Assert.Equal((null, 200m, 25_000m), (contractOnly.StorageTransactionKey, contractOnly.Quantity, contractOnly.Amount));
        // Vínculos e exclusão dos planos entram juntos na PRIMEIRA gravação (a que cria a contranota).
        Assert.Equal((2, 2), unit.Saves[0]);
        Assert.All(unit.Saves.Skip(1), x => Assert.Equal((0, 0), x));
    }

    [Fact]
    public async Task Counter_note_creation_without_plans_creates_no_link()
    {
        var (s, _, _, _, _) = await ScenarioAsync();

        await s.Service().ExecuteAsync(s.ProducerKey, "carla");

        var (links, plans) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Empty(plans);
    }

    [Fact]
    public async Task Counter_note_refused_before_the_transfer_keeps_the_plans()
    {
        // Recusa da validação do próprio "Gerar contra-nota", ANTES do enfileiramento: só prova que nada é tocado.
        var (s, producerLine, c1, _, _) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m);
        // Unidade da linha diferente da do estoque no SAP ("KG"): a criação é recusada antes de qualquer escrita.
        await s.UpdateProducerAsync(p => p.Items.Single().UnitOfMeasureCode = "SC");

        await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        var (links, plans) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Single(plans);
    }

    [Fact]
    public async Task Counter_note_refused_inside_the_inner_create_restores_the_plans_in_the_tracker()
    {
        var (s, producerLine, c1, c2, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        await AddPlanAsync(s, producerLine.Key!.Value, c2.Key, 200m, 25_000m);
        // Contrato inexistente na linha do produtor: copiado para a contra-nota, é recusado pelo create interno, DEPOIS do enfileiramento.
        await s.UpdateProducerAsync(p => p.Items.Single().PurchaseContractKey = Guid.NewGuid());
        var unit = new RecordingUnitOfWork(s.Db);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service(unit: unit).ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal("Contrato de compra informado na linha não foi encontrado.", ex.Message);
        Assert.Empty(unit.Saves);
        Assert.DoesNotContain(s.Db.Context.ChangeTracker.Entries(),
            e => e.Entity is FiscalCoverageLink or PurchaseCoveragePlan && e.State is EntityState.Added or EntityState.Deleted);
        Assert.Equal(2, s.Db.Context.ChangeTracker.Entries<PurchaseCoveragePlan>().Count(e => e.State == EntityState.Unchanged));
        // Um SaveChanges qualquer do mesmo contexto não apaga plano nem cria vínculo.
        await s.Db.SaveChangesAsync();
        var (links, plans) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Equal(2, plans.Count);
    }

    // ---------- trava do documento do produtor na criação da contra-nota ----------

    private static async Task SwitchAsync(CounterNoteSapScenario s, bool on)
    {
        var settings = await s.Db.Context.SapIntegrationSettings.SingleAsync();
        settings.FiscalCoverageEnabled = on;
        settings.PurchaseCoverageEnabled = on;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Counter_note_creation_with_the_switch_on_locks_the_producer_document_and_releases_it()
    {
        var (s, _, _, _, _) = await ScenarioAsync();
        await SwitchAsync(s, true);
        var reservation = new FakeNfeNumberReservationService();

        await s.Service(reservation: reservation).ExecuteAsync(s.ProducerKey, "carla");

        Assert.Equal([s.ProducerKey], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Counter_note_creation_releases_the_lock_when_it_is_refused()
    {
        var (s, _, _, _, _) = await ScenarioAsync();
        await SwitchAsync(s, true);
        await s.UpdateProducerAsync(p => p.Items.Single().UnitOfMeasureCode = "SC");
        var reservation = new FakeNfeNumberReservationService();

        await Assert.ThrowsAsync<DefaultException>(() => s.Service(reservation: reservation).ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal([s.ProducerKey], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Counter_note_creation_with_the_switch_off_takes_no_lock()
    {
        var (s, _, _, _, _) = await ScenarioAsync();
        var reservation = new FakeNfeNumberReservationService();

        await s.Service(reservation: reservation).ExecuteAsync(s.ProducerKey, "carla");

        Assert.Equal(0, reservation.LockAttempts);
    }

    [Fact]
    public async Task Counter_note_creation_in_standalone_takes_no_lock_even_with_the_switch_on()
    {
        var (s, _, _, _, _) = await ScenarioAsync();
        await SwitchAsync(s, true);
        var reservation = new FakeNfeNumberReservationService();

        // Em STANDALONE a criação cai na regra da filial (não emite NF-e pelo Siagro): recusa, mas sem tocar na trava.
        await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service(erp: "STANDALONE", reservation: reservation).ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(0, reservation.LockAttempts);
    }

    [Fact]
    public async Task Counter_note_creation_with_a_busy_lock_refuses_and_writes_nothing()
    {
        var (s, producerLine, c1, _, _) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m);
        await SwitchAsync(s, true);
        var unit = new RecordingUnitOfWork(s.Db);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service(unit: unit, reservation: new FakeNfeNumberReservationService { EmissionBusy = true })
                .ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
        Assert.Empty(unit.Saves);
        var (links, plans) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Single(plans);
        Assert.False(await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.ProducerInvoiceKey == s.ProducerKey));
    }

    [Fact]
    public async Task Failed_save_of_the_counter_note_keeps_the_plans_and_leaves_nothing_enqueued()
    {
        var (s, producerLine, c1, _, _) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m);
        var unit = new RecordingUnitOfWork(s.Db, failSave: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Service(unit: unit).ExecuteAsync(s.ProducerKey, "carla"));

        // Nada de vínculo nem de exclusão de plano ficou no change tracker: um SaveChanges posterior não os gravaria.
        Assert.DoesNotContain(s.Db.Context.ChangeTracker.Entries(),
            e => e.Entity is FiscalCoverageLink or PurchaseCoveragePlan && e.State is EntityState.Added or EntityState.Deleted);
        var (links, plans) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Single(plans);
    }

    [Fact]
    public async Task Plan_without_a_matching_counter_note_line_refuses_with_the_line_number()
    {
        var (s, producerLine, c1, _, _) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m);
        var producer = await s.LoadAsync(s.ProducerKey);
        var strayLine = new PurchaseInvoiceItem { Key = Guid.NewGuid(), ProducerInvoiceItemKey = Guid.NewGuid() };

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoveragePlanTransfer.EnqueueAsync(s.Db.Context, producer, [strayLine], "carla", settings: null));

        Assert.Equal("O plano de cobertura da linha 1 não tem linha correspondente na contra-nota.", ex.Message);
        Assert.DoesNotContain(s.Db.Context.ChangeTracker.Entries(),
            e => e.Entity is FiscalCoverageLink or PurchaseCoveragePlan && e.State is EntityState.Added or EntityState.Deleted);
    }

    [Fact]
    public async Task Authorized_counter_note_activates_the_transferred_link_and_creates_the_firm_on_the_producer_line()
    {
        var (s, producerLine, c1, _, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        var note = await s.Service().ExecuteAsync(s.ProducerKey, "carla");
        s.Db.Context.ChangeTracker.Clear();
        var noteRow = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == note.Key);
        noteRow.NfeStatus = NfeStatus.Authorized;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: s.Base.Service(),
                issuanceGate: TaxTestServices.IssuanceGate(s.Db, "SAPB1"))
            .ConfirmAfterNfeAsync(note.Key, "carla");

        var (links, _) = await ReadAsync(s);
        var link = Assert.Single(links);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
        var firm = Assert.Single(await s.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation).ToListAsync());
        Assert.Equal((link.Key, s.ProducerKey, c1.Key), (firm.OriginKey, firm.PurchaseInvoiceKey, firm.PurchaseContractKey));
    }

    // ---------- revisão final I1: o plano é revalidado na transferência ----------

    private const string PlanRefusalPrefix = "Plano de cobertura da linha 1: ";

    /// <summary>A contra-nota não foi criada e os planos ficaram como estavam.</summary>
    private static async Task AssertNothingTransferredAsync(CounterNoteSapScenario s, int plans)
    {
        var (links, saved) = await ReadAsync(s);
        Assert.Empty(links);
        Assert.Equal(plans, saved.Count);
        Assert.False(await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.ProducerInvoiceKey == s.ProducerKey));
    }

    /// <summary>
    /// Cenário A do revisor: o plano de 500 kg ficou maior que a linha do produtor, editada para 400 kg sem passar pelo
    /// interceptor (ex.: antes desta correção). Sem a revalidação, o vínculo de 500 kg nasceria numa linha de 400 kg e o
    /// firme, ao autorizar, seria 500 × total ÷ 400 = 125% da nota.
    /// </summary>
    [Fact]
    public async Task Counter_note_creation_refuses_a_plan_larger_than_the_line_and_writes_nothing()
    {
        var (s, producerLine, c1, _, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 500m, 62_500m, tx.Key);
        await s.UpdateProducerAsync(p => p.Items.Single().Quantity = 400m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(PlanRefusalPrefix + "O vínculo passa do saldo da NF. Disponível: 400,000 kg e R$ 50.000,00.", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 1);
    }

    /// <summary>Dois planos que cabem cada um, mas não juntos: o segundo vê o primeiro (staged) e recusa.</summary>
    [Fact]
    public async Task Counter_note_creation_counts_the_plans_already_transferred_in_the_same_creation()
    {
        var (s, producerLine, c1, c2, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        await AddPlanAsync(s, producerLine.Key!.Value, c2.Key, 200m, 25_000m);
        await s.UpdateProducerAsync(p => p.Items.Single().Quantity = 450m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        Assert.StartsWith(PlanRefusalPrefix + "O vínculo passa do saldo da NF. Disponível: 150,000 kg", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 2);
    }

    /// <summary>Cenário B do revisor: o romaneio do plano foi cancelado depois de o plano ser gravado.</summary>
    [Fact]
    public async Task Counter_note_creation_refuses_a_plan_whose_romaneio_was_cancelled()
    {
        var (s, producerLine, c1, _, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        var row = await s.Db.Context.StorageTransactions.SingleAsync(t => t.Key == tx.Key);
        row.TransactionStatus = StorageTransactionsStatus.Cancelled;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(PlanRefusalPrefix + "O romaneio RM-PLAN-1 está cancelado.", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 1);
    }

    /// <summary>Cenário B do revisor: o romaneio do plano perdeu a alocação no contrato do plano.</summary>
    [Fact]
    public async Task Counter_note_creation_refuses_a_plan_whose_romaneio_lost_the_allocation()
    {
        var (s, producerLine, c1, _, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        s.Db.Context.PurchaseContractsAllocations.RemoveRange(
            await s.Db.Context.PurchaseContractsAllocations.Where(a => a.StorageTransactionKey == tx.Key).ToListAsync());
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(PlanRefusalPrefix + "O romaneio RM-PLAN-1 não está alocado no contrato PC-1.", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 1);
    }

    // ---------- re-revisão: na transferência o plano revalida só teto e romaneio ----------

    /// <summary>Plano gravado direto com criação e chave dadas (ordem da transferência: CreatedAt, depois Key).</summary>
    private static async Task AddPlanAtAsync(CounterNoteSapScenario s, Guid lineKey, Guid contractKey, decimal kg, decimal amount,
        DateTime createdAt, Guid key)
    {
        await SwitchAsync(s, true);
        s.Db.Context.PurchaseCoveragePlans.Add(new PurchaseCoveragePlan
        {
            Key = key, PurchaseInvoiceItemKey = lineKey, PurchaseContractKey = contractKey,
            Quantity = kg, Amount = amount, CreatedAt = createdAt, CreatedBy = "conversao",
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    private static Guid OrderedKey(byte first) => new([first, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, first]);

    /// <summary>Linha do produtor do exemplo do revisor: 6.000 kg, R$ 20.000,00.</summary>
    private static Task SixThousandKgLineAsync(CounterNoteSapScenario s) => s.UpdateProducerAsync(p =>
    {
        var line = p.Items.Single();
        line.Quantity = 6_000m;
        line.UnitPrice = 20_000m / 6_000m;
    });

    /// <summary>
    /// Exemplo do revisor (I-A): seis linhas antigas de 1.000 kg convertidas em planos numa linha de 6.000 kg / R$ 20.000,00.
    /// Os valores são os da conversão (kg × total ÷ kg da linha, 2 casas, limitado ao que resta): R$ 3.333,33 cada, R$ 19.999,98
    /// no total. A proporção pelo SALDO esperaria R$ 3.333,35 no sexto (diferença de 0,02) e recusava a contra-nota inteira.
    /// </summary>
    [Fact]
    public async Task Converted_plans_priced_on_the_whole_line_transfer_as_six_pending_links()
    {
        var (s, producerLine, c1, _, _) = await ScenarioAsync();
        await SixThousandKgLineAsync(s);
        var amount = decimal.Round(1_000m * 20_000m / 6_000m, 2, MidpointRounding.ToEven);
        for (var i = 0; i < 6; i++)
            await AddPlanAtAsync(s, producerLine.Key!.Value, c1.Key, 1_000m, amount, new DateTime(2026, 12, 20, 8, 0, i), Guid.NewGuid());

        var note = await s.Service().ExecuteAsync(s.ProducerKey, "carla");

        var (links, plans) = await ReadAsync(s);
        Assert.Empty(plans);
        Assert.Equal(6, links.Count);
        Assert.All(links, l => Assert.Equal((FiscalCoverageStatus.Pending, 1_000m, 3_333.33m), (l.Status, l.Quantity, l.Amount)));
        // Não somam o total da linha: R$ 19.999,98 (arredondamento da conversão, fora desta correção).
        Assert.Equal(19_999.98m, links.Sum(l => l.Amount));
        Assert.Equal(20_000m, note.Items.Single().Total);
    }

    /// <summary>
    /// Partes do Split da última linha antiga: mesma criação, ordem decidida pela chave. Com a proporção pelo saldo, uma
    /// das duas ordens (ou as duas) recusava por 0,02; agora qualquer ordem passa.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Split_shares_of_a_converted_row_transfer_in_any_order(bool largerFirst)
    {
        var (s, producerLine, c1, c2, _) = await ScenarioAsync();
        await SixThousandKgLineAsync(s);
        for (var i = 0; i < 5; i++)
            await AddPlanAtAsync(s, producerLine.Key!.Value, c1.Key, 1_000m, 3_333.33m, new DateTime(2026, 12, 20, 8, 0, i), Guid.NewGuid());
        var at = new DateTime(2026, 12, 20, 9, 0, 0);
        await AddPlanAtAsync(s, producerLine.Key!.Value, c1.Key, 500m, 1_666.67m, at, OrderedKey(largerFirst ? (byte)1 : (byte)2));
        await AddPlanAtAsync(s, producerLine.Key!.Value, c2.Key, 500m, 1_666.66m, at, OrderedKey(largerFirst ? (byte)2 : (byte)1));

        await s.Service().ExecuteAsync(s.ProducerKey, "carla");

        var (links, plans) = await ReadAsync(s);
        Assert.Empty(plans);
        Assert.Equal(7, links.Count);
        Assert.Equal(19_999.98m, links.Sum(l => l.Amount));
    }

    /// <summary>I-B: contrato encerrado depois da entrega não trava a contra-nota (o plano foi validado ao nascer).</summary>
    [Fact]
    public async Task Plan_whose_contract_was_finished_transfers()
    {
        var (s, producerLine, c1, _, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        (await s.Db.Context.PurchaseContracts.SingleAsync(c => c.Key == c1.Key)).Status = ContractStatus.Finished;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await s.Service().ExecuteAsync(s.ProducerKey, "carla");

        var (links, plans) = await ReadAsync(s);
        Assert.Empty(plans);
        var link = Assert.Single(links);
        Assert.Equal((c1.Key, tx.Key, 300m, 37_500m), (link.PurchaseContractKey, link.StorageTransactionKey, link.Quantity, link.Amount));
    }

    /// <summary>Teto de R$ da linha (R$ 62.500,00): um centavo a mais é tolerado; dois centavos recusam sem gravar nada.</summary>
    [Theory]
    [InlineData("25000.01", true)]
    [InlineData("25000.02", false)]
    public async Task Amount_ceiling_of_the_receiving_line_allows_one_cent(string secondAmount, bool passes)
    {
        var (s, producerLine, c1, c2, tx) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, c1.Key, 300m, 37_500m, tx.Key);
        await AddPlanAsync(s, producerLine.Key!.Value, c2.Key, 200m, decimal.Parse(secondAmount, System.Globalization.CultureInfo.InvariantCulture));

        if (passes)
        {
            await s.Service().ExecuteAsync(s.ProducerKey, "carla");
            Assert.Equal(2, (await ReadAsync(s)).Links.Count);
            return;
        }

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));
        Assert.StartsWith(PlanRefusalPrefix + "O vínculo passa do saldo da NF.", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 2);
    }

    /// <summary>Contrato do plano apagado: recusa (o contrato precisa existir).</summary>
    [Fact]
    public async Task Plan_whose_contract_no_longer_exists_is_refused()
    {
        var (s, producerLine, _, _, _) = await ScenarioAsync();
        await AddPlanAsync(s, producerLine.Key!.Value, Guid.NewGuid(), 300m, 37_500m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "carla"));

        Assert.Equal(PlanRefusalPrefix + "Contrato não encontrado.", ex.Message);
        await AssertNothingTransferredAsync(s, plans: 1);
    }

    // ---------- revisão final: dependência que falta não degrada em silêncio ----------

    [Fact]
    public async Task Counter_note_creation_with_the_switch_on_and_no_lock_service_fails_loudly()
    {
        var (s, _, _, _, _) = await ScenarioAsync();
        await SwitchAsync(s, true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Service(withoutReservation: true).ExecuteAsync(s.ProducerKey, "carla"));

        Assert.False(await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.ProducerInvoiceKey == s.ProducerKey));
    }

    [Fact]
    public async Task Counter_note_creation_with_the_switch_off_and_no_lock_service_works_as_before()
    {
        var (s, _, _, _, _) = await ScenarioAsync();

        await s.Service(withoutReservation: true).ExecuteAsync(s.ProducerKey, "carla");

        Assert.True(await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.ProducerInvoiceKey == s.ProducerKey));
    }
}
