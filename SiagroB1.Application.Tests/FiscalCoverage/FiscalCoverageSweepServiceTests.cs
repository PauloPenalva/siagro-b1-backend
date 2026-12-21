using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 cobertura fiscal, Review Focus 1: a varredura no fim de cada rodada da sincronização estorna o vínculo
/// vigente que sobrou em documento morto (gravado por um caminho que não passou pela sincronização).
/// </summary>
public class FiscalCoverageSweepServiceTests
{
    /// <summary>Gravação sem o interceptor: o documento morre e o vínculo fica vigente.</summary>
    private static async Task MutateBehindTheSyncAsync(FiscalCoverageSeed seed, Guid invoiceKey, Action<SalesInvoice> change)
    {
        var db = TestDb.CreateUnitOfWork(seed.DatabaseName);
        change(await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey));
        await db.SaveChangesAsync();
    }

    private static Task<int> SweepAsync(FiscalCoverageSeed seed) =>
        new FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None);

    [Fact]
    public async Task Sweep_reverses_live_links_of_dead_documents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cancelled = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var withoutNote = await seed.InvoiceAsync(10_000m, seed.Contract46);
        var healthy = await seed.InvoiceAsync(5_000m, seed.Contract45, NfeStatus.Authorized);
        await MutateBehindTheSyncAsync(seed, cancelled.Key, i => i.InvoiceStatus = InvoiceStatus.Cancelled);
        await MutateBehindTheSyncAsync(seed, withoutNote.Key, i => i.WithoutTaxDocument = true);
        Assert.Equal(3, (await seed.LinksAsync()).Count(l => l.Status != FiscalCoverageStatus.Reversed));

        var reversed = await SweepAsync(seed);

        Assert.Equal(2, reversed);
        var links = await seed.LinksAsync();
        var ofCancelled = Assert.Single(links, l => l.SalesInvoiceItemKey == cancelled.Items.Single().Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada", "Sistema"),
            (ofCancelled.Status, ofCancelled.ReversalReason, ofCancelled.ReversedBy));
        Assert.NotNull(ofCancelled.ReversedAt);
        var ofWithoutNote = Assert.Single(links, l => l.SalesInvoiceItemKey == withoutNote.Items.Single().Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, "Documento sem NF"), (ofWithoutNote.Status, ofWithoutNote.ReversalReason));
        Assert.Equal(FiscalCoverageStatus.Active,
            Assert.Single(links, l => l.SalesInvoiceItemKey == healthy.Items.Single().Key).Status);

        Assert.Equal(0, await SweepAsync(seed));
    }

    [Fact]
    public async Task Sweep_ignores_healthy_documents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.InvoiceAsync(10_000m, seed.Contract46);
        var before = await seed.LinksAsync();

        Assert.Equal(0, await SweepAsync(seed));

        var after = await seed.LinksAsync();
        Assert.Equal(before.Select(l => (l.Key, l.Status)), after.Select(l => (l.Key, l.Status)));
    }

    [Fact]
    public async Task Sweep_does_nothing_with_the_coverage_off()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await MutateBehindTheSyncAsync(seed, invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Cancelled);
        {
            var db = TestDb.CreateUnitOfWork(seed.DatabaseName);
            (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = false;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await SweepAsync(seed));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }
}
