using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Web.Functions.PurchaseCoverage;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>
/// Saldo da NF mãe (GAC-1226 parte B, Tarefa 6): as consultas traduzem para SQL Server, a leitura é em lote e a resposta
/// OData sai no formato do EDM.
/// </summary>
public class PurchaseFutureDeliveryBalanceQueriesTests
{
    // ---------- tradução ----------

    private static readonly List<Guid> Keys = [Guid.NewGuid(), Guid.NewGuid()];

    private static AppDbContext SqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    private static string Where(string sql) => sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

    [Fact]
    public void Mother_queries_translate_and_read_only_the_columns_of_the_calculation()
    {
        using var ctx = SqlServer();

        var mothers = PurchaseFutureDeliveryBalanceService.Mothers(ctx, Keys).ToQueryString();
        Assert.Contains($"[FutureDeliveryRole] = {(int)PurchaseFutureDeliveryRole.Mother}", Where(mothers));
        Assert.Contains("[FutureDeliveryClosedAt]", mothers);
        Assert.DoesNotContain("[CardCode]", mothers);

        var lines = PurchaseFutureDeliveryBalanceService.MotherLines(ctx, Keys).ToQueryString();
        Assert.Contains("[PurchaseInvoiceKey]", Where(lines));
        Assert.Contains("[ComplementAmount]", lines);
        Assert.DoesNotContain("[IcmsBase]", lines);
    }

    [Fact]
    public void Remittance_queries_translate_with_the_role_and_the_mothers_in_the_database()
    {
        using var ctx = SqlServer();
        var role = $"[FutureDeliveryRole] = {(int)PurchaseFutureDeliveryRole.Remittance}";

        var lines = PurchaseFutureDeliveryBalanceService.RemittanceLines(ctx, Keys).ToQueryString();
        Assert.Contains("[PurchaseInvoiceItemOriginKey] = ", lines);
        Assert.Contains(role, Where(lines));
        Assert.Contains("[PurchaseInvoiceKey]", Where(lines));
        Assert.Contains("[InvoiceStatus]", lines);
        Assert.Contains("[NfeStatus]", lines);
        Assert.DoesNotContain("[IcmsBase]", lines);

        var headers = PurchaseFutureDeliveryBalanceService.Remittances(ctx, Keys).ToQueryString();
        Assert.Contains(role, Where(headers));
        Assert.Contains("[PurchaseInvoiceOriginKey]", Where(headers));
    }

    [Fact]
    public void Contract_queries_translate_with_the_live_links_of_the_mother()
    {
        using var ctx = SqlServer();

        var statuses = PurchaseFutureDeliveryBalanceService.CoveredContractStatuses(ctx, Keys).ToQueryString();
        var ofContract = PurchaseFutureDeliveryBalanceService.MotherKeysOfContract(ctx, Guid.NewGuid()).ToQueryString();

        foreach (var sql in new[] { statuses, ofContract })
        {
            Assert.Contains("SELECT DISTINCT", sql);
            Assert.Contains("[Side] = 1", sql);
            Assert.Contains("[Status] <> 2", sql);
            Assert.Contains($"[Kind] = {(int)FiscalCoverageKind.FutureDeliveryInvoice}", sql);
        }

        Assert.Contains("PURCHASE_CONTRACTS", statuses);
        Assert.Contains("[PurchaseContractKey] = @", Where(ofContract));
    }

    // ---------- lote ----------

#pragma warning disable EF1001 // único ponto por onde passa toda execução de consulta, também no InMemory (que não tem comandos)
    private sealed class CountingQueryCache : Microsoft.EntityFrameworkCore.Query.Internal.ICompiledQueryCache
    {
        public static readonly AsyncLocal<StrongBox?> Counter = new();

        public Func<QueryContext, TResult> GetOrAddQuery<TResult>(object cacheKey, Func<Func<QueryContext, TResult>> compiler)
        {
            if (Counter.Value is { } counter)
                counter.Value++;
            return compiler();
        }
    }
#pragma warning restore EF1001

    private sealed class StrongBox
    {
        public int Value;
    }

    /// <summary>Copia o cenário para um contexto que conta as consultas e devolve quantas a leitura fez.</summary>
    private static async Task<int> CountQueriesAsync(int mothers, Func<PurchaseFutureDeliveryBalanceService, Guid, List<Guid>, Task> read)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var keys = new List<Guid>();
        for (var m = 0; m < mothers; m++)
        {
            var (mother, line, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
            keys.Add(mother.Key);
            for (var r = 0; r <= m; r++)
                (await seed.AddRemittanceAsync(mother, 1_000m)).Line.PurchaseInvoiceItemOriginKey = line.Key;
        }
        await seed.Db.SaveChangesAsync();

#pragma warning disable EF1001
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ReplaceService<Microsoft.EntityFrameworkCore.Query.Internal.ICompiledQueryCache, CountingQueryCache>().Options;
#pragma warning restore EF1001
        await using var source = seed.FreshContext();
        await using (var target = new AppDbContext(options))
        {
            target.AddRange(await source.SapIntegrationSettings.AsNoTracking().ToListAsync());
            target.AddRange(await source.PurchaseContracts.AsNoTracking().ToListAsync());
            target.AddRange(await source.PurchaseInvoices.AsNoTracking().ToListAsync());
            target.AddRange(await source.PurchaseInvoicesItems.AsNoTracking().ToListAsync());
            target.AddRange(await source.FiscalCoverageLinks.AsNoTracking().ToListAsync());
            await target.SaveChangesAsync();
        }

        await using var context = new AppDbContext(options);
        var counter = new StrongBox();
        CountingQueryCache.Counter.Value = counter;
        try
        {
            await read(new PurchaseFutureDeliveryBalanceService(context, TestConfiguration.Erp("SAPB1")), seed.Contract1.Key, keys);
        }
        finally
        {
            CountingQueryCache.Counter.Value = null;
        }

        return counter.Value;
    }

    [Fact]
    public async Task Reading_many_mothers_costs_the_same_queries_as_one()
    {
        static async Task Contract(PurchaseFutureDeliveryBalanceService service, Guid contract, List<Guid> keys)
        {
            var balances = await service.ForContractAsync(contract);
            Assert.Equal(keys.Count, balances.Count);
            Assert.Equal(Enumerable.Range(1, keys.Count).Select(n => n * 1_000m), balances.Select(b => b.Lines.Single().RemittedKg));
        }

        static async Task Lines(PurchaseFutureDeliveryBalanceService service, Guid _, List<Guid> keys) =>
            Assert.Equal(keys.Count, (await service.LinesAsync(keys)).Count);

        // Contrato: chave da cobertura, mães do contrato, cabeçalhos, linhas, linhas de remessa, contratos cobertos, remessas.
        Assert.Equal((7, 7), (await CountQueriesAsync(1, Contract), await CountQueriesAsync(4, Contract)));
        Assert.Equal((2, 2), (await CountQueriesAsync(1, Lines), await CountQueriesAsync(4, Lines)));
    }

    // ---------- resposta OData ----------

    [Fact]
    public async Task Function_answers_the_balance_and_no_content_with_the_switch_off()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        var (remittance, remittedLine) = await seed.AddRemittanceAsync(mother, 60_000m);
        remittedLine.PurchaseInvoiceItemOriginKey = line.Key;
        await seed.Db.SaveChangesAsync();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Development",
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IConfiguration>(TestConfiguration.Erp("SAPB1"));
        builder.Services.AddScoped(_ => seed.FreshContext());
        builder.Services.AddScoped(sp => new PurchaseCoverageSummaryService(sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IConfiguration>(), new PurchaseCoverageCarrierResolver(seed.Db)));
        builder.Services.AddScoped<PurchaseFutureDeliveryBalanceService>();
        var edm = new ODataConventionModelBuilder();
        edm.ConfigureODataEntities();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(PurchaseCoverageSummariesController).Assembly)
            .AddOData(o => o.AddRouteComponents("odata", edm.GetEdmModel()));
        await using var app = builder.Build();
        app.UseRouting();
        app.MapControllers();
        await app.StartAsync();
        var client = app.GetTestClient();

        var balance = await GetAsync(client, $"/odata/PurchaseInvoicesFutureDeliveryBalance(Key={mother.Key})");
        Assert.Equal(("InProgress", mother.Key), (balance.GetProperty("Situation").GetString(), balance.GetProperty("MotherKey").GetGuid()));
        Assert.Equal(40_000m, balance.GetProperty("Lines")[0].GetProperty("BalanceKg").GetDecimal());
        Assert.Equal((remittance.Key, "Confirmed"), (balance.GetProperty("Remittances")[0].GetProperty("Key").GetGuid(),
            balance.GetProperty("Remittances")[0].GetProperty("Status").GetString()));

        var ofInvoice = await GetAsync(client, $"/odata/PurchaseCoverageForInvoice(Key={remittance.Key})");
        Assert.Equal(mother.Key, ofInvoice.GetProperty("FutureDelivery").GetProperty("MotherKey").GetGuid());
        var ofContract = await GetAsync(client, $"/odata/PurchaseCoverageForContract(Key={seed.Contract1.Key})");
        Assert.Equal(mother.Key, ofContract.GetProperty("FutureDelivery")[0].GetProperty("MotherKey").GetGuid());

        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.GetAsync($"/odata/PurchaseInvoicesFutureDeliveryBalance(Key={mother.Key})")).StatusCode);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }
}
