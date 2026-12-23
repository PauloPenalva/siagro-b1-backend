using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 2: o ajuste contábil é um vínculo com <c>SalesInvoiceItemKey = null</c> (sem linha de
/// documento). Toda consulta da cobertura que navega para a linha/documento do vínculo precisa tolerar o nulo e ignorar
/// o ajuste (as tarefas 8 a 10 o incluem onde ele pertence). Cada teste monta o mesmo cenário com e sem o vínculo e
/// compara. ⚠️ O InMemory não reproduz a falha real (projetar chave nula / JOIN interno que derruba linhas só acontece no
/// SQL Server): estes testes fixam o comportamento; a verificação das consultas em SQL Server é da tarefa 15.
/// </summary>
public class AccountingAdjustmentNullItemTests
{
    private const string User = "maria";

    private static IConfiguration Erp() => TestConfiguration.Erp("SAPB1");

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    /// <summary>NF Normal autorizada, entrega Closed; com <paramref name="withAdjustment"/>, o ajuste contábil sobre ela.</summary>
    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice Delivery, Guid? AdjustmentKey)> ScenarioAsync(
        bool withAdjustment, Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Contract45.Complement = "PO-77";
        await seed.Db.SaveChangesAsync();
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized, configure);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = 10_000m;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();

        Guid? key = withAdjustment ? await AddAdjustmentAsync(seed, delivery) : null;
        return (seed, delivery, key);
    }

    private static async Task<Guid> AddAdjustmentAsync(FiscalCoverageSeed seed, SalesInvoice delivery)
    {
        var db = seed.NewDb();
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = null, SalesContractKey = seed.Contract45.Key, DeliveryItemKey = ItemOf(delivery),
            ShipmentLoadKey = seed.Load.Key, Quantity = 500m, Amount = 450m, Kind = FiscalCoverageKind.AccountingAdjustment,
            Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = User,
            AdjustmentReason = "Quebra aceita", AccountingReference = "LC 4512",
        };
        db.Context.FiscalCoverageLinks.Add(link);
        await db.SaveChangesAsync();
        return link.Key;
    }

    private static async Task<FiscalCoverageLink> AdjustmentLinkAsync(FiscalCoverageSeed seed, Guid key) =>
        (await seed.LinksAsync()).Single(l => l.Key == key);

    private static async Task AssertAdjustmentUntouchedAsync(FiscalCoverageSeed seed, Guid key)
    {
        var link = await AdjustmentLinkAsync(seed, key);
        Assert.Equal((FiscalCoverageStatus.Active, null, 500m, 450m, FiscalCoverageKind.AccountingAdjustment),
            (link.Status, link.ReversalReason, link.Quantity, link.Amount, link.Kind));
        Assert.Null(link.ReversedAt);
    }

    // ---------------------------------------------------------------- varredura

    [Fact]
    public async Task Sweep_ignores_accounting_adjustment()
    {
        var results = new List<int>();
        foreach (var withAdjustment in new[] { false, true })
        {
            var (seed, _, adjustment) = await ScenarioAsync(withAdjustment);
            var dead = await seed.InvoiceAsync(5_000m, seed.Contract46, NfeStatus.Authorized);
            {
                // Gravação sem o interceptor: o documento morre e o vínculo fica vigente.
                var behind = TestDb.CreateUnitOfWork(seed.DatabaseName);
                (await behind.Context.SalesInvoices.SingleAsync(i => i.Key == dead.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
                await behind.SaveChangesAsync();
            }

            results.Add(await new FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None));

            if (adjustment is { } key)
                await AssertAdjustmentUntouchedAsync(seed, key);
        }

        Assert.Equal(1, results[0]);
        Assert.Equal(results[0], results[1]);
    }

    // ---------------------------------------------------------------- rodada de chave

    [Fact]
    public async Task Key_verification_round_ignores_accounting_adjustment()
    {
        var queries = new List<int>();
        foreach (var withAdjustment in new[] { false, true })
        {
            var seed = await FiscalCoverageSeed.CreateAsync();
            await FiscalKeyVerificationServiceTests.EnsureBranchAsync(seed);
            var accessKey = FiscalKeyVerificationServiceTests.Key(1);
            var note = await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (invoice, _) =>
            {
                invoice.ChaveNFe = accessKey;
                invoice.TaxDocumentNumber = "123";
                invoice.TaxDocumentSeries = "1";
            });
            var adjustment = withAdjustment ? await AddAdjustmentAsync(seed, note) : (Guid?)null;
            var api = new FakeTaxPlusApiClient("1", "11735975000265", "B1", 1, FiscalKeyVerificationServiceTests.Key(0), "1",
                FiscalCoverageSeed.Customer);
            api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key };
            var service = new FiscalKeyVerificationService(seed.NewDb().Context, Erp(),
                new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero)),
                NullLogger<FiscalKeyVerificationService>.Instance, new FakeNfeNumberReservationService { NonReentrant = true }, api);

            await service.VerifyPendingAsync(CancellationToken.None);

            queries.Add(api.KeyQueries.Count);
            Assert.Equal(FiscalCoverageStatus.Active,
                Assert.Single(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == ItemOf(note)).Status);
            if (adjustment is { } key)
                await AssertAdjustmentUntouchedAsync(seed, key);
        }

        Assert.Equal([1, 1], queries);
    }

    // ---------------------------------------------------------------- lista de ajustes e backfill

    [Fact]
    public async Task Adjustment_list_and_backfill_ignore_accounting_adjustment()
    {
        var lists = new List<string>();
        var candidates = new List<int>();
        var backfills = new List<int>();
        foreach (var withAdjustment in new[] { false, true })
        {
            var (seed, delivery, _) = await ScenarioAsync(withAdjustment);
            // Complemento com rateio vigente na entrega: a lista filtra por contrato e por nº do contrato do cliente.
            var complement = seed.NewInvoice(SalesInvoiceType.Complement, 10_000m, NfeStatus.Authorized);
            complement.SalesInvoiceOriginKey = delivery.Key;
            var line = FiscalCoverageSeed.NewLine(10_000m, 1m, seed.Contract45);
            line.SalesContractKey = null;
            line.SalesInvoiceItemOriginKey = ItemOf(delivery);
            complement.AddItem(line);
            seed.Db.Context.SalesInvoices.Add(complement);
            await seed.Db.SaveChangesAsync();
            await new FiscalAdjustmentLinksService(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true })
                .AddAsync(complement.Key, [new FiscalAdjustmentAllocation(ItemOf(delivery), seed.Contract45.Key, 4_000m, 4_000m)], User);

            var db = seed.NewDb();
            var summary = new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), new FakeUserPermissions());
            var query = new FiscalAdjustmentsQueryService(db.Context, Erp(), summary);
            foreach (var filter in new[]
                     {
                         new FiscalAdjustmentListFilter(null, null, null, null, false, null, null),
                         new FiscalAdjustmentListFilter(null, seed.Contract45.Key, null, null, false, null, null),
                         new FiscalAdjustmentListFilter(null, null, "PO-77", null, false, null, null),
                         new FiscalAdjustmentListFilter(null, null, null, null, true, null, null),
                     })
            {
                var rows = await query.ListAsync(filter);
                lists.Add(string.Join("|", rows.Select(r => $"{r.Quantity}:{r.Amount}:{r.RemainingQuantity}:{r.RemainingAmount}")));
            }

            candidates.Add(await FiscalCoverageBackfillService.Candidates(seed.NewDb().Context, FiscalCoverageSeed.StartDate).CountAsync());
            backfills.Add(await new FiscalCoverageBackfillService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None));
        }

        Assert.Equal(lists[..4], lists[4..]);
        Assert.Equal(candidates[0], candidates[1]);
        Assert.Equal(backfills[0], backfills[1]);
    }

    // ---------------------------------------------------------------- valor do SAP

    [Fact]
    public async Task Sap_amount_candidates_ignore_accounting_adjustment()
    {
        const decimal price = 1.98333333m;
        var aligned = new List<int>();
        foreach (var withAdjustment in new[] { false, true })
        {
            var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);
            var (seed, _, adjustment) = await ScenarioAsync(withAdjustment, (invoice, item) =>
            {
                invoice.SapDocEntry = 310038;
                invoice.SapDraftEntry = 900 + 310038;
                item.UnitPrice = price;
            });
            sap.SapInvoices.Add(new SapInvoice { DocEntry = 310038, DocNum = 310038, Canceled = "N" });
            sap.SapInvoiceLines.Add(new SapInvoiceLine
            {
                DocEntry = 310038, LineNum = 0, ItemCode = FiscalCoverageSeed.Product, Quantity = 10_000m, LineTotal = 19_833.33m,
                Price = Math.Round(price, 6),
            });
            sap.SaveChanges();

            aligned.Add(await new FiscalCoverageSapAmountService(seed.NewDb().Context, sap,
                new FakeNfeNumberReservationService { NonReentrant = true }).ExecuteAsync(CancellationToken.None));

            if (adjustment is { } key)
                await AssertAdjustmentUntouchedAsync(seed, key);
        }

        Assert.Equal(aligned[0], aligned[1]);
    }

    // ---------------------------------------------------------------- estorno

    private sealed class RecordingLock : NfeNumberReservationService
    {
        public RecordingLock() : base(null!, null!) { }

        public List<Guid> Locked { get; } = [];

        public override Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            Locked.Add(invoiceKey);
            return Task.FromResult<IAsyncDisposable>(new Nothing());
        }

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Reverse_accounting_adjustment_locks_only_delivery_document()
    {
        var (seed, delivery, adjustment) = await ScenarioAsync(withAdjustment: true);
        var locks = new RecordingLock();

        await new FiscalCoverageReverseLinkService(seed.NewDb().Context, Erp(), locks).ExecuteAsync(adjustment!.Value, "Lançamento errado", User);

        Assert.Equal([delivery.Key], locks.Locked);
        var link = await AdjustmentLinkAsync(seed, adjustment.Value);
        Assert.Equal((FiscalCoverageStatus.Reversed, "Lançamento errado", true, User),
            (link.Status, link.ReversalReason, link.ReversedManually, link.ReversedBy));
        Assert.NotNull(link.ReversedAt);
    }

    // ---------------------------------------------------------------- "Vincular saldo"

    [Fact]
    public async Task Manual_link_ceiling_ignores_accounting_adjustment()
    {
        var messages = new List<string>();
        foreach (var withAdjustment in new[] { false, true })
        {
            var (seed, delivery, _) = await ScenarioAsync(withAdjustment);
            var note = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
            var system = (await seed.LinksAsync()).Single(l => l.SalesInvoiceItemKey == ItemOf(note));
            await new FiscalCoverageReverseLinkService(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true })
                .ExecuteAsync(system.Key, "Vínculo refeito à mão", User);

            Func<FiscalCoverageCreateLinkService> create = () => new FiscalCoverageCreateLinkService(seed.NewDb().Context, Erp(),
                new FakeNfeNumberReservationService { NonReentrant = true });
            await create().ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 10_000m, 20_000m, User);
            var refused = await Assert.ThrowsAsync<DefaultException>(() =>
                create().ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 30_001m, 1m, User));
            messages.Add(refused.Message);

            var summary = new FiscalCoverageSummaryService(seed.NewDb().Context, new SalesContractsFixedVolumeService(seed.NewDb().Context),
                Erp(), new FakeUserPermissions());
            var balance = Assert.Single((await summary.ForInvoiceAsync(note.Key)).LineBalances);
            Assert.Equal((10_000m, 20_000m), (balance.LinkedQuantity, balance.LinkedAmount));
        }

        Assert.Equal("O vínculo passa do saldo da NF. Disponível: 30.000,000 kg e R$ 60.000,00.", messages[0]);
        Assert.Equal(messages[0], messages[1]);
    }

    // ---------------------------------------------------------------- gravar a NF de novo

    [Fact]
    public async Task Link_sync_on_invoice_save_ignores_accounting_adjustment()
    {
        var (seed, delivery, adjustment) = await ScenarioAsync(withAdjustment: true);
        var before = await seed.LinksAsync();

        // Gravar a NF de novo roda a sincronização dela: nada se estorna nem se move no ajuste.
        var touch = seed.NewDb();
        (await touch.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).FiscalKeyVerifiedAt = DateTime.Now;
        await touch.SaveChangesAsync();

        var after = await seed.LinksAsync();
        Assert.Equal(before.Select(l => (l.Key, l.Status)), after.Select(l => (l.Key, l.Status)));
        await AssertAdjustmentUntouchedAsync(seed, adjustment!.Value);
    }

    /// <summary>
    /// Documento da entrega cancelado: o vínculo da própria NF é estornado e o ajuste segue a entrega (tarefa 10): estornado
    /// pelo sistema com "Entrega cancelada", sem mexer em kg/R$ (mais casos em AccountingAdjustmentLinkSyncTests).
    /// </summary>
    [Fact]
    public async Task Cancelled_delivery_document_reverses_accounting_adjustment()
    {
        var (seed, delivery, adjustment) = await ScenarioAsync(withAdjustment: true);

        var cancel = seed.NewDb();
        (await cancel.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await cancel.SaveChangesAsync();

        var links = await seed.LinksAsync();
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(links, l => l.SalesInvoiceItemKey == ItemOf(delivery)).Status);
        var reversed = await AdjustmentLinkAsync(seed, adjustment!.Value);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason, false, 500m, 450m),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedManually, reversed.Quantity, reversed.Amount));
    }

    // ---------------------------------------------------------------- trava de exclusão

    [Fact]
    public async Task Delete_guard_ignores_accounting_adjustment()
    {
        foreach (var withAdjustment in new[] { false, true })
        {
            var (seed, delivery, _) = await ScenarioAsync(withAdjustment);
            var unrelated = await seed.InvoiceAsync(1_000m, seed.Contract46, configure: (invoice, _) => invoice.WithoutTaxDocument = true);
            Assert.DoesNotContain(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == ItemOf(unrelated));
            var check = seed.NewDb();

            await FiscalCoverageDeleteGuard.EnsureDocumentDeletableAsync(check.Context, unrelated.Key);
            await FiscalCoverageDeleteGuard.EnsureLineDeletableAsync(check.Context, ItemOf(unrelated));
            Assert.Equal(FiscalCoverageDeleteGuard.DocumentMessage, (await Assert.ThrowsAsync<DefaultException>(() =>
                FiscalCoverageDeleteGuard.EnsureDocumentDeletableAsync(check.Context, delivery.Key))).Message);
            Assert.True(await FiscalCoverageDeleteGuard.AnyForLoadAsync(check.Context, seed.Load.Key));
            Assert.True(await FiscalCoverageDeleteGuard.AnyForContractAsync(check.Context, seed.Contract45.Key));
            Assert.False(await FiscalCoverageDeleteGuard.AnyForContractAsync(check.Context, seed.Contract46.Key));
        }
    }
}
