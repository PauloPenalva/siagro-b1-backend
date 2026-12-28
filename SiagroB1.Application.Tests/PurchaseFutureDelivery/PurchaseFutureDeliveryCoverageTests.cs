using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFiscalReconciliations;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>
/// Cobertura da entrega futura na compra (GAC-1226 parte B, spec §7.1, §7.2 e §10.2), por cada serviço que cria ou estorna
/// vínculo de compra: a NF mãe cobre só o contrato, a remessa cobre as entregas dos contratos que a mãe dela cobre.
/// </summary>
public class PurchaseFutureDeliveryCoverageTests
{
    private const int UsageCode = 1;
    private const string MotherMessage = "NF mãe de entrega futura cobre o contrato; as entregas são cobertas pelas remessas.";

    // ---------- montagem ----------

    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> InvoiceAsync(PurchaseCoverageSeed seed,
        PurchaseFutureDeliveryRole role, Guid? mother = null, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: status);
        invoice.FutureDeliveryRole = role;
        invoice.PurchaseInvoiceOriginKey = mother;
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    private static async Task<Guid> CreateAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line, PurchaseContract contract,
        StorageTransaction? tx = null, decimal kg = 10_000m, NfeNumberReservationService? locks = null) =>
        await new PurchaseCoverageCreateLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"), locks ?? new FakeNfeNumberReservationService(),
                new PurchaseCoverageCarrierResolver(seed.Db), FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"))
            .ExecuteAsync(new PurchaseCoverageLinkRequest(line.Key!.Value, contract.Key, tx?.Key, kg, kg * 2m), "ana");

    private static Task<List<Guid>> DistributeAsync(PurchaseCoverageSeed seed, Guid linkKey, StorageTransaction tx, decimal kg,
        NfeNumberReservationService? locks = null) =>
        new PurchaseCoverageDistributeService(seed.Db.Context, TestConfiguration.Erp("SAPB1"), locks ?? new FakeNfeNumberReservationService(),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"))
            .ExecuteAsync(linkKey, [new PurchaseCoverageDistribution(tx.Key, kg)], "ana");

    private static Task ReconcileAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line, StorageTransaction tx, decimal kg,
        NfeNumberReservationService? locks = null) =>
        new PurchaseFiscalReconciliationService(seed.Db, FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"),
                TestConfiguration.Erp("SAPB1"), locks ?? new FakeNfeNumberReservationService(), new PurchaseCoverageCarrierResolver(seed.Db))
            .SaveAsync([new FiscalReconciliationPairDto
            {
                PurchaseInvoiceItemKey = line.Key!.Value, StorageTransactionKey = tx.Key, Quantity = kg,
            }], "ana");

    private static async Task<int> ConvertAsync(PurchaseCoverageSeed seed, TestLogger<PurchaseCoverageConversionService>? logger = null,
        NfeNumberReservationService? locks = null)
    {
        seed.Db.Context.ChangeTracker.Clear();
        return await new PurchaseCoverageConversionService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
                locks ?? new FakeNfeNumberReservationService { NonReentrant = true }, new PurchaseCoverageCarrierResolver(seed.Db),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"), logger)
            .ExecuteAsync();
    }

    private static async Task<string> RefusalAsync(Task action) => (await Assert.ThrowsAsync<DefaultException>(() => action)).Message;

    private static async Task<List<FiscalCoverageLink>> LinksOfAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line) =>
        (await seed.ReadLinksAsync()).Where(l => l.PurchaseInvoiceItemKey == line.Key).ToList();

    // ---------- documento comum: nada muda ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_document_link_stays_an_invoice_link(bool withDelivery)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, None);
        var tx = withDelivery ? await seed.AddTransactionAsync(seed.Contract1, 10_000m) : null;

        await CreateAsync(seed, line, seed.Contract1, tx);

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageKind.Invoice, FiscalCoverageStatus.Active, tx?.Key), (link.Kind, link.Status, link.StorageTransactionKey));
    }

    [Fact]
    public async Task Ordinary_document_distributes_into_invoice_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, None);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var key = await CreateAsync(seed, line, seed.Contract1);

        await DistributeAsync(seed, key, tx, 6_000m);

        var live = (await seed.ReadLinksAsync()).Where(l => l.Status == FiscalCoverageStatus.Active).ToList();
        Assert.Equal(2, live.Count);
        Assert.All(live, l => Assert.Equal(FiscalCoverageKind.Invoice, l.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_document_is_reconciled_and_converted_into_an_invoice_link(bool conversion)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, None);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        if (conversion)
        {
            await seed.AddReconciliationAsync(line, tx, 10_000m);
            Assert.Equal(1, await ConvertAsync(seed));
        }
        else
            await ReconcileAsync(seed, line, tx, 10_000m);

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageKind.Invoice, (Guid?)tx.Key), (link.Kind, link.StorageTransactionKey));
    }

    // ---------- NF mãe ----------

    [Theory]
    [InlineData(InvoiceStatus.Confirmed, FiscalCoverageStatus.Active)]
    [InlineData(InvoiceStatus.Pending, FiscalCoverageStatus.Pending)]
    public async Task Mother_link_is_born_as_a_future_delivery_invoice(InvoiceStatus status, FiscalCoverageStatus expected)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Mother, status: status);

        await CreateAsync(seed, line, seed.Contract1);

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageKind.FutureDeliveryInvoice, expected, (Guid?)null), (link.Kind, link.Status, link.StorageTransactionKey));
    }

    [Fact]
    public async Task Mother_refuses_a_link_with_a_delivery()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Mother);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        Assert.Equal(MotherMessage, await RefusalAsync(CreateAsync(seed, line, seed.Contract1, tx)));
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Mother_link_is_not_distributed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Mother);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var key = await CreateAsync(seed, line, seed.Contract1);

        Assert.Equal(MotherMessage, await RefusalAsync(DistributeAsync(seed, key, tx, 6_000m)));
        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((key, FiscalCoverageStatus.Active), (link.Key, link.Status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mother_is_refused_by_the_reconciliation_whatever_the_allocation(bool allocated)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Mother);
        var tx = await seed.AddTransactionAsync(allocated ? seed.Contract1 : null, 10_000m);

        Assert.Equal(MotherMessage, await RefusalAsync(ReconcileAsync(seed, line, tx, 10_000m)));
        Assert.Empty(await seed.ReadLinksAsync());
    }

    // ---------- remessa ----------

    [Theory]
    [InlineData("contrato")]
    [InlineData("romaneio")]
    [InlineData("conciliação")]
    public async Task Remittance_without_a_mother_receives_no_link(string path)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Remittance);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var message = await RefusalAsync(path switch
        {
            "contrato" => CreateAsync(seed, line, seed.Contract1),
            "romaneio" => CreateAsync(seed, line, seed.Contract1, tx),
            _ => ReconcileAsync(seed, line, tx, 10_000m),
        });

        Assert.Equal("Informe a NF mãe desta remessa antes de vincular.", message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    private static async Task<FiscalCoverageLink> MotherLinkAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem motherLine,
        PurchaseContract contract, FiscalCoverageStatus status = FiscalCoverageStatus.Active, decimal kg = 10_000m,
        FiscalCoverageKind kind = FiscalCoverageKind.FutureDeliveryInvoice)
    {
        var link = await seed.AddLinkAsync(motherLine, contract, kg, kg * 2m, status: status);
        link.Kind = kind;
        await seed.Db.SaveChangesAsync();
        return link;
    }

    [Theory]
    [InlineData("sem vínculo")]
    [InlineData("vínculo estornado")]
    [InlineData("outro contrato")]
    [InlineData("vínculo de outra natureza")]
    [InlineData("outra NF mãe")]
    public async Task Remittance_contract_must_be_covered_by_its_own_mother(string situation)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        switch (situation)
        {
            case "vínculo estornado": await MotherLinkAsync(seed, motherLine, seed.Contract1, FiscalCoverageStatus.Reversed); break;
            case "outro contrato": await MotherLinkAsync(seed, motherLine, seed.Contract2); break;
            case "vínculo de outra natureza": await MotherLinkAsync(seed, motherLine, seed.Contract1, kind: FiscalCoverageKind.Invoice); break;
            case "outra NF mãe": await MotherLinkAsync(seed, (await InvoiceAsync(seed, Mother)).Line, seed.Contract1); break;
        }

        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var expected = $"A NF mãe nº {mother.TaxDocumentNumber} não cobre o contrato PC-1.";

        Assert.Equal(expected, await RefusalAsync(CreateAsync(seed, line, seed.Contract1)));
        Assert.Equal(expected, await RefusalAsync(CreateAsync(seed, line, seed.Contract1, tx)));
        Assert.Equal(expected, await RefusalAsync(ReconcileAsync(seed, line, tx, 10_000m)));
        Assert.Empty(await LinksOfAsync(seed, line));
    }

    [Fact]
    public async Task Remittance_link_is_not_distributed_after_the_mother_stopped_covering_the_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _) = await InvoiceAsync(seed, Mother);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m);

        Assert.Equal($"A NF mãe nº {mother.TaxDocumentNumber} não cobre o contrato PC-1.",
            await RefusalAsync(DistributeAsync(seed, link.Key, tx, 6_000m)));
    }

    /// <summary>Vínculo da mãe Pending também vale, e o kg dela não é teto da remessa (a mãe cobre 1.000 kg).</summary>
    [Theory]
    [InlineData(FiscalCoverageStatus.Pending)]
    [InlineData(FiscalCoverageStatus.Active)]
    public async Task Remittance_covers_the_deliveries_as_an_ordinary_document(FiscalCoverageStatus motherStatus)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        await MotherLinkAsync(seed, motherLine, seed.Contract1, motherStatus, kg: 1_000m);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var first = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var second = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var third = await seed.AddTransactionAsync(seed.Contract1, 5_000m);

        await CreateAsync(seed, line, seed.Contract1, first);
        var contractOnly = await CreateAsync(seed, line, seed.Contract1);
        await DistributeAsync(seed, contractOnly, second, 6_000m);
        await ReconcileAsync(seed, line, third, 5_000m);

        var live = (await LinksOfAsync(seed, line)).Where(l => l.Status == FiscalCoverageStatus.Active).ToList();
        Assert.Equal(4, live.Count);
        Assert.Equal(25_000m, live.Sum(l => l.Quantity));
        Assert.All(live, l => Assert.Equal(FiscalCoverageKind.Invoice, l.Kind));
    }

    [Fact]
    public void Mother_links_query_translates_to_sql()
    {
        using var context = SqlServer();

        var sql = PurchaseCoverageLinkRules.LiveMotherLinks(context, Guid.NewGuid(), Guid.NewGuid()).ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

        Assert.Contains("PURCHASE_INVOICES_ITEMS", sql, StringComparison.OrdinalIgnoreCase);
        foreach (var column in new[] { "[Side] = 1", "[Status] <> 2", "[Kind] = 5", "[PurchaseContractKey] = ", "[PurchaseInvoiceKey] = " })
            Assert.Contains(column, where);
    }

    private static AppDbContext SqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    // ---------- conversão da conciliação antiga ----------

    [Theory]
    [InlineData("mãe")]
    [InlineData("remessa sem mãe")]
    [InlineData("contrato fora da mãe")]
    public async Task Conversion_leaves_the_old_row_that_breaks_a_future_delivery_rule(string situation)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _) = await InvoiceAsync(seed, Mother);
        var (role, motherKey, message) = situation switch
        {
            "mãe" => (Mother, (Guid?)null, MotherMessage),
            "remessa sem mãe" => (Remittance, null, "Informe a NF mãe desta remessa antes de vincular."),
            _ => (Remittance, mother.Key, $"A NF mãe nº {mother.TaxDocumentNumber} não cobre o contrato PC-1."),
        };
        var (_, line) = await InvoiceAsync(seed, role, motherKey);
        await seed.AddReconciliationAsync(line, await seed.AddTransactionAsync(seed.Contract1, 10_000m), 10_000m);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(0, await ConvertAsync(seed, logger));

        Assert.Empty(await seed.ReadLinksAsync());
        Assert.Contains(logger.Entries, e => e.Message.Contains(message));
        await using var fresh = seed.FreshContext();
        Assert.Null((await fresh.PurchaseFiscalReconciliations.AsNoTracking().SingleAsync()).ConvertedAt);
    }

    [Fact]
    public async Task Conversion_of_a_covered_remittance_creates_an_invoice_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        await MotherLinkAsync(seed, motherLine, seed.Contract1);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        await seed.AddReconciliationAsync(line, await seed.AddTransactionAsync(seed.Contract1, 10_000m), 10_000m);

        Assert.Equal(1, await ConvertAsync(seed));

        Assert.Equal(FiscalCoverageKind.Invoice, Assert.Single(await LinksOfAsync(seed, line)).Kind);
    }

    /// <summary>Documento cancelado: a linha antiga vira histórico já estornado, sem as regras, mas com o Kind do documento.</summary>
    [Fact]
    public async Task Conversion_of_a_cancelled_mother_is_born_reversed_with_the_mother_kind()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, Mother, status: InvoiceStatus.Cancelled);
        await seed.AddReconciliationAsync(line, await seed.AddTransactionAsync(seed.Contract1, 10_000m), 10_000m);

        Assert.Equal(1, await ConvertAsync(seed));

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageKind.FutureDeliveryInvoice, FiscalCoverageStatus.Reversed), (link.Kind, link.Status));
    }

    // ---------- estorno do vínculo da NF mãe ----------

    private static Task ReverseAsync(PurchaseCoverageSeed seed, Guid linkKey) =>
        new FiscalCoverageReverseLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService())
            .ExecuteAsync(linkKey, "engano", "ana");

    private static async Task<FiscalCoverageLink> ReadAsync(PurchaseCoverageSeed seed, Guid key) =>
        (await seed.ReadLinksAsync()).Single(l => l.Key == key);

    [Theory]
    [InlineData(FiscalCoverageStatus.Pending)]
    [InlineData(FiscalCoverageStatus.Active)]
    public async Task Mother_link_is_reversed_by_hand_only_after_the_remittance_links_of_the_contract(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        var motherLink = await MotherLinkAsync(seed, motherLine, seed.Contract1);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var remittanceLink = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m, status: status);

        Assert.Equal("Estorne antes os vínculos das remessas desta NF mãe no contrato PC-1.",
            await RefusalAsync(ReverseAsync(seed, motherLink.Key)));
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadAsync(seed, motherLink.Key)).Status);

        await ReverseAsync(seed, remittanceLink.Key);
        await ReverseAsync(seed, motherLink.Key);

        var reversed = await ReadAsync(seed, motherLink.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, true), (reversed.Status, reversed.ReversedManually));
    }

    /// <summary>Vínculo de remessa da mesma mãe em outro contrato, ou de remessa de outra mãe no mesmo, não prende.</summary>
    [Fact]
    public async Task Links_of_another_contract_or_of_another_mother_do_not_hold_the_mother_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        var motherLink = await MotherLinkAsync(seed, motherLine, seed.Contract1);
        await seed.AddLinkAsync((await InvoiceAsync(seed, Remittance, mother.Key)).Line, seed.Contract2, 1_000m, 2_000m);
        var (otherMother, _) = await InvoiceAsync(seed, Mother);
        await seed.AddLinkAsync((await InvoiceAsync(seed, Remittance, otherMother.Key)).Line, seed.Contract1, 1_000m, 2_000m);

        await ReverseAsync(seed, motherLink.Key);

        Assert.Equal(FiscalCoverageStatus.Reversed, (await ReadAsync(seed, motherLink.Key)).Status);
    }

    /// <summary>O automático (cancelamento ou estorno da confirmação, pelo interceptor) não passa pela trava do manual.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Automatic_reversal_of_the_mother_link_ignores_the_remittance_links(bool cancel)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        var motherLink = await MotherLinkAsync(seed, motherLine, seed.Contract1);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var remittanceLink = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m);

        var db = seed.NewDb();
        if (cancel)
            await FinancialDocumentTestServices.PurchaseCancel(db).ExecuteAsync(mother.Key, "bia");
        else
            await FinancialDocumentTestServices.PurchaseReverse(db).ExecuteAsync(mother.Key, "bia");

        var reversed = await ReadAsync(seed, motherLink.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, false), (reversed.Status, reversed.ReversedManually));
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadAsync(seed, remittanceLink.Key)).Status);
    }

    [Fact]
    public void Remittance_links_query_translates_to_sql()
    {
        using var context = SqlServer();

        var sql = PurchaseCoverageLinkRules.LiveRemittanceLinks(context, Guid.NewGuid(), Guid.NewGuid()).ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

        foreach (var column in new[]
                 {
                     "[Side] = 1", "[Status] <> 2", "[PurchaseContractKey] = ", "[PurchaseInvoiceOriginKey] = ", "[FutureDeliveryRole] = 2",
                 })
            Assert.Contains(column, where);
    }

    // ---------- trava da NF mãe: o vínculo da remessa contra o estorno do vínculo da mãe ----------

    /// <summary>Outra requisição grava no instante em que a primeira trava é tomada: o que foi lido antes dela já não vale.</summary>
    private sealed class ChangeOnLock(Func<Task> change) : NfeNumberReservationService(null!, null!)
    {
        private bool _done;

        public override async Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            if (!_done)
            {
                _done = true;
                await change();
            }
            return new Nothing();
        }

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async Task<(PurchaseInvoice Mother, PurchaseInvoiceItem MotherLine, PurchaseInvoice Remittance, PurchaseInvoiceItem Line, StorageTransaction Tx)>
        CoveredMotherAsync(PurchaseCoverageSeed seed)
    {
        var (mother, motherLine) = await InvoiceAsync(seed, Mother);
        await CreateAsync(seed, motherLine, seed.Contract1);
        var (remittance, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        return (mother, motherLine, remittance, line, await seed.AddTransactionAsync(seed.Contract1, 6_000m));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("distribute")]
    [InlineData("reconcile")]
    public async Task Remittance_link_takes_the_lock_of_the_mother_too(string path)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, remittance, line, tx) = await CoveredMotherAsync(seed);
        var contractOnly = path == "distribute" ? await CreateAsync(seed, line, seed.Contract1, kg: 6_000m) : Guid.Empty;
        var before = (await LinksOfAsync(seed, line)).Count;

        Task Act(NfeNumberReservationService locks) => path switch
        {
            "create" => CreateAsync(seed, line, seed.Contract1, tx, 6_000m, locks),
            "distribute" => DistributeAsync(seed, contractOnly, tx, 6_000m, locks),
            _ => ReconcileAsync(seed, line, tx, 6_000m, locks),
        };

        var busy = new FakeNfeNumberReservationService { NonReentrant = true };
        busy.BusyKeys.Add(mother.Key);
        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, await RefusalAsync(Act(busy)));
        Assert.Equal(0, busy.LocksHeld);
        Assert.Equal(before, (await LinksOfAsync(seed, line)).Count);

        var free = new FakeNfeNumberReservationService { NonReentrant = true };
        await Act(free);
        Assert.Equal(new[] { mother.Key, remittance.Key }.Order(), free.LockedKeys);
        Assert.Equal(0, free.LocksHeld);
        Assert.Contains(await LinksOfAsync(seed, line), l => l.StorageTransactionKey == tx.Key && l.Status == FiscalCoverageStatus.Active);
    }

    [Fact]
    public async Task Conversion_of_a_remittance_takes_the_lock_of_the_mother_too()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, remittance, line, tx) = await CoveredMotherAsync(seed);
        await seed.AddReconciliationAsync(line, tx, 6_000m);

        var busy = new FakeNfeNumberReservationService { NonReentrant = true };
        busy.BusyKeys.Add(mother.Key);
        Assert.Equal(0, await ConvertAsync(seed, locks: busy));

        var free = new FakeNfeNumberReservationService { NonReentrant = true };
        Assert.Equal(1, await ConvertAsync(seed, locks: free));
        Assert.Equal(new[] { mother.Key, remittance.Key }.Order(), free.LockedKeys);
    }

    [Fact]
    public async Task Ordinary_document_link_locks_only_the_document()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await InvoiceAsync(seed, None);
        var locks = new FakeNfeNumberReservationService();

        await CreateAsync(seed, line, seed.Contract1, locks: locks);

        Assert.Equal([invoice.Key], locks.LockedKeys);
    }

    [Fact]
    public async Task Remittance_link_reads_the_links_of_the_mother_after_the_lock()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, motherLine, _, line, tx) = await CoveredMotherAsync(seed);
        var locks = new ChangeOnLock(async () =>
        {
            await using var other = seed.FreshContext();
            (await other.FiscalCoverageLinks.SingleAsync(l => l.PurchaseInvoiceItemKey == motherLine.Key)).Status = FiscalCoverageStatus.Reversed;
            await other.SaveChangesAsync();
        });

        Assert.Contains("não cobre o contrato", await RefusalAsync(CreateAsync(seed, line, seed.Contract1, tx, 6_000m, locks)));
        Assert.Empty(await LinksOfAsync(seed, line));
    }

    [Fact]
    public async Task Remittance_that_changed_mother_before_the_lock_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, remittance, line, tx) = await CoveredMotherAsync(seed);
        var (other, otherLine) = await InvoiceAsync(seed, Mother);
        await CreateAsync(seed, otherLine, seed.Contract1);
        var locks = new ChangeOnLock(async () =>
        {
            await using var db = seed.FreshContext();
            (await db.PurchaseInvoices.SingleAsync(i => i.Key == remittance.Key)).PurchaseInvoiceOriginKey = other.Key;
            await db.SaveChangesAsync();
        });

        // A trava tomada foi a da mãe antiga: a da nova ficaria sem trava.
        Assert.Equal(FiscalCoverageManualGuard.ConcurrencyConflictMessage,
            await RefusalAsync(CreateAsync(seed, line, seed.Contract1, tx, 6_000m, locks)));
        Assert.Empty(await LinksOfAsync(seed, line));
    }
}
