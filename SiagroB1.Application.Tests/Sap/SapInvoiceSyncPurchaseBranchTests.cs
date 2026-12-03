using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// A rodada da sincronização (GAC-1226 fatia 3, Task 10) também acompanha o Documento de Entrada: chama o ramo da compra
/// no escopo da empresa, depois dos documentos de saída; falha dele só vai para o log e a rodada carimba como sempre. A
/// leitura da venda que falha (rodada da venda adiada, sem carimbo) não impede o ramo da compra, que não depende dela.
/// </summary>
public sealed class SapInvoiceSyncPurchaseBranchTests
{
    private readonly string _dbName = $"sync-purchase-{Guid.NewGuid()}";

    /// <summary>O que o ramo da compra de mentira viu: as chamadas e a empresa do escopo.</summary>
    private sealed class Calls
    {
        public int Count { get; set; }
        public string? Company { get; set; }
        public bool? ServiceLayerDown { get; set; }
    }

    /// <summary>O ramo da compra de mentira: conta as chamadas (na instância de <see cref="Calls"/> do teste) e, se pedido, estoura.</summary>
    private sealed class SpyPurchaseSync(ICompanyContext scopeCompany, Calls calls, Exception? failure)
        : SapPurchaseInvoiceSyncService(null!, null!, null!, null!, null!, TimeProvider.System,
            NullLogger<SapPurchaseInvoiceSyncService>.Instance)
    {
        public override Task SyncAllAsync(CancellationToken ct, bool serviceLayerDown = false)
        {
            calls.ServiceLayerDown = serviceLayerDown;
            calls.Count++;
            calls.Company = scopeCompany.Current?.Code;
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

    private sealed class FakeDbException() : DbException("SAP fora do ar");

    /// <summary>A leitura do OINV da venda estoura (banco do SAP fora do ar).</summary>
    private sealed class SaleReadFails(AppDbContext context, IServiceScopeFactory scopes)
        : SapInvoiceSyncService(context, SapLookupTestContext.Create(), new NoFiscal(), scopes, TimeProvider.System,
            NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext("0007"), new InMemorySapInvoiceSyncLock())
    {
        protected override Task<List<SapInvoiceStatus>> ReadSapChunkAsync(int[] docEntries, CancellationToken ct) =>
            throw new FakeDbException();
    }

    private IServiceScopeFactory Scopes(Calls calls, Exception? failure)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<ICompanyContext>(_ => FakeCompanyContext.Unresolved());
        services.AddScoped<SapPurchaseInvoiceSyncService>(sp =>
            new SpyPurchaseSync(sp.GetRequiredService<ICompanyContext>(), calls, failure));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private SapInvoiceSyncService Sync(Calls calls, Exception? failure) =>
        new(new AppDbContext(TestDb.Options(_dbName)), SapLookupTestContext.Create(), new NoFiscal(), Scopes(calls, failure),
            TimeProvider.System, NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext("0007"),
            new InMemorySapInvoiceSyncLock());

    private async Task<DateTime?> LastRunAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        return (await db.SapIntegrationSettings.AsNoTracking().SingleOrDefaultAsync())?.InvoiceSyncLastRunAt;
    }

    [Fact]
    public async Task Round_calls_the_purchase_branch_in_the_company_scope()
    {
        var calls = new Calls();

        await Sync(calls, failure: null).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, calls.Count);
        Assert.Equal("0007", calls.Company);
        // BE-M3: a Service Layer não foi achada fora nesta rodada (sem Service Layer configurada, nada a tentar).
        Assert.False(calls.ServiceLayerDown);
        Assert.NotNull(await LastRunAsync());
    }

    [Fact]
    public async Task Failing_purchase_branch_still_stamps_the_round()
    {
        var calls = new Calls();

        await Sync(calls, new InvalidOperationException("ramo da compra estourou")).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, calls.Count);
        Assert.NotNull(await LastRunAsync());
    }

    /// <summary>
    /// K3: a leitura do SAP da venda falha — a rodada da venda sai cedo e sem carimbo, como sempre —, mas o ramo da compra
    /// roda assim mesmo (ele não depende dessa leitura).
    /// </summary>
    [Fact]
    public async Task Sale_read_failure_still_runs_the_purchase_branch_and_keeps_the_round_unstamped()
    {
        await using (var db = new AppDbContext(TestDb.Options(_dbName)))
        {
            db.SalesInvoices.Add(new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "01", InvoiceNumber = "DS000001",
                InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = 777,
            });
            await db.SaveChangesAsync();
        }

        var calls = new Calls();

        await new SaleReadFails(new AppDbContext(TestDb.Options(_dbName)), Scopes(calls, null))
            .ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, calls.Count);
        Assert.Null(await LastRunAsync());
    }
}
