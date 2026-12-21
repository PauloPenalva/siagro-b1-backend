using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 revisão final, B1: o documento que já existia quando a cobertura foi ligada (ou cuja NF foi autorizada com a
/// cobertura desligada) recebe o vínculo que o interceptor teria gravado. Roda ao ligar a cobertura e em toda varredura.
/// </summary>
public class FiscalCoverageBackfillTests
{
    private static SapIntegrationSettingsModel Coverage(bool enabled) => new()
    {
        InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15, FiscalCoverageEnabled = enabled,
        FiscalCoverageStartDate = FiscalCoverageSeed.StartDate,
    };

    private static Task SetCoverageAsync(FiscalCoverageSeed seed, bool enabled, UnitOfWork? db = null) =>
        new SapIntegrationSettingsService(db ?? seed.NewDb()).SaveAsync(Coverage(enabled));

    private static Task<int> BackfillAsync(FiscalCoverageSeed seed) =>
        new FiscalCoverageBackfillService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None);

    private static async Task ChangeInvoiceAsync(FiscalCoverageSeed seed, Guid key, Action<SalesInvoice> change)
    {
        var db = seed.NewDb();
        change(await db.Context.SalesInvoices.SingleAsync(i => i.Key == key));
        await db.SaveChangesAsync();
    }

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    [Fact]
    public async Task Enabling_creates_the_links_of_documents_confirmed_before_the_switch()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var authorized = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var waiting = await seed.InvoiceAsync(10_000m, seed.Contract46);
        var refusal = await seed.ReturnAsync(authorized, 2_000m);
        Assert.Empty(await seed.LinksAsync());

        await SetCoverageAsync(seed, enabled: true);

        var links = await seed.LinksAsync();
        Assert.Equal(3, links.Count);
        var ofAuthorized = Assert.Single(links, l => l.SalesInvoiceItemKey == ItemOf(authorized));
        Assert.Equal((FiscalCoverageStatus.Active, FiscalCoverageKind.Invoice, FiscalCoverageOrigin.System, 40_000m, 80_000m),
            (ofAuthorized.Status, ofAuthorized.Kind, ofAuthorized.Origin, ofAuthorized.Quantity, ofAuthorized.Amount));
        Assert.Equal((seed.Contract45.Key, ItemOf(authorized), seed.Load.Key, "Sistema"),
            (ofAuthorized.SalesContractKey, ofAuthorized.DeliveryItemKey, ofAuthorized.ShipmentLoadKey, ofAuthorized.CreatedBy));
        var ofWaiting = Assert.Single(links, l => l.SalesInvoiceItemKey == ItemOf(waiting));
        Assert.Equal((FiscalCoverageStatus.Pending, 10_000m, 21_000m), (ofWaiting.Status, ofWaiting.Quantity, ofWaiting.Amount));
        var ofRefusal = Assert.Single(links, l => l.SalesInvoiceItemKey == ItemOf(refusal));
        Assert.Equal((FiscalCoverageStatus.Pending, FiscalCoverageKind.Return, -2_000m, -4_000m, ItemOf(authorized)),
            (ofRefusal.Status, ofRefusal.Kind, ofRefusal.Quantity, ofRefusal.Amount, ofRefusal.DeliveryItemKey));
    }

    [Fact]
    public async Task Off_then_on_activates_the_pending_link_of_a_note_authorized_meanwhile()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var pending = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Pending, pending.Status);

        await SetCoverageAsync(seed, enabled: false);
        await ChangeInvoiceAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);

        await SetCoverageAsync(seed, enabled: true);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((pending.Key, FiscalCoverageStatus.Active), (link.Key, link.Status));
    }

    [Fact]
    public async Task Item_reversed_by_hand_stays_reversed()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        {
            var db = seed.NewDb();
            var link = await db.Context.FiscalCoverageLinks.SingleAsync();
            link.Status = FiscalCoverageStatus.Reversed;
            link.ReversedManually = true;
            link.ReversedAt = new DateTime(2026, 12, 11);
            link.ReversedBy = "tester";
            link.ReversalReason = "NF de outro contrato";
            await db.SaveChangesAsync();
        }
        await SetCoverageAsync(seed, enabled: false);
        await ChangeInvoiceAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);

        await SetCoverageAsync(seed, enabled: true);
        Assert.Equal(0, await BackfillAsync(seed));

        var only = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, only.Status);
    }

    [Fact]
    public async Task Document_before_the_start_date_gets_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized,
            (i, _) => i.InvoiceDate = FiscalCoverageSeed.StartDate.AddDays(-1));

        await SetCoverageAsync(seed, enabled: true);

        Assert.Empty(await seed.LinksAsync());
    }

    [Fact]
    public async Task Document_without_kg_factor_is_skipped_and_the_others_get_their_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var bags = await seed.InvoiceAsync(100m, seed.Contract45, NfeStatus.Authorized,
            (_, item) => item.UnitOfMeasureCode = FiscalCoverageSeed.BagUnit);
        var kg = await seed.InvoiceAsync(10_000m, seed.Contract46, NfeStatus.Authorized);

        await SetCoverageAsync(seed, enabled: true);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(ItemOf(kg), link.SalesInvoiceItemKey);
        Assert.True((await new SapIntegrationSettingsService(seed.NewDb()).GetAsync()).FiscalCoverageEnabled);

        // Cadastrado o fator, a próxima varredura cria o que faltava.
        await seed.AddBagFactorAsync();
        Assert.Equal(1, await BackfillAsync(seed));
        var ofBags = Assert.Single(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == ItemOf(bags));
        Assert.Equal(6_000m, ofBags.Quantity);
    }

    [Fact]
    public async Task Second_run_changes_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.InvoiceAsync(10_000m, seed.Contract46);
        await SetCoverageAsync(seed, enabled: true);
        var before = await seed.LinksAsync();

        Assert.Equal(0, await BackfillAsync(seed));
        await SetCoverageAsync(seed, enabled: true);

        var after = await seed.LinksAsync();
        Assert.Equal(before.Select(l => (l.Key, l.Status, l.Quantity)), after.Select(l => (l.Key, l.Status, l.Quantity)));
    }

    [Fact]
    public async Task Backfill_does_nothing_with_the_coverage_off()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);

        Assert.Equal(0, await BackfillAsync(seed));
        await SetCoverageAsync(seed, enabled: false);

        Assert.Empty(await seed.LinksAsync());
    }

    /// <summary>A gravação dos vínculos de um documento falha: a configuração fica gravada e os outros documentos seguem.</summary>
    [Fact]
    public async Task Failure_of_one_document_does_not_fail_the_settings_save()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var failing = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var healthy = await seed.InvoiceAsync(10_000m, seed.Contract46, NfeStatus.Authorized);
        var thrower = new FailLinksOfItem(ItemOf(failing));
        var db = new UnitOfWork(new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(seed.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(thrower, new FiscalCoverageSyncInterceptor(false))
            .Options));

        var saved = await new SapIntegrationSettingsService(db).SaveAsync(Coverage(true));

        Assert.True(saved.FiscalCoverageEnabled);
        Assert.True(thrower.Fired);
        Assert.True((await new SapIntegrationSettingsService(seed.NewDb()).GetAsync()).FiscalCoverageEnabled);
        Assert.Equal(ItemOf(healthy), Assert.Single(await seed.LinksAsync()).SalesInvoiceItemKey);

        // A varredura tenta de novo.
        Assert.Equal(1, await BackfillAsync(seed));
        Assert.Equal(2, (await seed.LinksAsync()).Count);
    }

    [Fact]
    public void Candidates_translate_to_sql_server()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=x;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var ctx = new AppDbContext(options);

        var sql = FiscalCoverageBackfillService.Candidates(ctx, FiscalCoverageSeed.StartDate).ToQueryString();

        Assert.Contains("FISCAL_COVERAGE_LINKS", sql, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Recusa a gravação que acrescenta vínculo da linha indicada (falha de banco simulada).</summary>
    private sealed class FailLinksOfItem(Guid itemKey) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<FiscalCoverageLink>()
                .Any(e => e.State == EntityState.Added && e.Entity.SalesInvoiceItemKey == itemKey))
            {
                Fired = true;
                throw new DbUpdateException("Falha simulada ao gravar o vínculo.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
