using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.2 e §6: a sincronização trata os vínculos à mão do complemento e da devolução fiscal quando o mundo muda
/// debaixo deles — documento cancelado, entrega cancelada, entrega movida de contrato (RS5) e o total da nota do SAP. A
/// sincronização nunca cria vínculo para esses documentos.
/// </summary>
public class FiscalAdjustmentLinkSyncTests
{
    private const string User = "maria";
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private static IConfiguration Erp() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build();

    private static FiscalAdjustmentLinksService Service(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static FiscalAdjustmentAllocation Alloc(SalesInvoice delivery, SalesContract contract, decimal kg, decimal amount) =>
        new(ItemOf(delivery), contract.Key, kg, amount);

    private static async Task<SalesInvoice> AdjustmentAsync(FiscalCoverageSeed seed, SalesInvoiceType type, SalesInvoice origin,
        decimal amount, decimal kg = 0m, bool valueOnly = true, NfeStatus nfeStatus = NfeStatus.None,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var invoice = seed.NewInvoice(type, kg, nfeStatus);
        invoice.SalesInvoiceOriginKey = origin.Key;
        var item = FiscalCoverageSeed.NewLine(valueOnly ? 1m : kg, valueOnly ? amount : amount / kg, seed.Contract45);
        item.SalesContractKey = null;
        item.ValueOnly = valueOnly;
        invoice.AddItem(item);
        configure?.Invoke(invoice, item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static Task<SalesInvoice> ComplementAsync(FiscalCoverageSeed seed, SalesInvoice origin, decimal amount,
        NfeStatus nfeStatus = NfeStatus.Authorized, Action<SalesInvoice, SalesInvoiceItem>? configure = null) =>
        AdjustmentAsync(seed, SalesInvoiceType.Complement, origin, amount, nfeStatus: nfeStatus, configure: configure);

    private static Task<SalesInvoice> FiscalReturnAsync(FiscalCoverageSeed seed, SalesInvoice origin, NfeStatus nfeStatus = NfeStatus.Authorized) =>
        AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, origin, 2_000m, kg: 1_000m, valueOnly: false, nfeStatus: nfeStatus);

    private static async Task<List<FiscalCoverageLink>> LinksOfAsync(FiscalCoverageSeed seed, SalesInvoice invoice) =>
        (await seed.LinksAsync()).Where(l => l.SalesInvoiceItemKey == ItemOf(invoice)).ToList();

    private static List<FiscalCoverageLink> Live(IEnumerable<FiscalCoverageLink> links) =>
        links.Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();

    private static Task MoveAsync(FiscalCoverageSeed seed, SalesInvoice invoice, SalesContract from, SalesContract to, decimal volume)
    {
        var db = seed.NewDb();
        return new SalesContractsReallocationCreateService(db, new SalesShipmentReleaseMovementGuardService(db.Context))
            .ExecuteWithTransactionAsync(ItemOf(invoice), from.Key, to.Key, null, volume, User);
    }

    /// <summary>Cancelamento pela situação (a NF-e autorizada não passa pelo cancelamento comum): o interceptor sincroniza.</summary>
    private static async Task CancelAsync(FiscalCoverageSeed seed, Guid invoiceKey, string userName)
    {
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey);
        invoice.InvoiceStatus = InvoiceStatus.Cancelled;
        invoice.CanceledAt = DateTime.Now;
        invoice.CanceledBy = userName;
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- documento cancelado

    [Fact]
    public async Task Cancelled_adjustment_reverses_its_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 500m);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User);
        Assert.Single(Live(await LinksOfAsync(seed, complement)));

        await CancelAsync(seed, complement.Key, User);

        var link = Assert.Single(await LinksOfAsync(seed, complement));
        Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada", false), (link.Status, link.ReversalReason, link.ReversedManually));
    }

    // ---------------------------------------------------------------- entrega cancelada

    [Fact]
    public async Task Cancelled_delivery_reverses_adjustment_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 500m);
        var fiscalReturn = await FiscalReturnAsync(seed, delivery);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User);
        await Service(seed).AddAsync(fiscalReturn.Key, [Alloc(delivery, seed.Contract45, 400m, 800m)], User);

        await CancelAsync(seed, delivery.Key, User);

        foreach (var doc in new[] { complement, fiscalReturn })
        {
            var link = Assert.Single(await LinksOfAsync(seed, doc));
            Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason, false),
                (link.Status, link.ReversalReason, link.ReversedManually));
        }

        // O saldo a ratear do documento voltou: dá para ratear o valor inteiro de novo em outra entrega.
        var other = await seed.InvoiceAsync(10_000m, seed.Contract46, NfeStatus.Authorized);
        await Service(seed).AddAsync(complement.Key, [Alloc(other, seed.Contract46, 0m, 500m)], User);
        Assert.Equal(500m, Live(await LinksOfAsync(seed, complement)).Sum(l => l.Amount));
    }

    // ---------------------------------------------------------------- entrega movida (RS5)

    [Fact]
    public async Task Moved_delivery_carries_adjustment_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        var fiscalReturn = await FiscalReturnAsync(seed, delivery);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);
        await Service(seed).AddAsync(fiscalReturn.Key, [Alloc(delivery, seed.Contract45, 1_000m, 2_000m)], User);
        var oldComplement = Assert.Single(await LinksOfAsync(seed, complement));
        var oldReturn = Assert.Single(await LinksOfAsync(seed, fiscalReturn));

        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);

        // Complemento: 1/4 da entrega foi para o CV000046 (R$ 250,00 de R$ 1.000,00).
        var links = await LinksOfAsync(seed, complement);
        var reversed = Assert.Single(links, l => l.Key == oldComplement.Key);
        Assert.Equal(FiscalCoverageStatus.Reversed, reversed.Status);
        Assert.Equal("Entrega movida do contrato CV000045 para o CV000046", reversed.ReversalReason);
        Assert.False(reversed.ReversedManually);
        var live = Live(links);
        Assert.Equal(2, live.Count);
        Assert.Equal(1_000m, live.Sum(l => l.Amount));
        Assert.Equal(750m, live.Single(l => l.SalesContractKey == seed.Contract45.Key).Amount);
        Assert.Equal(250m, live.Single(l => l.SalesContractKey == seed.Contract46.Key).Amount);
        Assert.All(live, l => Assert.Equal((FiscalCoverageKind.Complement, FiscalCoverageOrigin.Manual, FiscalCoverageStatus.Active,
            oldComplement.Key, oldComplement.DeliveryItemKey, oldComplement.ShipmentLoadKey),
            (l.Kind, l.Origin, l.Status, l.ReplacesLinkKey, l.DeliveryItemKey, l.ShipmentLoadKey)));

        // Devolução fiscal: continua negativa, kg e R$.
        var returnLive = Live(await LinksOfAsync(seed, fiscalReturn));
        Assert.Equal(2, returnLive.Count);
        Assert.Equal((-1_000m, -2_000m), (returnLive.Sum(l => l.Quantity), returnLive.Sum(l => l.Amount)));
        Assert.All(returnLive, l => Assert.Equal((FiscalCoverageKind.FiscalReturn, FiscalCoverageOrigin.Manual, oldReturn.Key),
            (l.Kind, l.Origin, l.ReplacesLinkKey)));
        Assert.Equal((-250m, -500m), returnLive.Where(l => l.SalesContractKey == seed.Contract46.Key)
            .Select(l => (l.Quantity, l.Amount)).Single());
    }

    [Fact]
    public async Task Manually_reversed_adjustment_link_does_not_come_back_on_move()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        var keys = await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);
        var reverse = new FiscalCoverageReverseLinkService(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });
        await reverse.ExecuteAsync(keys.Single(), "engano", User);

        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, 10_000m);

        Assert.Empty(Live(await LinksOfAsync(seed, complement)));
        Assert.Single(await LinksOfAsync(seed, complement));
    }

    // ---------------------------------------------------------------- nunca cria

    [Fact]
    public async Task Sync_never_creates_links_for_adjustment_documents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 500m, NfeStatus.None);
        var fiscalReturn = await FiscalReturnAsync(seed, delivery, NfeStatus.None);

        // Autoriza, muda a nota do SAP, confirma e cancela: nada disso cria vínculo.
        foreach (var doc in new[] { complement, fiscalReturn })
        {
            var db = seed.NewDb();
            var stored = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == doc.Key);
            stored.NfeStatus = NfeStatus.Authorized;
            stored.Items.Single().SapLineTotal = stored.Items.Single().Total;
            await db.SaveChangesAsync();
        }
        await CancelAsync(seed, complement.Key, User);

        Assert.DoesNotContain(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == ItemOf(complement) || l.SalesInvoiceItemKey == ItemOf(fiscalReturn));
    }

    // ---------------------------------------------------------------- valor do SAP

    private async Task<int> AlignAsync(FiscalCoverageSeed seed) =>
        await new FiscalCoverageSapAmountService(seed.NewDb().Context, _sap, new FakeNfeNumberReservationService { NonReentrant = true })
            .ExecuteAsync(CancellationToken.None);

    private void SapInvoice(int docEntry, decimal quantity, decimal lineTotal)
    {
        _sap.SapInvoices.Add(new SapInvoice { DocEntry = docEntry, DocNum = docEntry, Canceled = "N" });
        _sap.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = FiscalCoverageSeed.Product, Quantity = quantity, LineTotal = lineTotal, Price = lineTotal,
        });
        _sap.SaveChanges();
    }

    [Fact]
    public async Task Sap_line_total_is_stored_for_adjustment_documents_and_is_the_ceiling()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var complement = await ComplementAsync(seed, delivery, 10_000m, configure: (invoice, _) =>
        {
            invoice.SapDocEntry = 5001;
            invoice.SapDraftEntry = 6001;
        });
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 5_000m)], User);
        SapInvoice(5001, 1m, 9_999.99m);

        Assert.Equal(1, await AlignAsync(seed));

        var item = await seed.NewDb().Context.Set<SalesInvoiceItem>().AsNoTracking().SingleAsync(i => i.Key == ItemOf(complement));
        Assert.Equal(9_999.99m, item.SapLineTotal);
        // O vínculo à mão não é realinhado sozinho.
        var link = Assert.Single(await LinksOfAsync(seed, complement));
        Assert.Equal((FiscalCoverageStatus.Active, 5_000m), (link.Status, link.Amount));

        // Teto em R$ = valor do SAP: o do Siagro (R$ 5.000,00 restantes) estoura em um centavo.
        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 5_000m)], User));
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 4_999.99m)], User);
        Assert.Equal(9_999.99m, Live(await LinksOfAsync(seed, complement)).Sum(l => l.Amount));
    }
}
