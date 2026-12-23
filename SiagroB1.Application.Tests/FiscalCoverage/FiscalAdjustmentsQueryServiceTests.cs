using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §9: a lista "Ajustes fiscais de venda" (filtros, saldo a ratear em lote) e a busca de entregas do rateio.
/// O saldo a ratear da lista precisa ser o mesmo do resumo do documento (<c>LineBalances</c>), sem consulta por documento.
/// </summary>
public class FiscalAdjustmentsQueryServiceTests
{
    private const string User = "maria";
    private const string OtherCustomer = "C0002";
    private const string OtherProduct = "200002";

    private static IConfiguration Erp(string erp = "SAPB1") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp }).Build();

    private static FiscalAdjustmentsQueryService Query(FiscalCoverageSeed seed, string erp = "SAPB1")
    {
        var db = seed.NewDb();
        var summary = new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(erp),
            new FakeUserPermissions());
        return new FiscalAdjustmentsQueryService(db.Context, Erp(erp), summary);
    }

    private static FiscalCoverageSummaryService Summary(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), new FakeUserPermissions());
    }

    private static FiscalAdjustmentLinksService Links(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static FiscalAdjustmentListFilter NoFilter => new(null, null, null, null, false, null, null);

    /// <summary>Entrega de 10.000 kg a R$ 2,00, autorizada e conferida.</summary>
    private static async Task<SalesInvoice> DeliveryAsync(FiscalCoverageSeed seed, SalesContract? contract = null, decimal kg = 10_000m,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var delivery = await seed.InvoiceAsync(kg, contract ?? seed.Contract45, NfeStatus.Authorized, configure);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = kg;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
        return delivery;
    }

    private static async Task<SalesInvoice> AdjustmentAsync(FiscalCoverageSeed seed, SalesInvoiceType type, SalesInvoice origin,
        decimal amount, decimal kg, bool valueOnly = false, DateTime? date = null, NfeStatus nfeStatus = NfeStatus.Authorized,
        Action<SalesInvoice>? configure = null)
    {
        var invoice = seed.NewInvoice(type, kg, nfeStatus);
        invoice.SalesInvoiceOriginKey = origin.Key;
        invoice.CardCode = origin.CardCode;
        if (date is { } d)
            invoice.InvoiceDate = d;
        var item = FiscalCoverageSeed.NewLine(valueOnly ? 1m : kg, valueOnly ? amount : amount / kg, seed.Contract45);
        item.SalesContractKey = null;
        item.ValueOnly = valueOnly;
        item.SalesInvoiceItemOriginKey = origin.Items.Single().Key;
        invoice.AddItem(item);
        configure?.Invoke(invoice);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static Task AllocateAsync(FiscalCoverageSeed seed, SalesInvoice adjustment, SalesInvoice delivery, decimal kg, decimal amount,
        SalesContract? contract = null) =>
        Links(seed).AddAsync(adjustment.Key,
            [new FiscalAdjustmentAllocation(ItemOf(delivery), (contract ?? seed.Contract45).Key, kg, amount)], User);

    // ------------------------------------------------------------------ lista

    [Fact]
    public async Task List_returns_the_row_with_cited_note_load_and_remaining()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed, configure: (i, _) => i.TaxDocumentNumber = "1500");
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m,
            configure: i => { i.ShipmentLoadKey = seed.Load.Key; i.TaxDocumentNumber = "1600"; });
        await AllocateAsync(seed, complement, delivery, 4_000m, 4_000m);

        var row = Assert.Single(await Query(seed).ListAsync(NoFilter));

        Assert.Equal(complement.Key, row.Key);
        Assert.Equal(complement.InvoiceNumber, row.InvoiceNumber);
        Assert.Equal("Complement", row.Type);
        Assert.Equal("Confirmed", row.InvoiceStatus);
        Assert.Equal("Authorized", row.NfeStatus);
        Assert.Equal("1600", row.TaxDocumentNumber);
        Assert.Equal(FiscalCoverageSeed.InvoiceDate, row.InvoiceDate);
        Assert.Equal(FiscalCoverageSeed.Customer, row.CardCode);
        Assert.Equal("CLIENTE TESTE LTDA", row.CardName);
        Assert.Equal(delivery.InvoiceNumber, row.OriginInvoiceNumber);
        Assert.Equal("1500", row.OriginTaxDocumentNumber);
        Assert.Equal(seed.Load.Code, row.LoadCode);
        Assert.Equal(10_000m, row.Quantity);
        Assert.Equal(10_000m, row.Amount);
        Assert.Equal(6_000m, row.RemainingQuantity);
        Assert.Equal(6_000m, row.RemainingAmount);
    }

    [Fact]
    public async Task List_flags_value_only_documents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var withKg = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m);
        var valueOnly = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true);
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, delivery, 400m, 200m);

        var rows = (await Query(seed).ListAsync(NoFilter)).ToDictionary(r => r.Key);

        Assert.False(rows[withKg.Key].ValueOnly);
        Assert.True(rows[valueOnly.Key].ValueOnly);
        Assert.False(rows[fiscalReturn.Key].ValueOnly);
    }

    [Fact]
    public async Task List_leaves_out_normal_and_return_documents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        await seed.ReturnAsync(delivery, 1_000m);

        Assert.Empty(await Query(seed).ListAsync(NoFilter));
    }

    [Fact]
    public async Task List_filters_by_customer()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var mine = await DeliveryAsync(seed);
        var other = await DeliveryAsync(seed, configure: (i, _) => i.CardCode = OtherCustomer);
        var a = await AdjustmentAsync(seed, SalesInvoiceType.Complement, mine, 1_000m, 500m);
        await AdjustmentAsync(seed, SalesInvoiceType.Complement, other, 1_000m, 500m);

        var rows = await Query(seed).ListAsync(NoFilter with { CardCode = FiscalCoverageSeed.Customer });

        Assert.Equal(a.Key, Assert.Single(rows).Key);
    }

    [Fact]
    public async Task List_filters_by_contract_of_the_linked_delivery_or_of_the_cited_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var d45 = await DeliveryAsync(seed, seed.Contract45);
        var d46 = await DeliveryAsync(seed, seed.Contract46);
        var viaLink = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d45, 1_000m, 500m);
        await AllocateAsync(seed, viaLink, d46, 500m, 1_000m, seed.Contract46);
        var viaNote = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d45, 1_000m, 500m);
        var neither = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d45, 1_000m, 500m);

        var rows46 = await Query(seed).ListAsync(NoFilter with { SalesContractKey = seed.Contract46.Key });
        var rows45 = await Query(seed).ListAsync(NoFilter with { SalesContractKey = seed.Contract45.Key });

        Assert.Equal([viaLink.Key], rows46.Select(r => r.Key));
        // Contrato 45: a NF citada (viaLink, viaNote, neither) é de entrega nele.
        Assert.Equal(new[] { viaLink.Key, viaNote.Key, neither.Key }.Order(), rows45.Select(r => r.Key).Order());
    }

    [Fact]
    public async Task List_filters_by_customer_contract_number_contained_in_the_complement()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Contract45.Complement = "PEDIDO 1248/2026";
        seed.Contract46.Complement = "PEDIDO 9999";
        await seed.Db.SaveChangesAsync();
        var d45 = await DeliveryAsync(seed, seed.Contract45);
        var d46 = await DeliveryAsync(seed, seed.Contract46);
        var byNote = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d45, 1_000m, 500m);
        var byLink = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d46, 1_000m, 500m);
        // A NF citada é do contrato 46; o vínculo leva ao 45.
        await AllocateAsync(seed, byLink, d45, 500m, 1_000m, seed.Contract45);
        var notMatching = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, d46, 400m, 200m);

        var rows = await Query(seed).ListAsync(NoFilter with { CustomerContractNumber = "1248" });

        Assert.Equal(new[] { byNote.Key, byLink.Key }.Order(), rows.Select(r => r.Key).Order());
        Assert.DoesNotContain(rows, r => r.Key == notMatching.Key);
    }

    [Fact]
    public async Task List_filters_by_status()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var confirmed = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m);
        var pending = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m,
            configure: i => i.InvoiceStatus = InvoiceStatus.Pending);

        Assert.Equal(confirmed.Key, Assert.Single(await Query(seed).ListAsync(NoFilter with { Status = "Confirmed" })).Key);
        Assert.Equal(pending.Key, Assert.Single(await Query(seed).ListAsync(NoFilter with { Status = "pending" })).Key);
        await Assert.ThrowsAsync<DefaultException>(() => Query(seed).ListAsync(NoFilter with { Status = "Nope" }));
    }

    [Fact]
    public async Task List_filters_by_date_range_including_the_last_day_and_orders_newest_first()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var d10 = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m, date: new DateTime(2026, 12, 10));
        var d15 = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m, date: new DateTime(2026, 12, 15));
        var d20 = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m, date: new DateTime(2026, 12, 20));

        Assert.Equal([d20.Key, d15.Key, d10.Key], (await Query(seed).ListAsync(NoFilter)).Select(r => r.Key));
        Assert.Equal([d15.Key, d10.Key],
            (await Query(seed).ListAsync(NoFilter with { DateTo = new DateTime(2026, 12, 15) })).Select(r => r.Key));
        Assert.Equal([d20.Key, d15.Key],
            (await Query(seed).ListAsync(NoFilter with { DateFrom = new DateTime(2026, 12, 15) })).Select(r => r.Key));
    }

    [Fact]
    public async Task OnlyUnallocated_keeps_documents_with_balance_to_allocate_and_drops_dead_ones()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var open = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m);
        var partial = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m);
        await AllocateAsync(seed, partial, delivery, 4_000m, 4_000m);
        var full = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m);
        await AllocateAsync(seed, full, delivery, 10_000m, 10_000m);
        var dead = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m,
            configure: i => i.InvoiceStatus = InvoiceStatus.Cancelled);

        var all = await Query(seed).ListAsync(NoFilter);
        var rows = await Query(seed).ListAsync(NoFilter with { OnlyUnallocated = true });

        Assert.Equal(4, all.Count);
        Assert.Equal(new[] { open.Key, partial.Key }.Order(), rows.Select(r => r.Key).Order());
        Assert.Equal(0m, all.Single(r => r.Key == dead.Key).RemainingAmount);
        Assert.Equal(0m, all.Single(r => r.Key == full.Key).RemainingAmount);
    }

    [Fact]
    public async Task Reversed_links_do_not_count_as_allocated()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m);
        await AllocateAsync(seed, complement, delivery, 10_000m, 10_000m);
        var link = (await seed.LinksAsync()).Single(l => l.Kind == FiscalCoverageKind.Complement);
        var db = seed.NewDb();
        var tracked = await db.Context.FiscalCoverageLinks.SingleAsync(l => l.Key == link.Key);
        tracked.Status = FiscalCoverageStatus.Reversed;
        await db.SaveChangesAsync();

        var row = Assert.Single(await Query(seed).ListAsync(NoFilter with { OnlyUnallocated = true }));

        Assert.Equal(10_000m, row.RemainingQuantity);
        Assert.Equal(10_000m, row.RemainingAmount);
    }

    [Fact]
    public async Task List_remaining_equals_the_per_document_remaining_for_every_kind_of_document()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var normal = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m);
        await AllocateAsync(seed, normal, delivery, 3_000m, 4_500m);
        var valueOnly = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 5_000m, 0m, valueOnly: true);
        await AllocateAsync(seed, valueOnly, delivery, 0m, 1_250m);
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, delivery, 2_000m, 1_000m);
        await AllocateAsync(seed, fiscalReturn, delivery, 400m, 800m);
        var dead = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 2_000m, 1_000m,
            configure: i => i.InvoiceStatus = InvoiceStatus.Cancelled);

        var rows = (await Query(seed).ListAsync(NoFilter)).ToDictionary(r => r.Key);
        Assert.Equal(4, rows.Count);

        foreach (var document in new[] { normal, valueOnly, fiscalReturn, dead })
        {
            var balance = Assert.Single((await Summary(seed).ForInvoiceAsync(document.Key)).LineBalances);
            Assert.Equal(balance.RemainingQuantity, rows[document.Key].RemainingQuantity);
            Assert.Equal(balance.RemainingAmount, rows[document.Key].RemainingAmount);
        }

        Assert.Equal(0m, rows[valueOnly.Key].Quantity);
        Assert.Equal(0m, rows[valueOnly.Key].RemainingQuantity);
        Assert.Equal(3_750m, rows[valueOnly.Key].RemainingAmount);
        Assert.Equal(600m, rows[fiscalReturn.Key].RemainingQuantity);
        Assert.Equal(1_200m, rows[fiscalReturn.Key].RemainingAmount);
        Assert.Equal(0m, rows[dead.Key].RemainingAmount);
    }

    [Fact]
    public async Task List_is_empty_outside_sapb1_or_with_coverage_off()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 500m);

        Assert.Empty(await Query(seed, "STANDALONE").ListAsync(NoFilter));

        var off = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var offDelivery = await DeliveryAsync(off);
        await AdjustmentAsync(off, SalesInvoiceType.Complement, offDelivery, 1_000m, 500m);
        Assert.Empty(await Query(off).ListAsync(NoFilter));
    }

    [Fact]
    public async Task List_is_capped_at_500_rows()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        for (var i = 0; i < FiscalAdjustmentsQueryService.ListLimit + 3; i++)
        {
            var invoice = seed.NewInvoice(SalesInvoiceType.Complement, 1m);
            invoice.SalesInvoiceOriginKey = delivery.Key;
            var item = FiscalCoverageSeed.NewLine(1m, 10m, seed.Contract45);
            item.SalesContractKey = null;
            invoice.AddItem(item);
            seed.Db.Context.SalesInvoices.Add(invoice);
        }
        await seed.Db.SaveChangesAsync();

        Assert.Equal(500, FiscalAdjustmentsQueryService.ListLimit);
        Assert.Equal(500, (await Query(seed).ListAsync(NoFilter)).Count);
    }

    // ------------------------------------------------------------------ busca de entregas

    private static FiscalAdjustmentDeliverySearch Search(Guid? key = null, Guid? originItemKey = null) =>
        new(key, originItemKey, null, null, null, null, null);

    [Fact]
    public async Task Search_by_document_offers_same_customer_and_product_deliveries_per_contract()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cited = await DeliveryAsync(seed, seed.Contract45);
        var other = await DeliveryAsync(seed, seed.Contract46, 5_000m);
        await DeliveryAsync(seed, seed.Contract45, configure: (i, _) => i.CardCode = OtherCustomer);
        await DeliveryAsync(seed, seed.Contract45, configure: (_, item) => item.ItemCode = OtherProduct);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, 1_000m, 500m);

        var rows = await Query(seed).SearchDeliveriesAsync(Search(key: complement.Key));

        Assert.Equal(new[] { ItemOf(cited), ItemOf(other) }.Order(), rows.Select(r => r.DeliveryItemKey).Order());
        var second = rows.Single(r => r.DeliveryItemKey == ItemOf(other));
        Assert.Equal(seed.Contract46.Key, second.SalesContractKey);
        Assert.Equal("CV000046", second.ContractCode);
        Assert.Equal(CoverageAssessment.Final, second.Assessment);
        Assert.Equal(5_000m, second.RealQuantity);
        Assert.Equal(10_500m, second.RealAmount);
        Assert.Equal(5_000m, second.FiscalQuantity);
        Assert.Equal(0m, second.BalanceQuantity);
    }

    [Fact]
    public async Task Search_before_creating_uses_the_cited_line_for_customer_and_product()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cited = await DeliveryAsync(seed);
        var other = await DeliveryAsync(seed, seed.Contract46, 5_000m);
        await DeliveryAsync(seed, seed.Contract45, configure: (i, _) => i.CardCode = OtherCustomer);

        var rows = await Query(seed).SearchDeliveriesAsync(Search(originItemKey: ItemOf(cited)));

        Assert.Equal(new[] { ItemOf(cited), ItemOf(other) }.Order(), rows.Select(r => r.DeliveryItemKey).Order());
    }

    [Fact]
    public async Task Search_without_key_or_line_is_refused_and_unknown_ones_are_not_found()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        await Assert.ThrowsAsync<DefaultException>(() => Query(seed).SearchDeliveriesAsync(Search()));
        await Assert.ThrowsAsync<NotFoundException>(() => Query(seed).SearchDeliveriesAsync(Search(key: Guid.NewGuid())));
        await Assert.ThrowsAsync<NotFoundException>(() => Query(seed).SearchDeliveriesAsync(Search(originItemKey: Guid.NewGuid())));
    }

    [Fact]
    public async Task Search_by_a_normal_document_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);

        await Assert.ThrowsAsync<DefaultException>(() => Query(seed).SearchDeliveriesAsync(Search(key: delivery.Key)));
    }

    [Fact]
    public async Task Search_filters_by_contract_customer_contract_number_note_tax_number_and_load()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Contract45.Complement = "PEDIDO 1248";
        seed.Contract46.Complement = "PEDIDO 7777";
        await seed.Db.SaveChangesAsync();
        var d45 = await DeliveryAsync(seed, seed.Contract45, configure: (i, _) => i.TaxDocumentNumber = "9001");
        var d46 = await DeliveryAsync(seed, seed.Contract46, 5_000m,
            (i, _) => { i.TaxDocumentNumber = "9002"; i.ShipmentLoadKey = null; });
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, d45, 1_000m, 500m);
        var key = complement.Key;

        async Task<List<Guid>> Keys(FiscalAdjustmentDeliverySearch s) =>
            (await Query(seed).SearchDeliveriesAsync(s)).Select(r => r.DeliveryItemKey).ToList();

        Assert.Equal([ItemOf(d46)], await Keys(Search(key) with { SalesContractKey = seed.Contract46.Key }));
        Assert.Equal([ItemOf(d45)], await Keys(Search(key) with { CustomerContractNumber = "1248" }));
        Assert.Equal([ItemOf(d46)], await Keys(Search(key) with { InvoiceNumber = d46.InvoiceNumber![^4..] }));
        Assert.Equal([ItemOf(d46)], await Keys(Search(key) with { TaxDocumentNumber = "9002" }));
        Assert.Equal([ItemOf(d45)], await Keys(Search(key) with { LoadCode = "CG000001" }));
        Assert.Empty(await Keys(Search(key) with { LoadCode = "CG999999" }));
    }

    [Fact]
    public async Task Search_leaves_out_returns_dead_documents_and_ones_before_the_start_date()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var good = await DeliveryAsync(seed);
        var cancelled = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Cancelled);
        var old = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceDate = FiscalCoverageSeed.StartDate.AddDays(-5));
        await seed.ReturnAsync(good, 1_000m);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, good, 1_000m, 500m);

        var rows = await Query(seed).SearchDeliveriesAsync(Search(key: complement.Key));

        Assert.Equal([ItemOf(good)], rows.Select(r => r.DeliveryItemKey));
        Assert.DoesNotContain(rows, r => r.DeliveryItemKey == ItemOf(cancelled) || r.DeliveryItemKey == ItemOf(old));
    }

    [Fact]
    public async Task Search_is_empty_outside_sapb1()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);

        Assert.Empty(await Query(seed, "STANDALONE").SearchDeliveriesAsync(Search(originItemKey: ItemOf(delivery))));
    }

    [Fact]
    public async Task Search_is_capped_at_200_deliveries()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cited = await DeliveryAsync(seed);
        for (var i = 0; i < FiscalAdjustmentsQueryService.SearchLimit + 5; i++)
            await seed.InvoiceAsync(10m, seed.Contract45, NfeStatus.Authorized);

        Assert.Equal(200, FiscalAdjustmentsQueryService.SearchLimit);
        var rows = await Query(seed).SearchDeliveriesAsync(Search(originItemKey: ItemOf(cited)));
        Assert.Equal(200, rows.Count);
    }

    [Fact]
    public async Task Ties_on_date_and_number_are_broken_by_key_in_the_list_and_in_the_search()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cited = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceNumber = "TIE");
        var other = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceNumber = "TIE");
        var a = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, 1_000m, 500m, configure: i => i.InvoiceNumber = "ADJ");
        var b = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, 1_000m, 500m, configure: i => i.InvoiceNumber = "ADJ");

        Assert.Equal(new[] { a.Key, b.Key }.Order(), (await Query(seed).ListAsync(NoFilter)).Select(r => r.Key));
        var search = (await Query(seed).SearchDeliveriesAsync(Search(key: a.Key))).Select(r => r.DeliveryItemKey).ToList();
        Assert.Equal(new[] { ItemOf(cited), ItemOf(other) }.Order(), search);
    }

    // ---------------------------------------------------- busca por cliente (parte B, tarefa 11)

    private static FiscalAdjustmentDeliverySearch ByCustomer(string cardCode = FiscalCoverageSeed.Customer, string? itemCode = null,
        bool onlyFinalWithBalance = false) =>
        new(null, null, null, null, null, null, null, cardCode, itemCode, onlyFinalWithBalance);

    private static async Task SetDeliveryAsync(FiscalCoverageSeed seed, SalesInvoice delivery, decimal delivered,
        SalesInvoiceDeliveryStatus status, decimal ticket = 0m)
    {
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = delivered;
        item.TicketDeliveredQuantity = ticket;
        item.DeliveryStatus = status;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Search_by_customer_without_product_offers_any_product_of_that_customer_only()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await DeliveryAsync(seed);
        var b = await DeliveryAsync(seed, seed.Contract46, 5_000m, (_, item) => item.ItemCode = OtherProduct);
        await DeliveryAsync(seed, seed.Contract45, configure: (i, _) => i.CardCode = OtherCustomer);

        var rows = await Query(seed).SearchDeliveriesAsync(ByCustomer());

        Assert.Equal(new[] { ItemOf(a), ItemOf(b) }.Order(), rows.Select(r => r.DeliveryItemKey).Order());
    }

    [Fact]
    public async Task Search_by_customer_and_product_keeps_only_that_product()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await DeliveryAsync(seed);
        var other = await DeliveryAsync(seed, seed.Contract46, 5_000m, (_, item) => item.ItemCode = OtherProduct);

        var rows = await Query(seed).SearchDeliveriesAsync(ByCustomer(itemCode: OtherProduct));

        Assert.Equal([ItemOf(other)], rows.Select(r => r.DeliveryItemKey));
    }

    [Fact]
    public async Task Search_by_customer_and_product_keeps_only_that_product_even_with_same_item_rule_off()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var settings = seed.NewDb();
        (await settings.Context.SapIntegrationSettings.SingleAsync()).CoverageRequireSameItem = false;
        await settings.SaveChangesAsync();
        await DeliveryAsync(seed);
        var other = await DeliveryAsync(seed, seed.Contract46, 5_000m, (_, item) => item.ItemCode = OtherProduct);

        var rows = await Query(seed).SearchDeliveriesAsync(ByCustomer(itemCode: OtherProduct));

        Assert.Equal([ItemOf(other)], rows.Select(r => r.DeliveryItemKey));
    }

    [Fact]
    public async Task Search_key_wins_over_origin_line_and_origin_line_over_customer()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var cited = await DeliveryAsync(seed);
        await DeliveryAsync(seed, seed.Contract46, 5_000m, (_, item) => item.ItemCode = OtherProduct);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, 1_000m, 500m);

        // Com a linha citada, o produto dela manda; o cliente e o produto do pedido são ignorados.
        var byLine = await Query(seed).SearchDeliveriesAsync(
            ByCustomer(OtherCustomer, OtherProduct) with { OriginItemKey = ItemOf(cited) });
        Assert.Equal([ItemOf(cited)], byLine.Select(r => r.DeliveryItemKey));
        var byKey = await Query(seed).SearchDeliveriesAsync(
            ByCustomer(OtherCustomer, OtherProduct) with { Key = complement.Key, OriginItemKey = Guid.NewGuid() });
        Assert.Equal([ItemOf(cited)], byKey.Select(r => r.DeliveryItemKey));
    }

    [Fact]
    public async Task Search_only_final_with_balance_leaves_out_provisional_and_balanced_deliveries()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var balanced = await DeliveryAsync(seed);
        var short1 = await DeliveryAsync(seed, seed.Contract45, 10_000m);
        await SetDeliveryAsync(seed, short1, 9_500m, SalesInvoiceDeliveryStatus.Closed);
        var provisional = await DeliveryAsync(seed, seed.Contract45, 10_000m);
        await SetDeliveryAsync(seed, provisional, 0m, SalesInvoiceDeliveryStatus.Open, ticket: 9_500m);

        var all = await Query(seed).SearchDeliveriesAsync(ByCustomer());
        var onlyFinal = await Query(seed).SearchDeliveriesAsync(ByCustomer(onlyFinalWithBalance: true));

        Assert.Equal(3, all.Count);
        Assert.Contains(all, r => r.DeliveryItemKey == ItemOf(provisional) && r.Assessment == CoverageAssessment.Provisional);
        Assert.Equal([ItemOf(short1)], onlyFinal.Select(r => r.DeliveryItemKey));
        Assert.DoesNotContain(onlyFinal, r => r.DeliveryItemKey == ItemOf(balanced));
    }

    [Fact]
    public async Task Search_only_final_with_balance_leaves_out_a_delivery_already_zeroed_by_an_accounting_adjustment()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        await SetDeliveryAsync(seed, delivery, 9_500m, SalesInvoiceDeliveryStatus.Closed);
        var before = await Query(seed).SearchDeliveriesAsync(ByCustomer(onlyFinalWithBalance: true));
        var row = Assert.Single(before);
        var db = seed.NewDb();
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = null, SalesContractKey = seed.Contract45.Key, DeliveryItemKey = ItemOf(delivery),
            Quantity = row.BalanceQuantity!.Value, Amount = row.BalanceAmount!.Value, Kind = FiscalCoverageKind.AccountingAdjustment,
            Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = User,
        });
        await db.SaveChangesAsync();

        Assert.Empty(await Query(seed).SearchDeliveriesAsync(ByCustomer(onlyFinalWithBalance: true)));
    }

    [Fact]
    public async Task Search_without_any_path_answers_the_new_message()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() => Query(seed).SearchDeliveriesAsync(Search()));
        Assert.Equal("Informe o documento de ajuste, a linha da NF citada ou o cliente.", error.Message);
        Assert.Equal(error.Message,
            (await Assert.ThrowsAsync<DefaultException>(() => Query(seed).SearchDeliveriesAsync(ByCustomer("  ")))).Message);
    }

    // ------------------------------------- OnlyFinalWithBalance em várias páginas (correção 1 da tarefa 11)

    private const string TooManyMessage =
        "Há entregas definitivas demais deste cliente para listar: informe o produto ou o número do contrato para refinar a busca.";

    private static readonly FiscalCoverageSummaryService.DeliverySearchFilter NoSearchFilter = new(null, null, null, null, null);

    /// <summary>Três entregas definitivas SEM saldo (mais recentes) e uma mais antiga COM saldo: a antiga fica na 2ª página (limite 2).</summary>
    private static async Task<SalesInvoice> BalancedThenOldWithBalanceAsync(FiscalCoverageSeed seed)
    {
        for (var i = 0; i < 3; i++)
            await DeliveryAsync(seed, configure: (inv, _) => inv.InvoiceDate = FiscalCoverageSeed.InvoiceDate.AddDays(5));
        var old = await DeliveryAsync(seed, configure: (inv, _) => inv.InvoiceDate = FiscalCoverageSeed.InvoiceDate);
        await SetDeliveryAsync(seed, old, 9_500m, SalesInvoiceDeliveryStatus.Closed);
        return old;
    }

    [Fact]
    public async Task Only_final_with_balance_finds_an_old_delivery_behind_more_than_a_page_of_balanced_ones()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var old = await BalancedThenOldWithBalanceAsync(seed);

        // Limite 2: a antiga está na página 1; a página 2 vazia marca o fim dos dados (sem erro).
        var rows = await Summary(seed).SearchAdjustmentDeliveriesAsync(FiscalCoverageSeed.Customer, null, NoSearchFilter, 2,
            onlyFinalWithBalance: true, maxPages: 3);

        Assert.Equal([ItemOf(old)], rows.Select(r => r.DeliveryItemKey));
    }

    [Fact]
    public async Task Only_final_with_balance_refuses_when_the_page_cap_is_reached_with_fewer_than_the_limit_found()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await BalancedThenOldWithBalanceAsync(seed);

        // 4 linhas, limite 2, 2 páginas: as duas vêm cheias, a leitura para no teto e só 1 (< 2) foi achada: pode haver mais.
        var error = await Assert.ThrowsAsync<DefaultException>(() => Summary(seed).SearchAdjustmentDeliveriesAsync(
            FiscalCoverageSeed.Customer, null, NoSearchFilter, 2, onlyFinalWithBalance: true, maxPages: 2));
        Assert.Equal(TooManyMessage, error.Message);
        // Nenhuma achada e teto de 1 página: também recusa.
        await Assert.ThrowsAsync<DefaultException>(() => Summary(seed).SearchAdjustmentDeliveriesAsync(
            FiscalCoverageSeed.Customer, null, NoSearchFilter, 2, onlyFinalWithBalance: true, maxPages: 1));
    }

    [Fact]
    public async Task Only_final_with_balance_returns_what_it_found_when_the_limit_is_filled_at_the_cap()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        for (var i = 0; i < 4; i++)
        {
            var d = await DeliveryAsync(seed);
            await SetDeliveryAsync(seed, d, 9_500m, SalesInvoiceDeliveryStatus.Closed);
        }

        var rows = await Summary(seed).SearchAdjustmentDeliveriesAsync(FiscalCoverageSeed.Customer, null, NoSearchFilter, 2,
            onlyFinalWithBalance: true, maxPages: 1);

        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public async Task Without_the_balance_filter_the_page_cap_never_refuses()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await BalancedThenOldWithBalanceAsync(seed);

        var rows = await Summary(seed).SearchAdjustmentDeliveriesAsync(FiscalCoverageSeed.Customer, null, NoSearchFilter, 2,
            onlyFinalWithBalance: false, maxPages: 1);

        Assert.Equal(2, rows.Count);
    }
}
