using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageAddresses;
using SiagroB1.Application.Services.StorageEntryTransactions;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using R = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationRules;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 12 (RE8): romaneio com NF vinculada (vínculo de compra não estornado) não troca de fornecedor, não
/// perde a alocação daquele contrato e não é cancelado nem estornado até o vínculo ser estornado. A guarda decide pelo DADO.
/// ⚠️ Estes testes provam a guarda de SERVIÇO: o interceptor da tarefa 9, sozinho, ESTORNARIA o vínculo no cancelamento em
/// vez de recusar, e o InMemory não desfaz gravação no rollback — por isso cada recusa confere também que nada mudou.
/// </summary>
public class PurchaseCoverageSwapGuardTests
{
    private static string DocOf(PurchaseInvoice invoice) =>
        R.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);

    private static PurchaseContractsAllocationDeleteService AllocationDelete(UnitOfWork db, string erp = "SAPB1") =>
        new(db, NullLogger<PurchaseContractsAllocationDeleteService>.Instance, TestConfiguration.Erp(erp));

    /// <summary>Romaneio lançado na tela de romaneios (a origem que o cancelamento e a troca exigem).</summary>
    private static async Task<StorageTransaction> ScreenTransactionAsync(
        PurchaseCoverageSeed seed, PurchaseContract? contract, StorageTransactionType type = StorageTransactionType.Purchase,
        decimal net = 30_000m)
    {
        var tx = await seed.AddTransactionAsync(contract, net, type);
        tx.TransactionOrigin = TransactionCode.StorageTransaction;
        tx.TransactionTime = "10:30:00";
        await seed.Db.SaveChangesAsync();
        return tx;
    }

    private static async Task<Guid> AllocationKeyAsync(PurchaseCoverageSeed seed, Guid transactionKey, Guid contractKey)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.PurchaseContractsAllocations.AsNoTracking()
            .Where(a => a.StorageTransactionKey == transactionKey && a.PurchaseContractKey == contractKey)
            .Select(a => a.Key).SingleAsync();
    }

    private static async Task<int> AllocationCountAsync(PurchaseCoverageSeed seed, Guid transactionKey)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.PurchaseContractsAllocations.CountAsync(a => a.StorageTransactionKey == transactionKey);
    }

    private static async Task<StorageTransactionsStatus> StatusAsync(PurchaseCoverageSeed seed, Guid transactionKey)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.StorageTransactions.AsNoTracking().Where(t => t.Key == transactionKey)
            .Select(t => t.TransactionStatus).SingleAsync();
    }

    // ───────────────────────── a guarda ─────────────────────────

    [Fact]
    public async Task Guard_refuses_with_the_swap_message_naming_the_transaction_the_document_and_the_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(
            $"O romaneio {tx.Code} tem a NF {DocOf(invoice)} vinculada ao contrato PC-1. Estorne o vínculo de cobertura antes de continuar.",
            error.Message);
    }

    [Fact]
    public async Task Guard_passes_without_a_link_and_with_a_link_of_another_transaction()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var linked = await seed.AddTransactionAsync(seed.Contract1);
        var other = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, linked);

        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, other.Key);
    }

    [Theory]
    [InlineData(FiscalCoverageStatus.Pending)]
    [InlineData(FiscalCoverageStatus.Active)]
    public async Task Guard_refuses_a_pending_or_active_link(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx, status);

        await Assert.ThrowsAsync<DefaultException>(() => PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key));
    }

    [Fact]
    public async Task Guard_never_refuses_a_reversed_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx, FiscalCoverageStatus.Reversed);

        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key);
        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key, seed.Contract1.Key);
    }

    [Fact]
    public async Task Guard_with_a_contract_looks_only_at_the_links_of_that_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);

        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key, seed.Contract2.Key);
        await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key, seed.Contract1.Key));
    }

    [Fact]
    public async Task Guard_names_the_first_link_by_creation_date()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(quantity: 60_000m);
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        var newer = await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var older = await seed.AddLinkAsync(line, seed.Contract2, 30_000m, 60_000m, tx);
        newer.CreatedAt = new DateTime(2026, 12, 10);
        older.CreatedAt = new DateTime(2026, 12, 2);
        await seed.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key));

        Assert.Contains("PC-2", error.Message);
    }

    [Fact]
    public async Task Guard_uses_the_counter_note_own_number_when_the_link_is_on_its_line()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m, tx);

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, tx.Key));

        Assert.Contains($"a NF {DocOf(note)} ", error.Message);
        Assert.DoesNotContain(DocOf(producer), error.Message);
    }

    // ───────────────────────── exclusão da alocação ─────────────────────────

    [Fact]
    public async Task Deleting_the_allocation_of_the_contract_that_has_the_link_is_refused_and_nothing_is_written()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract1.Key);

        var error = await Assert.ThrowsAsync<DefaultException>(() => AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(1, await AllocationCountAsync(seed, tx.Key));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Fact]
    public async Task Deleting_the_allocation_of_ANOTHER_contract_of_the_same_transaction_goes_through()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, net: 10_000m);
        seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 5_000m });
        await seed.Db.SaveChangesAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract2.Key);

        await AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester");

        Assert.Equal(1, await AllocationCountAsync(seed, tx.Key));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Theory]
    [InlineData(StorageTransactionType.PurchaseReturn)]
    [InlineData(StorageTransactionType.PurchaseDischargeLoss)]
    public async Task Deleting_the_allocation_of_a_type_9_or_16_transaction_with_a_link_is_refused_too(StorageTransactionType type)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.Return);
        var tx = await seed.AddTransactionAsync(seed.Contract1, type: type);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract1.Key);

        await Assert.ThrowsAsync<DefaultException>(() => AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester"));

        Assert.Equal(1, await AllocationCountAsync(seed, tx.Key));
    }

    [Fact]
    public async Task Deleting_the_allocation_with_only_a_reversed_link_goes_through()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx, FiscalCoverageStatus.Reversed);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract1.Key);

        await AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester");

        Assert.Equal(0, await AllocationCountAsync(seed, tx.Key));
    }

    [Fact]
    public async Task A_cascade_that_deletes_the_allocation_is_refused_before_cancelling_anything()
    {
        // StorageEntryTransactionsCancelService: transação + rollback no catch, e a alocação sai ANTES de qualquer outra gravação.
        // ⚠️ O InMemory não desfaz no rollback: se só a guarda do cancelamento do romaneio recusasse, a alocação já teria sumido.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var purchase = await ScreenTransactionAsync(seed, seed.Contract1);
        var receipt = await ScreenTransactionAsync(seed, null, StorageTransactionType.Receipt);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, purchase);
        var db = seed.NewDb();
        var entry = new StorageEntryTransaction
        {
            Key = Guid.NewGuid(), PurchaseStorageTransactionKey = purchase.Key, ReceiptStorageTransactionKey = receipt.Key,
            PurchaseContractKey = seed.Contract1.Key, StorageAddressCode = "LOTE-01", Status = StorageEntryTransactionStatus.Confirmed,
            AllocatedVolume = 30_000m, ReceiptNetWeight = 30_000m,
        };
        db.Context.StorageEntryTransactions.Add(entry);
        await db.SaveChangesAsync();
        var service = new StorageEntryTransactionsCancelService(
            db, AllocationDelete(db),
            new StorageTransactionsCancelService(db, new ShipmentReleasesRecalculateShippedService(db.Context)),
            new FixedBalance(1_000_000m));

        var error = await Assert.ThrowsAsync<ApplicationException>(() => service.ExecuteAsync(entry.Key, "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(purchase.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(1, await AllocationCountAsync(seed, purchase.Key));
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, purchase.Key));
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, receipt.Key));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
        await using var check = seed.FreshContext();
        Assert.Equal(StorageEntryTransactionStatus.Confirmed, (await check.StorageEntryTransactions.SingleAsync()).Status);
    }

    private sealed class FixedBalance(decimal balance) : IStorageAddressBalanceReader
    {
        public decimal GetBalance(string storageAddressCode) => balance;
    }

    [Fact]
    public async Task A_discharge_plan_with_a_link_on_its_second_transaction_is_refused_before_the_first_is_cancelled()
    {
        // PurchaseDischargeTransactionsSyncService.ApplyAsync cancela e grava romaneio por romaneio (CommitMode.Auto):
        // sem a pré-checagem do plano inteiro, o primeiro já estaria cancelado quando a guarda recusasse o segundo.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.Return);
        var first = await seed.AddTransactionAsync(seed.Contract1, 10_000m, StorageTransactionType.PurchaseDischargeLoss);
        var second = await seed.AddTransactionAsync(seed.Contract1, 10_000m, StorageTransactionType.PurchaseDischargeLoss);
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, second);
        var plan = new PurchaseDischargeSyncPlan
        {
            SalesInvoiceItemKey = Guid.NewGuid(), TransactionsToCancel = [first.Key, second.Key], NewLines = [],
            InvoiceNumber = "NF-1", LoadCode = "CG-1",
        };

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseDischargeTestServices.Sync(seed.Db).ApplyAsync(plan, "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(second.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, first.Key));
        Assert.Equal(1, await AllocationCountAsync(seed, first.Key));
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, second.Key));
        Assert.Equal(1, await AllocationCountAsync(seed, second.Key));
    }

    [Fact]
    public async Task The_set_guard_names_the_first_link_by_creation_date_among_all_the_transactions()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(quantity: 60_000m);
        var a = await seed.AddTransactionAsync(seed.Contract1);
        var b = await seed.AddTransactionAsync(seed.Contract2);
        var linkA = await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, a);
        var linkB = await seed.AddLinkAsync(line, seed.Contract2, 30_000m, 60_000m, b);
        linkA.CreatedAt = new DateTime(2026, 12, 10);
        linkB.CreatedAt = new DateTime(2026, 12, 2);
        await seed.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, [a.Key, b.Key]));

        Assert.Contains(b.Code!, error.Message);
        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(seed.Db.Context, []);
    }

    // ───────────────────────── firme: a tabela antiga ─────────────────────────

    [Fact]
    public async Task With_the_key_on_deleting_an_allocation_does_not_touch_the_old_reconciliation_table()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        line.PurchaseContractKey = seed.Contract1.Key;
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddReconciliationAsync(line, tx, 30_000m);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract1.Key);

        await AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester");

        await using var check = seed.FreshContext();
        Assert.Single(await check.PurchaseFiscalReconciliations.ToListAsync());
    }

    [Fact]
    public async Task Key_off_deleting_an_allocation_still_removes_the_old_reconciliation_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var settings = await seed.Db.Context.SapIntegrationSettings.SingleAsync();
        settings.PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        line.PurchaseContractKey = seed.Contract1.Key;
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        await seed.AddReconciliationAsync(line, tx, 30_000m);
        var allocationKey = await AllocationKeyAsync(seed, tx.Key, seed.Contract1.Key);

        await AllocationDelete(seed.Db).ExecuteAsync(allocationKey, "tester");

        await using var check = seed.FreshContext();
        Assert.Empty(await check.PurchaseFiscalReconciliations.ToListAsync());
    }

    // ───────────────────────── cancelar e estornar o romaneio ─────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_transaction_with_a_live_link_is_refused_and_the_link_stays_live(bool allocated)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, allocated ? seed.Contract1 : null);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var db = seed.NewDb();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            new StorageTransactionsCancelService(db, new ShipmentReleasesRecalculateShippedService(db.Context))
                .ExecuteAsync(tx.Key, "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, tx.Key));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reversing_a_transaction_with_a_live_link_is_refused_and_the_transaction_stays_confirmed(bool allocated)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, allocated ? seed.Contract1 : null);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var db = seed.NewDb();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            new StorageTransactionsReverseService(db, new StorageAddressesGetBalanceService(null!),
                    new ShipmentReleasesRecalculateShippedService(db.Context), new FakeStringLocalizer<Resource>())
                .ExecuteAsync(tx.Key, "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        Assert.Equal(StorageTransactionsStatus.Confirmed, await StatusAsync(seed, tx.Key));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Fact]
    public async Task Cancelling_a_transaction_with_only_a_reversed_link_works()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx, FiscalCoverageStatus.Reversed);
        var db = seed.NewDb();

        await new StorageTransactionsCancelService(db, new ShipmentReleasesRecalculateShippedService(db.Context))
            .ExecuteAsync(tx.Key, "tester");

        Assert.Equal(StorageTransactionsStatus.Cancelled, await StatusAsync(seed, tx.Key));
    }

    // ───────────────────────── troca de fornecedor/armazém ─────────────────────────

    private static PurchaseTransactionsChangeSupplierService ChangeSupplier(UnitOfWork db, string erp = "SAPB1")
    {
        var numbers = new FakeDocNumberSequenceService();
        var recalc = new ShipmentReleasesRecalculateShippedService(db.Context);
        var getService = new StorageTransactionsGetService(db, NullLogger<StorageTransactionsGetService>.Instance);
        return new PurchaseTransactionsChangeSupplierService(db,
            new StorageTransactionsCreateService(db, numbers,
                new FakeBusinessPartnerService(new() { ["F0001"] = "Produtor Um", ["F0002"] = "Produtor Dois" }),
                new FakeItemService(new() { ["SOJA"] = "SOJA EM GRAOS" }),
                new FakeWarehouseService(new() { ["01"] = "Armazém 01", ["02"] = "Armazém 02", ["PORTO"] = "Porto" }),
                recalc, new ShipmentReleaseMovementGuardService(db.Context), NullLogger<StorageTransactionsCreateService>.Instance),
            new StorageTransactionsConfirmedService(db, new FakeStringLocalizer<Resource>(), recalc,
                new ShipmentReleaseMovementGuardService(db.Context), NullLogger<StorageTransactionsConfirmedService>.Instance),
            new PurchaseContractsAllocationCreateService(db, getService),
            new ShippingReleaseChangeReconciliationGuard(db.Context),
            TestConfiguration.Erp(erp));
    }

    /// <summary>Contrato aprovado de OUTRO fornecedor e armazém: o destino da troca.</summary>
    private static async Task<PurchaseContract> AddOtherSupplierContractAsync(PurchaseCoverageSeed seed)
    {
        var contract = new PurchaseContract
        {
            Key = Guid.NewGuid(), Code = "PC-3", CardCode = "F0002", CardName = "Produtor Dois", ItemCode = PurchaseCoverageSeed.Product,
            UnitOfMeasureCode = "KG", HarvestSeasonCode = "25/26", Status = ContractStatus.Approved, TotalVolume = 1_000_000m,
            DeliveryLocationCode = "02", DeliveryLocationName = "Armazém 02",
        };
        seed.Db.Context.PurchaseContracts.Add(contract);
        await seed.Db.SaveChangesAsync();
        return contract;
    }

    [Fact]
    public async Task A_full_supplier_change_of_a_transaction_with_a_live_link_is_refused_before_anything_is_created()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx);
        var target = await AddOtherSupplierContractAsync(seed);

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            ChangeSupplier(seed.Db).ExecuteAsync(tx.Key, target.Key, 30_000m, "Fornecedor errado", "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        await using var check = seed.FreshContext();
        Assert.Empty(await check.PurchaseTransactionChanges.ToListAsync());
        Assert.Equal(1, await check.StorageTransactions.CountAsync());
    }

    [Fact]
    public async Task A_partial_supplier_change_of_a_transaction_with_a_live_link_is_refused_before_the_split()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = seed.Contract1.Key, StorageTransactionKey = tx.Key, Volume = 10_000m });
        await seed.Db.SaveChangesAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var target = await AddOtherSupplierContractAsync(seed);

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            ChangeSupplier(seed.Db).ExecuteAsync(tx.Key, target.Key, 5_000m, "Fornecedor errado", "tester"));

        Assert.Equal(PurchaseCoverageRules.SwapRefusal(tx.Code!, DocOf(invoice), "PC-1"), error.Message);
        await using var check = seed.FreshContext();
        Assert.Empty(await check.PurchaseTransactionChanges.ToListAsync());
        Assert.Equal(1, await check.StorageTransactions.CountAsync());
    }

    [Fact]
    public async Task A_supplier_change_with_only_a_reversed_link_goes_through()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, tx, FiscalCoverageStatus.Reversed);
        var target = await AddOtherSupplierContractAsync(seed);

        await ChangeSupplier(seed.Db).ExecuteAsync(tx.Key, target.Key, 30_000m, "Fornecedor errado", "tester");

        await using var check = seed.FreshContext();
        Assert.Single(await check.PurchaseTransactionChanges.ToListAsync());
    }

    [Fact]
    public async Task Key_off_full_change_still_moves_old_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        var old = await seed.AddReconciliationAsync(line, tx, 30_000m);
        var target = await AddOtherSupplierContractAsync(seed);

        await ChangeSupplier(seed.Db).ExecuteAsync(tx.Key, target.Key, 30_000m, "Fornecedor errado", "tester");

        await using var check = seed.FreshContext();
        var change = await check.PurchaseTransactionChanges.SingleAsync();
        Assert.Equal(change.NewStorageTransactionKey,
            (await check.PurchaseFiscalReconciliations.SingleAsync(x => x.Key == old.Key)).StorageTransactionKey);
    }

    [Fact]
    public async Task With_the_key_on_a_full_change_does_not_touch_the_old_reconciliation_table()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await ScreenTransactionAsync(seed, null);
        var old = await seed.AddReconciliationAsync(line, tx, 30_000m);
        var target = await AddOtherSupplierContractAsync(seed);

        await ChangeSupplier(seed.Db).ExecuteAsync(tx.Key, target.Key, 30_000m, "Fornecedor errado", "tester");

        await using var check = seed.FreshContext();
        Assert.Single(await check.PurchaseTransactionChanges.ToListAsync());
        Assert.Equal(tx.Key, (await check.PurchaseFiscalReconciliations.SingleAsync(x => x.Key == old.Key)).StorageTransactionKey);
    }
}
