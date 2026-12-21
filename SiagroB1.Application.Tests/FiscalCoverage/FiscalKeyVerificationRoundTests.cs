using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.3: o passo "conferir chaves" dentro da rodada de <see cref="SapInvoiceSyncService"/>, com o add-on fiscal
/// de mentira. O escopo de cada passo é de DI próprio e leva o interceptor da cobertura, como no container.
/// </summary>
public class FiscalKeyVerificationRoundTests
{
    private static readonly string AccessKey = FiscalKeyVerificationServiceTests.Key(1);

    private sealed class RoundService(
        AppDbContext context, SapErpDbContext sap, IServiceScopeFactory scopes, TimeProvider clock,
        ITaxPlusApiClient? taxPlus, Exception? sapFailure)
        : SapInvoiceSyncService(context, sap, new FakeSapFiscalDocumentSource(), scopes, clock,
            NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext(), new InMemorySapInvoiceSyncLock(),
            taxPlus: taxPlus)
    {
        protected override Task<List<SapInvoiceStatus>> ReadSapChunkAsync(int[] docEntries, CancellationToken ct) =>
            sapFailure is not null ? throw sapFailure : base.ReadSapChunkAsync(docEntries, ct);
    }

    private sealed class FakeDbException() : DbException("SAP fora do ar");

    private sealed class Scenario
    {
        public required FiscalCoverageSeed Seed { get; init; }
        public required FakeTaxPlusApiClient Api { get; init; }
        public required Guid NoteKey { get; init; }
        public required ServiceProvider Provider { get; init; }
        public required ManualTimeProvider Clock { get; init; }

        public RoundService Service(bool withAddon = true, Exception? sapFailure = null) =>
            new(new AppDbContext(TestDb.Options(Seed.DatabaseName)),
                new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options),
                Provider.GetRequiredService<IServiceScopeFactory>(), Clock, withAddon ? Api : null, sapFailure);
    }

    private static async Task<Scenario> ScenarioAsync(bool coverageEnabled = true, bool authorized = true)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        await FiscalKeyVerificationServiceTests.EnsureBranchAsync(seed);
        var note = await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (invoice, _) =>
        {
            invoice.ChaveNFe = AccessKey;
            invoice.TaxDocumentNumber = "123";
            invoice.TaxDocumentSeries = "1";
        });
        var api = new FakeTaxPlusApiClient("1", "11735975000265", "B1", 1, AccessKey, "1", FiscalCoverageSeed.Customer);
        if (authorized) api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging();
        services.AddScoped(_ => seed.NewDb().Context);
        services.AddSingleton<IConfiguration>(TestConfiguration.Erp("SAPB1"));
        services.AddSingleton<NfeNumberReservationService>(new FakeNfeNumberReservationService { NonReentrant = true });
        services.AddSingleton<ITaxPlusApiClient>(api);
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        return new Scenario { Seed = seed, Api = api, NoteKey = note.Key, Provider = services.BuildServiceProvider(), Clock = clock };
    }

    private static async Task<SalesInvoice> NoteAsync(Scenario s) =>
        await s.Seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.NoteKey);

    private static async Task<DateTime?> LastRunAsync(Scenario s) =>
        (await s.Seed.NewDb().Context.SapIntegrationSettings.AsNoTracking().SingleAsync()).InvoiceSyncLastRunAt;

    [Fact]
    public async Task Round_asks_the_api_for_the_key_and_activates_the_link()
    {
        var s = await ScenarioAsync();
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await s.Seed.LinksAsync()).Status);

        await s.Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(AccessKey, Assert.Single(s.Api.KeyQueries));
        Assert.NotNull((await NoteAsync(s)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await s.Seed.LinksAsync()).Status);
        Assert.NotNull(await LastRunAsync(s));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Api_failure_does_not_break_the_round(bool transient)
    {
        var s = await ScenarioAsync();
        s.Api.FailKeyQueryWith = new TaxPlusApiException("fora", transient);

        await s.Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Single(s.Api.KeyQueries);
        Assert.Null((await NoteAsync(s)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await s.Seed.LinksAsync()).Status);
        Assert.NotNull(await LastRunAsync(s));
    }

    [Fact]
    public async Task Unexpected_failure_in_the_step_does_not_break_the_round()
    {
        var s = await ScenarioAsync();
        s.Api.FailKeyQueryWith = new InvalidOperationException("inesperada");

        await s.Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Null((await NoteAsync(s)).FiscalKeyVerifiedAt);
        Assert.NotNull(await LastRunAsync(s));
    }

    [Fact]
    public async Task Round_with_the_coverage_off_does_not_call_the_api()
    {
        var s = await ScenarioAsync(coverageEnabled: false);

        await s.Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(s.Api.KeyQueries);
        Assert.Null((await NoteAsync(s)).FiscalKeyVerifiedAt);
        Assert.NotNull(await LastRunAsync(s));
    }

    [Fact]
    public async Task Round_without_the_taxplus_addon_does_not_call_the_api()
    {
        var s = await ScenarioAsync();

        await s.Service(withAddon: false).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(s.Api.KeyQueries);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await s.Seed.LinksAsync()).Status);
        Assert.NotNull(await LastRunAsync(s));
    }

    /// <summary>A leitura do SAP fora do ar encerra a rodada cedo (sem carimbo), mas a conferência das chaves ainda roda.</summary>
    [Fact]
    public async Task Early_exit_when_the_sap_read_fails_still_verifies_the_keys()
    {
        var s = await ScenarioAsync();
        {
            var db = s.Seed.NewDb();
            db.Context.SalesInvoices.Add(new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "01", InvoiceNumber = "DS000999",
                InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = 999, SapDocNum = 1999,
                InvoiceDate = FiscalCoverageSeed.InvoiceDate, TaxDocumentKind = TaxDocumentKind.Nfe,
            });
            await db.SaveChangesAsync();
        }

        await s.Service(sapFailure: new FakeDbException()).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(AccessKey, Assert.Single(s.Api.KeyQueries));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await s.Seed.LinksAsync()).Status);
        Assert.Null(await LastRunAsync(s));
    }
}
