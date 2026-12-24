using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 cobertura de compra, tarefa 1: a tabela passa a aceitar vínculo de compra (<see cref="FiscalCoverageSide.Purchase"/>,
/// chaves de venda nulas). Nada da venda pode enxergá-lo: cada teste monta o mesmo cenário com e sem um vínculo de compra
/// gravado à mão e compara. ⚠️ O InMemory não reproduz JOIN interno nem chave nula do SQL Server: estes testes fixam o
/// comportamento; a verificação das consultas em SQL Server é da tarefa 19.
/// </summary>
public class FiscalCoverageSideIsolationTests
{
    private const string User = "maria";

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static async Task<Guid> AddPurchaseLinkAsync(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, SalesInvoiceItemKey = null, SalesContractKey = null,
            DeliveryItemKey = null, PurchaseInvoiceItemKey = Guid.NewGuid(), PurchaseContractKey = Guid.NewGuid(),
            Quantity = 1_000m, Amount = 900m, Kind = FiscalCoverageKind.Invoice,
            Origin = FiscalCoverageOrigin.System, Status = FiscalCoverageStatus.Pending, CreatedAt = DateTime.Now, CreatedBy = User,
        };
        db.Context.FiscalCoverageLinks.Add(link);
        await db.SaveChangesAsync();
        return link.Key;
    }

    private static async Task AssertPurchaseLinkUntouchedAsync(FiscalCoverageSeed seed, Guid key)
    {
        var link = (await seed.LinksAsync()).Single(l => l.Key == key);
        Assert.Equal((FiscalCoverageSide.Purchase, FiscalCoverageStatus.Pending, 1_000m, 900m),
            (link.Side, link.Status, link.Quantity, link.Amount));
        Assert.Null(link.ReversedAt);
        Assert.Null(link.ReversalReason);
    }

    /// <summary>O resumo em JSON sem Guids nem carimbos de hora (cada cenário gera os seus): o que sobra é número, texto e situação.</summary>
    private static string Stable(object summary)
    {
        var json = Regex.Replace(JsonSerializer.Serialize(summary), "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "G");
        return Regex.Replace(json, "\"\\d{4}-\\d{2}-\\d{2}T[0-9:.+-]+\"", "\"T\"");
    }

    private static SapIntegrationSettingsModel SettingsModel(DateTime startDate) => new()
    {
        InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15, FiscalCoverageEnabled = true, FiscalCoverageStartDate = startDate,
    };

    [Fact]
    public async Task Start_date_change_ignores_purchase_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await AddPurchaseLinkAsync(seed);

        var saved = await new SapIntegrationSettingsService(seed.NewDb()).SaveAsync(SettingsModel(new DateTime(2026, 12, 5)));

        Assert.Equal(new DateTime(2026, 12, 5), saved.FiscalCoverageStartDate);
    }

    [Fact]
    public async Task Start_date_change_still_refuses_with_a_sale_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        await AddPurchaseLinkAsync(seed);
        Assert.Contains(await seed.LinksAsync(), l => l.Side == FiscalCoverageSide.Sale);

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => new SapIntegrationSettingsService(seed.NewDb()).SaveAsync(SettingsModel(new DateTime(2026, 12, 5))));

        Assert.Equal("A data de início não pode mudar: já existem vínculos de cobertura fiscal.", e.Message);
    }

    [Fact]
    public async Task Sweep_ignores_purchase_links()
    {
        var results = new List<int>();
        foreach (var withPurchase in new[] { false, true })
        {
            var seed = await FiscalCoverageSeed.CreateAsync();
            var dead = await seed.InvoiceAsync(5_000m, seed.Contract46, NfeStatus.Authorized);
            Guid? purchase = withPurchase ? await AddPurchaseLinkAsync(seed) : null;
            {
                // Gravação sem o interceptor: o documento morre e o vínculo fica vigente.
                var behind = TestDb.CreateUnitOfWork(seed.DatabaseName);
                (await behind.Context.SalesInvoices.SingleAsync(i => i.Key == dead.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
                await behind.SaveChangesAsync();
            }

            results.Add(await new FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None));

            if (purchase is { } key)
                await AssertPurchaseLinkUntouchedAsync(seed, key);
        }

        Assert.Equal(1, results[0]);
        Assert.Equal(results[0], results[1]);
    }

    [Fact]
    public async Task Purchase_link_is_reversed_through_the_purchase_branch_locking_the_purchase_document()
    {
        // O vínculo de compra não é achado pelo ramo da venda: quem o estorna é o ramo de compra, pelo lado (dado) do vínculo,
        // com a trava do Documento de Entrada que o carrega (e não a de um documento de venda).
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var purchase = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m);
        var locks = new FakeNfeNumberReservationService { NonReentrant = true };

        await new FiscalCoverageReverseLinkService(seed.FreshContext(), TestConfiguration.Erp("SAPB1"), locks)
            .ExecuteAsync(purchase.Key, "x", User);

        Assert.Equal([invoice.Key], locks.LockedKeys);
        var reversed = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "x", User, true),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy, reversed.ReversedManually));
    }

    [Fact]
    public async Task Contract_and_load_summaries_ignore_purchase_links()
    {
        var contract = new List<string>();
        var load = new List<string>();
        foreach (var withPurchase in new[] { false, true })
        {
            var seed = await FiscalCoverageSeed.CreateAsync();
            var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
            var db = seed.NewDb();
            var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
            item.DeliveredQuantity = 10_000m;
            item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
            await db.SaveChangesAsync();
            if (withPurchase)
                await AddPurchaseLinkAsync(seed);

            var summaryDb = seed.NewDb();
            var summary = new FiscalCoverageSummaryService(summaryDb.Context, new SalesContractsFixedVolumeService(summaryDb.Context),
                TestConfiguration.Erp("SAPB1"), new FakeUserPermissions());
            contract.Add(Stable(await summary.ForContractAsync(seed.Contract45.Key)));
            load.Add(Stable(await summary.ForLoadAsync(seed.Load.Key)));
        }

        Assert.Equal(contract[0], contract[1]);
        Assert.Equal(load[0], load[1]);
    }
}
