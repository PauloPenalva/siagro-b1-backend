using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.4 / §9.3: o resumo mostra complemento (+) e devolução fiscal (−) como documentos fiscais (nunca como
/// entrega) e expõe, por linha do documento de ajuste, quanto ainda falta ratear (a mesma conta do rateio).
/// </summary>
public class FiscalAdjustmentSummaryTests
{
    private const string User = "maria";

    private static IConfiguration Erp() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build();

    private static FiscalAdjustmentLinksService Links(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageSummaryService Summary(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), new FakeUserPermissions());
    }

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    /// <summary>Entrega de 10.000 kg a R$ 2,00 (NF R$ 20.000), autorizada e já conferida (apurada).</summary>
    private static async Task<SalesInvoice> ClosedDeliveryAsync(FiscalCoverageSeed seed)
    {
        var delivery = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(delivery));
        item.DeliveredQuantity = 10_000m;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
        return delivery;
    }

    private static async Task<SalesInvoice> AdjustmentAsync(FiscalCoverageSeed seed, SalesInvoiceType type, SalesInvoice origin,
        decimal amount, decimal kg, bool valueOnly, bool withLoad = false, NfeStatus nfeStatus = NfeStatus.Authorized)
    {
        var invoice = seed.NewInvoice(type, kg, nfeStatus);
        invoice.SalesInvoiceOriginKey = origin.Key;
        if (withLoad)
            invoice.ShipmentLoadKey = seed.Load.Key;
        var item = FiscalCoverageSeed.NewLine(valueOnly ? 1m : kg, valueOnly ? amount : amount / kg, seed.Contract45);
        item.SalesContractKey = null;
        item.ValueOnly = valueOnly;
        invoice.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static Task AllocateAsync(FiscalCoverageSeed seed, SalesInvoice adjustment, SalesInvoice delivery, decimal kg, decimal amount) =>
        Links(seed).AddAsync(adjustment.Key, [new FiscalAdjustmentAllocation(ItemOf(delivery), seed.Contract45.Key, kg, amount)], User);

    [Fact]
    public async Task ForInvoice_of_complement_lists_linked_deliveries_and_remaining()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 10_000m, valueOnly: false);
        await AllocateAsync(seed, complement, delivery, 4_000m, 4_000m);

        var summary = await Summary(seed).ForInvoiceAsync(complement.Key);

        Assert.True(summary.IsAdjustment);
        Assert.Equal("Complement", summary.AdjustmentKind);
        var line = Assert.Single(summary.LineBalances);
        Assert.Equal(10_000m, line.LineQuantity);
        Assert.Equal(4_000m, line.LinkedQuantity);
        Assert.Equal(6_000m, line.RemainingQuantity);
        Assert.Equal(6_000m, line.RemainingAmount);
        Assert.False(line.ValueOnly);
        // Só a entrega vinculada; o documento de ajuste não entra como entrega.
        var shown = Assert.Single(summary.Deliveries);
        Assert.Equal(ItemOf(delivery), shown.DeliveryItemKey);
        Assert.Equal(4_000m, shown.AdjustmentQuantity);
    }

    [Fact]
    public async Task Value_only_has_zero_kg_everywhere()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 10_000m, 0m, valueOnly: true, withLoad: true);
        await AllocateAsync(seed, complement, delivery, 0m, 4_000m);

        var invoice = await Summary(seed).ForInvoiceAsync(complement.Key);
        var line = Assert.Single(invoice.LineBalances);
        Assert.True(line.ValueOnly);
        Assert.Equal(0m, line.LineQuantity);
        Assert.Equal(0m, line.LinkedQuantity);
        Assert.Equal(0m, line.RemainingQuantity);
        Assert.Equal(6_000m, line.RemainingAmount);

        var load = await Summary(seed).ForLoadAsync(seed.Load.Key);
        Assert.Equal(10_000m, load.InvoicedQuantity); // nenhum 1 kg do ajuste
        Assert.Equal(10_000m, load.FiscalQuantity);
        Assert.Equal(24_000m, load.FiscalAmount);
        Assert.Equal(0m, load.AdjustmentQuantity);
        Assert.Equal(4_000m, load.AdjustmentAmount);
    }

    [Fact]
    public async Task Fiscal_return_shows_positive_remaining_and_negative_fiscal()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, delivery, 2_000m, 1_000m, valueOnly: false);
        await AllocateAsync(seed, fiscalReturn, delivery, 400m, 800m);

        var summary = await Summary(seed).ForInvoiceAsync(fiscalReturn.Key);

        Assert.Equal("FiscalReturn", summary.AdjustmentKind);
        var line = Assert.Single(summary.LineBalances);
        Assert.Equal(-1_000m, line.LineQuantity);
        Assert.Equal(-400m, line.LinkedQuantity);
        Assert.Equal(-800m, line.LinkedAmount);
        Assert.Equal(600m, line.RemainingQuantity);
        Assert.Equal(1_200m, line.RemainingAmount);
        var shown = Assert.Single(summary.Deliveries);
        Assert.Equal(9_600m, shown.FiscalQuantity);
        Assert.Equal(19_200m, shown.FiscalAmount);
        Assert.Equal(-400m, shown.AdjustmentQuantity);
    }

    [Fact]
    public async Task ForLoad_fiscal_includes_complement_and_fiscal_return()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true, withLoad: true);
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, delivery, 2_000m, 1_000m, valueOnly: false, withLoad: true);
        await AllocateAsync(seed, complement, delivery, 0m, 1_000m);
        await AllocateAsync(seed, fiscalReturn, delivery, 300m, 600m);

        var load = await Summary(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(9_700m, load.FiscalQuantity);
        Assert.Equal(20_000m + 1_000m - 600m, load.FiscalAmount);
        Assert.Equal(10_000m, load.InvoicedQuantity);
        Assert.Equal(20_000m, load.InvoicedAmount);
        Assert.Equal(-300m, load.AdjustmentQuantity);
        Assert.Equal(400m, load.AdjustmentAmount);
        // Os documentos de ajuste da carga não viram entrega.
        var shown = Assert.Single(load.Deliveries);
        Assert.Equal(ItemOf(delivery), shown.DeliveryItemKey);
        Assert.Equal(2, load.Links.Count(l => l.IsAdjustment));
    }

    [Fact]
    public async Task ForContract_same()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true);
        await AllocateAsync(seed, complement, delivery, 0m, 1_000m);

        var contract = await Summary(seed).ForContractAsync(seed.Contract45.Key);

        Assert.Equal(10_000m, contract.InvoicedQuantity);
        Assert.Equal(20_000m, contract.InvoicedAmount);
        Assert.Equal(21_000m, contract.FiscalAmount);
        Assert.Equal(1_000m, contract.AdjustmentAmount);
        Assert.False(contract.IsAdjustment);
        Assert.Null(contract.AdjustmentKind);
        Assert.Single(contract.Deliveries);
    }

    [Fact]
    public async Task Links_show_new_kinds()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true);
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, delivery, 2_000m, 1_000m, valueOnly: false);
        await AllocateAsync(seed, complement, delivery, 0m, 100m);
        await AllocateAsync(seed, fiscalReturn, delivery, 10m, 20m);

        var summary = await Summary(seed).ForContractAsync(seed.Contract45.Key);

        Assert.Contains(summary.Links, l => l.Kind == "Complement" && l.IsAdjustment && l.Amount == 100m);
        Assert.Contains(summary.Links, l => l.Kind == "FiscalReturn" && l.IsAdjustment && l.Quantity == -10m);
        Assert.Contains(summary.Links, l => l.Kind == "Invoice" && !l.IsAdjustment);
    }

    [Fact]
    public async Task Cancelled_adjustment_has_nothing_remaining_and_pending_still_shows_remaining()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        var pending = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true, nfeStatus: NfeStatus.None);
        var dead = await AdjustmentAsync(seed, SalesInvoiceType.Complement, delivery, 1_000m, 0m, valueOnly: true);
        await AllocateAsync(seed, dead, delivery, 0m, 100m);

        var db = seed.NewDb();
        (await db.Context.SalesInvoices.SingleAsync(i => i.Key == dead.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        Assert.Equal(0m, Assert.Single((await Summary(seed).ForInvoiceAsync(dead.Key)).LineBalances).RemainingAmount);
        Assert.Equal(1_000m, Assert.Single((await Summary(seed).ForInvoiceAsync(pending.Key)).LineBalances).RemainingAmount);
    }

    [Fact]
    public async Task Link_without_document_line_does_not_break_the_summary()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(seed);
        // Ajuste contábil da parte B: sem linha de documento.
        seed.Db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = null, SalesContractKey = seed.Contract45.Key, DeliveryItemKey = ItemOf(delivery),
            ShipmentLoadKey = seed.Load.Key, Quantity = 0m, Amount = 50m, Kind = FiscalCoverageKind.AccountingAdjustment,
            Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = User,
        });
        await seed.Db.SaveChangesAsync();

        var load = await Summary(seed).ForLoadAsync(seed.Load.Key);
        var contract = await Summary(seed).ForContractAsync(seed.Contract45.Key);
        var invoice = await Summary(seed).ForInvoiceAsync(delivery.Key);

        Assert.Equal(10_000m, load.FiscalQuantity);
        // Parte B (tarefa 8): o ajuste contábil passou a aparecer na lista de vínculos, ao lado do da NF.
        Assert.Equal(2, load.Links.Count);
        Assert.Equal(2, contract.Links.Count);
        Assert.Single(load.Links, l => l.Kind == "AccountingAdjustment");
        Assert.Single(invoice.LineBalances);
    }

    /// <summary>Devolução do cliente gravada à mão: NF do cliente com número e chave; linha de 10.000 kg e R$ 9.000,00.</summary>
    private static async Task<SalesInvoice> CustomerReturnAsync(FiscalCoverageSeed seed, SalesInvoice origin)
    {
        var invoice = seed.NewInvoice(SalesInvoiceType.FiscalReturn, 10_000m);
        invoice.SalesInvoiceOriginKey = origin.Key;
        invoice.IsNfeReturn = true;
        invoice.TaxDocumentIssuedByThirdParty = true;
        invoice.TaxDocumentNumber = "123456";
        invoice.ChangeAccessKey(new string('1', 44));
        var item = FiscalCoverageSeed.NewLine(10_000m, 0.9m, seed.Contract45);
        item.SalesContractKey = null;
        invoice.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static async Task<FiscalAdjustmentRowDto> ListRowAsync(FiscalCoverageSeed seed, SalesInvoice document)
    {
        var db = seed.NewDb();
        var query = new FiscalAdjustmentsQueryService(db.Context, Erp(),
            new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), new FakeUserPermissions()));
        return Assert.Single(await query.ListAsync(new FiscalAdjustmentListFilter(null, null, null, null, false, null, null)),
            r => r.Key == document.Key);
    }

    [Fact]
    public async Task Customer_return_remaining_is_line_minus_abs_signed_sum()
    {
        // Sinais mistos fechando com a NF: −15.000 + 5.000 = −10.000 kg (a linha toda) → nada a ratear.
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await ClosedDeliveryAsync(seed);
        var b = await seed.InvoiceAsync(10_000m, seed.Contract46, NfeStatus.Authorized);
        var document = await CustomerReturnAsync(seed, a);
        await Links(seed).AddAsync(document.Key,
        [
            new FiscalAdjustmentAllocation(ItemOf(a), seed.Contract45.Key, -15_000m, -13_500m),
            new FiscalAdjustmentAllocation(ItemOf(b), seed.Contract46.Key, 5_000m, 4_500m),
        ], User);

        var summary = await Summary(seed).ForInvoiceAsync(document.Key);

        Assert.True(summary.IssuedByCustomer);
        Assert.Equal("FiscalReturn", summary.AdjustmentKind);
        var line = Assert.Single(summary.LineBalances);
        Assert.Equal((-10_000m, -9_000m), (line.LinkedQuantity, line.LinkedAmount));
        Assert.Equal((0m, 0m), (line.RemainingQuantity, line.RemainingAmount));
        // Somados com o sinal gravado: o negativo reduz o Fiscal da entrega, o positivo aumenta.
        var rowA = Assert.Single(summary.Deliveries, d => d.DeliveryItemKey == ItemOf(a));
        var rowB = Assert.Single(summary.Deliveries, d => d.DeliveryItemKey == ItemOf(b));
        Assert.Equal((-5_000m, 6_500m), (rowA.FiscalQuantity, rowA.FiscalAmount));
        Assert.Equal((15_000m, 25_500m), (rowB.FiscalQuantity, rowB.FiscalAmount));
        var row = await ListRowAsync(seed, document);
        Assert.True(row.IssuedByCustomer);
        Assert.Equal((0m, 0m), (row.RemainingQuantity, row.RemainingAmount));

        // Só −4.000 kg / −R$ 3.600,00: a ratear 6.000 kg / R$ 5.400,00.
        var other = await FiscalCoverageSeed.CreateAsync();
        var delivery = await ClosedDeliveryAsync(other);
        var partial = await CustomerReturnAsync(other, delivery);
        await Links(other).AddAsync(partial.Key, [new FiscalAdjustmentAllocation(ItemOf(delivery), other.Contract45.Key, -4_000m, -3_600m)], User);

        var partialLine = Assert.Single((await Summary(other).ForInvoiceAsync(partial.Key)).LineBalances);
        Assert.Equal((6_000m, 5_400m), (partialLine.RemainingQuantity, partialLine.RemainingAmount));
        var partialRow = await ListRowAsync(other, partial);
        Assert.True(partialRow.IssuedByCustomer);
        Assert.Equal((6_000m, 5_400m), (partialRow.RemainingQuantity, partialRow.RemainingAmount));

        // Devolução fiscal própria e complemento: não são do cliente.
        var own = await AdjustmentAsync(other, SalesInvoiceType.FiscalReturn, delivery, 2_000m, 1_000m, valueOnly: false);
        Assert.False((await Summary(other).ForInvoiceAsync(own.Key)).IssuedByCustomer);
        Assert.False((await ListRowAsync(other, own)).IssuedByCustomer);
    }

    [Fact]
    public async Task Customer_return_with_positive_signed_sum_remaining_is_ceiling_plus_sum()
    {
        // O sistema estornou o −15.000 (entrega cancelada) e sobrou o +5.000 ativo: para fechar com a NF falta ratear
        // −15.000 kg / −R$ 13.500,00, não 5.000.
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await ClosedDeliveryAsync(seed);
        var b = await seed.InvoiceAsync(10_000m, seed.Contract46, NfeStatus.Authorized);
        var document = await CustomerReturnAsync(seed, a);
        await Links(seed).AddAsync(document.Key,
        [
            new FiscalAdjustmentAllocation(ItemOf(a), seed.Contract45.Key, -15_000m, -13_500m),
            new FiscalAdjustmentAllocation(ItemOf(b), seed.Contract46.Key, 5_000m, 4_500m),
        ], User);
        var db = seed.NewDb();
        var negative = await db.Context.FiscalCoverageLinks.SingleAsync(l => l.SalesInvoiceItemKey == ItemOf(document) && l.Quantity < 0m);
        negative.Status = FiscalCoverageStatus.Reversed;
        negative.ReversedAt = DateTime.Now;
        negative.ReversedBy = "system";
        negative.ReversalReason = "Entrega cancelada";
        await db.SaveChangesAsync();

        var line = Assert.Single((await Summary(seed).ForInvoiceAsync(document.Key)).LineBalances);
        Assert.Equal((5_000m, 4_500m), (line.LinkedQuantity, line.LinkedAmount));
        Assert.Equal((15_000m, 13_500m), (line.RemainingQuantity, line.RemainingAmount));
        var row = await ListRowAsync(seed, document);
        Assert.Equal((15_000m, 13_500m), (row.RemainingQuantity, row.RemainingAmount));
    }
}
