using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// A rodada da sincronização (GAC-1226 fatia 3, Task 10) também acompanha o Documento de Entrada: chama o ramo da compra
/// no escopo da empresa, depois dos documentos de saída; falha dele só vai para o log e a rodada carimba como sempre.
/// </summary>
public sealed class SapInvoiceSyncPurchaseBranchTests
{
    private readonly string _dbName = $"sync-purchase-{Guid.NewGuid()}";

    /// <summary>O ramo da compra de mentira: conta as chamadas, a empresa do escopo e, se pedido, estoura.</summary>
    private sealed class SpyPurchaseSync(ICompanyContext company, Exception? failure)
        : SapPurchaseInvoiceSyncService(null!, null!, null!, null!, null!, TimeProvider.System,
            NullLogger<SapPurchaseInvoiceSyncService>.Instance)
    {
        public static int Calls;
        public static string? Company;

        public override Task SyncAllAsync(CancellationToken ct)
        {
            Calls++;
            Company = company.Current?.Code;
            return failure is null ? Task.CompletedTask : throw failure;
        }
    }

    private sealed class NoFiscal : ISapFiscalDocumentSource
    {
        public bool IsAvailable => false;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private SapInvoiceSyncService Sync(Exception? failure)
    {
        SpyPurchaseSync.Calls = 0;
        SpyPurchaseSync.Company = null;
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<ICompanyContext>(_ => FakeCompanyContext.Unresolved());
        services.AddScoped<SapPurchaseInvoiceSyncService>(sp =>
            new SpyPurchaseSync(sp.GetRequiredService<ICompanyContext>(), failure));
        var provider = services.BuildServiceProvider();

        return new SapInvoiceSyncService(new AppDbContext(TestDb.Options(_dbName)), SapLookupTestContext.Create(),
            new NoFiscal(), provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext("0007"), new InMemorySapInvoiceSyncLock());
    }

    private async Task<DateTime?> LastRunAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        return (await db.SapIntegrationSettings.AsNoTracking().SingleOrDefaultAsync())?.InvoiceSyncLastRunAt;
    }

    [Fact]
    public async Task Round_calls_the_purchase_branch_in_the_company_scope()
    {
        await Sync(failure: null).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, SpyPurchaseSync.Calls);
        Assert.Equal("0007", SpyPurchaseSync.Company);
        Assert.NotNull(await LastRunAsync());
    }

    [Fact]
    public async Task Failing_purchase_branch_still_stamps_the_round()
    {
        await Sync(new InvalidOperationException("ramo da compra estourou")).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, SpyPurchaseSync.Calls);
        Assert.NotNull(await LastRunAsync());
    }
}
