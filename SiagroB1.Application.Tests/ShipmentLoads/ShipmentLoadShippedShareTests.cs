using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §6, "Expedido por NF": o romaneio não aponta NF, então o expedido da carga é repartido entre as NFs normais
/// vivas — cada uma leva no máximo a própria quantidade (menos o que já voltou dela), e o resto do arredondamento vai
/// para a maior.
/// </summary>
public class ShipmentLoadShippedShareTests
{
    private readonly UnitOfWork _db = TestDb.CreateUnitOfWork();
    private readonly ShipmentLoad _load = new()
    {
        Key = Guid.NewGuid(), Code = "CG000001", BranchCode = "01", ItemCode = "SOJA", UnitOfMeasureCode = "KG",
        Status = ShipmentLoadStatus.Invoiced,
    };

    [Fact]
    public async Task Without_shipment_the_share_is_empty()
    {
        await SeedAsync(totalQuantity: 0m);
        await NoteAsync(40_000m);

        Assert.Empty(await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key));
    }

    [Fact]
    public async Task Share_is_proportional_with_rest_on_the_largest()
    {
        await SeedAsync(totalQuantity: 38_000m);
        var a = await NoteAsync(30_000m);
        var b = await NoteAsync(10_000m);

        var share = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.Equal(28_500m, share[a.Key]);
        Assert.Equal(9_500m, share[b.Key]);
    }

    [Fact]
    public async Task Rounding_rest_goes_to_the_largest_note()
    {
        await SeedAsync(totalQuantity: 10_000m);
        var a = await NoteAsync(7_000m);
        var b = await NoteAsync(4_000m);
        var c = await NoteAsync(4_000m);

        var share = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.Equal(10_000m, share.Values.Sum());
        Assert.Equal(4_666.666m, share[a.Key]);
        Assert.Equal(2_666.667m, share[b.Key]);
        Assert.Equal(2_666.667m, share[c.Key]);
    }

    [Fact]
    public async Task Share_never_exceeds_the_note()
    {
        await SeedAsync(totalQuantity: 45_000m);
        var a = await NoteAsync(40_000m);

        var share = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.Equal(40_000m, share[a.Key]);
    }

    /// <summary>Review Focus 2: a NF devolvida inteira e refaturada não leva expedido; a nova leva tudo.</summary>
    [Fact]
    public async Task Share_ignores_a_fully_returned_note()
    {
        await SeedAsync(totalQuantity: 40_000m);
        var returned = await NoteAsync(40_000m, InvoiceStatus.Returned);
        await ReturnAsync(returned, 40_000m);
        var rebilled = await NoteAsync(40_000m);

        var share = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.Equal(40_000m, share[rebilled.Key]);
        Assert.Equal(0m, share.GetValueOrDefault(returned.Key));
    }

    [Fact]
    public async Task Cancelled_notes_and_unconfirmed_returns_do_not_count()
    {
        await SeedAsync(totalQuantity: 30_000m);
        var cancelled = await NoteAsync(40_000m, InvoiceStatus.Cancelled);
        var live = await NoteAsync(40_000m);
        await ReturnAsync(live, 5_000m, InvoiceStatus.Pending);

        var share = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.False(share.ContainsKey(cancelled.Key));
        Assert.Equal(30_000m, share[live.Key]);
    }

    [Fact]
    public async Task Share_after_a_refusal_to_the_warehouse()
    {
        await SeedAsync(totalQuantity: 38_000m);
        var first = await NoteAsync(20_000m);
        var second = await NoteAsync(20_000m);

        var before = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);
        Assert.Equal(19_000m, before[first.Key]);
        Assert.Equal(19_000m, before[second.Key]);

        // A recusa da primeira devolve ao armazém o expedido dela (19.000) e a NF inteira volta.
        first.InvoiceStatus = InvoiceStatus.Returned;
        await ReturnAsync(first, 20_000m);
        _db.Context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "DV1", CardCode = "C0001", ItemCode = "SOJA", UnitOfMeasureCode = "KG", WarehouseCode = "ARM01",
            BranchCode = "01", GrossWeight = 19_000m, NetWeight = 19_000m,
            TransactionType = StorageTransactionType.SalesShipmentReturn,
            TransactionStatus = StorageTransactionsStatus.Confirmed, RefusedFromShipmentLoadKey = _load.Key,
        });
        await _db.SaveChangesAsync();

        var after = await ShipmentLoadShippedShare.CalculateAsync(_db.Context, _load.Key);

        Assert.Equal(19_000m, after[second.Key]);
        Assert.Equal(0m, after.GetValueOrDefault(first.Key));
    }

    private async Task SeedAsync(decimal totalQuantity)
    {
        _load.TotalQuantity = totalQuantity;
        _db.Context.ShipmentLoads.Add(_load);
        await _db.SaveChangesAsync();
    }

    private async Task<SalesInvoice> NoteAsync(decimal quantity, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "01", ShipmentLoadKey = _load.Key,
            InvoiceType = SalesInvoiceType.Normal, InvoiceStatus = status,
        };
        invoice.AddItem(new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = quantity });
        _db.Context.SalesInvoices.Add(invoice);
        await _db.SaveChangesAsync();
        return invoice;
    }

    private async Task ReturnAsync(SalesInvoice origin, decimal quantity, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "01", ShipmentLoadKey = _load.Key,
            InvoiceType = SalesInvoiceType.Return, InvoiceStatus = status, SalesInvoiceOriginKey = origin.Key,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = quantity,
            SalesInvoiceItemOriginKey = origin.Items.Single().Key,
        });
        _db.Context.SalesInvoices.Add(invoice);
        await _db.SaveChangesAsync();
    }
}
