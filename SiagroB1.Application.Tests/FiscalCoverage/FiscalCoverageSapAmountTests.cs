using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226, conferência real de 21/12/2026 (correção 1): "Fiscal = valor das NFs". Com a nota do SAP existindo, o vínculo
/// usa o total da linha da nota do SAP (INV1/RIN1.LineTotal, a mesma base de <c>SalesInvoiceItem.Total</c>: quantidade ×
/// preço, sem imposto nem frete). O SAP grava o preço com 6 casas: 40.000 kg × 1,98333333 vira R$ 79.333,32 lá e
/// R$ 79.333,33 no Siagro.
/// </summary>
public class FiscalCoverageSapAmountTests
{
    private const decimal Price = 1.98333333m;
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private Task<int> AlignAsync(FiscalCoverageSeed seed) =>
        new FiscalCoverageSapAmountService(seed.NewDb().Context, _sap).ExecuteAsync(CancellationToken.None);

    private void SapInvoice(int docEntry, params (string ItemCode, decimal Quantity, decimal LineTotal)[] lines)
    {
        _sap.SapInvoices.Add(new SapInvoice { DocEntry = docEntry, DocNum = docEntry, Canceled = "N" });
        for (var i = 0; i < lines.Length; i++)
            _sap.SapInvoiceLines.Add(new SapInvoiceLine
            {
                DocEntry = docEntry, LineNum = i, ItemCode = lines[i].ItemCode, Quantity = lines[i].Quantity,
                LineTotal = lines[i].LineTotal, Price = Math.Round(Price, 6),
            });
        _sap.SaveChanges();
    }

    private void SapCreditMemo(int docEntry, string itemCode, decimal quantity, decimal lineTotal)
    {
        _sap.SapCreditMemos.Add(new SapCreditMemo { DocEntry = docEntry, DocNum = docEntry, Canceled = "N" });
        _sap.SapCreditMemoLines.Add(new SapCreditMemoLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = itemCode, Quantity = quantity, LineTotal = lineTotal,
            Price = Math.Round(Price, 6),
        });
        _sap.SaveChanges();
    }

    private static Action<SalesInvoice, SalesInvoiceItem> IssuedInSap(int docEntry) => (invoice, item) =>
    {
        invoice.SapDocEntry = docEntry;
        invoice.SapDraftEntry = 900 + docEntry;
        item.UnitPrice = Price;
    };

    /// <summary>Marca a nota do SAP no documento já gravado, como a adoção da sincronização faz (sem passar pelo vínculo).</summary>
    private static async Task AdoptAsync(FiscalCoverageSeed seed, Guid invoiceKey, int docEntry)
    {
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey);
        invoice.SapDocEntry = docEntry;
        invoice.SapDraftEntry = 900 + docEntry;
        invoice.NfeStatus = NfeStatus.Authorized;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Link_takes_the_sap_line_total_when_the_note_exists()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310038));
        SapInvoice(310038, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);

        Assert.Equal(1, await AlignAsync(seed));

        var links = await seed.LinksAsync();
        var old = Assert.Single(links, l => l.Status == FiscalCoverageStatus.Reversed);
        Assert.Equal((79_333.33m, FiscalCoverageRules.SapAmountReason), (old.Amount, old.ReversalReason));
        var live = Assert.Single(links, l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageStatus.Active, 40_000m, 79_333.32m, old.Key, FiscalCoverageOrigin.System),
            (live.Status, live.Quantity, live.Amount, live.ReplacesLinkKey, live.Origin));
        Assert.Equal(invoice.Items.Single().Key, live.SalesInvoiceItemKey);

        var item = await seed.NewDb().Context.Set<SalesInvoiceItem>().AsNoTracking().SingleAsync(i => i.Key == invoice.Items.Single().Key);
        Assert.Equal(79_333.32m, item.SapLineTotal);

        // Idempotente: a próxima rodada não lê de novo nem estorna.
        Assert.Equal(0, await AlignAsync(seed));
        Assert.Equal(2, (await seed.LinksAsync()).Count);
    }

    [Fact]
    public async Task Pending_link_is_corrected_when_the_sap_note_shows_up_later()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (_, item) => item.UnitPrice = Price);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);

        // Ainda sem nota no SAP (esboço não efetivado): fica o valor do Siagro.
        Assert.Equal(0, await AlignAsync(seed));
        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);

        SapInvoice(310038, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        await AdoptAsync(seed, invoice.Key, 310038);
        Assert.Equal(1, await AlignAsync(seed));

        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageStatus.Active, 79_333.32m), (live.Status, live.Amount));
    }

    [Fact]
    public async Task Same_value_in_sap_keeps_the_link_untouched()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310040));
        SapInvoice(310040, (FiscalCoverageSeed.Product, 40_000m, 79_333.33m));

        Assert.Equal(1, await AlignAsync(seed));

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Active, 79_333.33m), (link.Status, link.Amount));
    }

    [Fact]
    public async Task Line_split_over_two_contracts_sums_to_the_sap_line_total()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // A entrega repartida em dois contratos (25.000 no CV000045, 15.000 no CV000046): dois vínculos da mesma linha.
        var invoice = seed.NewInvoice(SalesInvoiceType.Normal, 40_000m, NfeStatus.Authorized);
        invoice.ShipmentLoadKey = seed.Load.Key;
        var line = FiscalCoverageSeed.NewLine(40_000m, Price, seed.Contract45);
        invoice.AddItem(line);
        IssuedInSap(310041)(invoice, line);
        seed.Db.Context.SalesInvoices.Add(invoice);
        seed.Db.Context.SalesContractsAllocations.AddRange(
            FiscalCoverageSeed.NewAllocation(line, seed.Contract45, 25_000m, SalesContractAllocationOrigin.Billing),
            FiscalCoverageSeed.NewAllocation(line, seed.Contract46, 15_000m, SalesContractAllocationOrigin.Billing));
        await seed.Db.SaveChangesAsync();
        var before = (await seed.LinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(2, before.Count);
        Assert.Equal(79_333.33m, before.Sum(l => l.Amount));

        SapInvoice(310041, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        await AlignAsync(seed);

        var live = (await seed.LinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(2, live.Count);
        Assert.Equal(79_333.32m, live.Sum(l => l.Amount));
        Assert.Equal(40_000m, live.Sum(l => l.Quantity));
        Assert.Equal(25_000m, live.Single(l => l.SalesContractKey == seed.Contract45.Key).Quantity);
    }

    [Fact]
    public async Task Return_credit_memo_aligns_the_negative_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310042));
        var refusal = await seed.ReturnAsync(origin, 2_000m, (invoice, _) =>
        {
            invoice.SapDocEntry = 7001;
            invoice.SapDraftEntry = 8001;
            invoice.NfeStatus = NfeStatus.Authorized;
        });
        SapInvoice(310042, (FiscalCoverageSeed.Product, 40_000m, 79_333.33m));
        SapCreditMemo(7001, FiscalCoverageSeed.Product, 2_000m, 3_966.66m);
        var before = Assert.Single(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == refusal.Items.Single().Key);
        Assert.Equal(-3_966.67m, before.Amount);

        await AlignAsync(seed);

        var live = Assert.Single(await seed.LinksAsync(),
            l => l.SalesInvoiceItemKey == refusal.Items.Single().Key && l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((-2_000m, -3_966.66m, FiscalCoverageKind.Return), (live.Quantity, live.Amount, live.Kind));
    }

    [Fact]
    public async Task Sap_line_that_does_not_match_the_item_is_not_used()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310043));
        SapInvoice(310043, (FiscalCoverageSeed.Product, 38_000m, 75_366.65m));

        Assert.Equal(0, await AlignAsync(seed));

        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);
    }

    [Fact]
    public async Task Link_created_after_the_sap_amount_is_known_uses_it()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, (invoice, item) =>
        {
            IssuedInSap(310044)(invoice, item);
            item.SapLineTotal = 79_333.32m;
        });

        Assert.Equal(79_333.32m, Assert.Single(await seed.LinksAsync()).Amount);
    }
}
