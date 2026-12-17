using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.PurchaseDischarges;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226 §7.5: na carga com NF antecipada, a quebra lançada no contrato de compra CIF parte do EXPEDIDO que cabe à NF,
/// não da quantidade da NF. NF de 40.000, 38.000 expedidos (uma Expedição CIF) e 37.900 conferidos: o fornecedor
/// responde por 100, não por 2.100. O contrato de venda continua consumindo o conferido.
/// </summary>
public class SalesInvoicesItemsUpdateAdvanceTests
{
    private readonly PurchaseDischargeTestContext _ctx = new();
    private SalesContract _contract = null!;
    private SalesShipmentRelease _release = null!;
    private Guid _secondLineKey;

    private SalesInvoicesItemsUpdateService Service() => new(
        _ctx.Db,
        new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
        new ShipmentLoadsClosureHookService(_ctx.Db.Context, new ShipmentLoadsChangeLogService(_ctx.Db.Context)),
        TaxTestServices.InactiveApply(_ctx.Db),
        TaxTestServices.InactiveFiscalComplement(_ctx.Db),
        _ctx.Sync(),
        new TestLogger<SalesInvoicesUpdateService>());

    /// <param name="secondLine">Segunda linha da mesma NF (a primeira fica com 40.000 − ela).</param>
    private async Task SeedAsync(bool advance = true, decimal shipped = 38_000m, decimal secondLine = 0m)
    {
        await _ctx.SeedLoadAndInvoiceAsync(40_000m - secondLine);
        var purchase = await _ctx.SeedContractAsync(total: 100_000m);
        await _ctx.SeedExpeditionAsync(purchase, shipped);

        var invoice = await _ctx.Db.Context.SalesInvoices.SingleAsync(i => i.Key == _ctx.Invoice.Key);
        invoice.IsAdvanceBilling = advance;
        var load = await _ctx.Db.Context.ShipmentLoads.SingleAsync(l => l.Key == _ctx.Load.Key);
        load.TotalQuantity = shipped;

        _contract = SalesContractsAllocationTestSupport.NewContract(100_000m);
        _release = SalesContractsAllocationTestSupport.NewRelease(_contract.Key, 100_000m);
        var line = SalesContractsAllocationTestSupport.NewAllocation(
            _contract.Key, _ctx.Item.Key!.Value, 40_000m - secondLine, _release.Key);
        line.OwnsDeliveryDifference = true;
        _ctx.Db.Context.AddRange(_contract, _release, line);

        if (secondLine > 0m)
        {
            _secondLineKey = Guid.NewGuid();
            _ctx.Db.Context.SalesInvoicesItems.Add(new SalesInvoiceItem
            {
                Key = _secondLineKey, SalesInvoiceKey = _ctx.Invoice.Key, ItemCode = "SOJA", UnitOfMeasureCode = "KG",
                Quantity = secondLine,
            });
        }

        await _ctx.Db.Context.SaveChangesAsync();
        _ctx.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>O que a confirmação da devolução grava: linha negativa no ledger e a quantidade devolvida da origem.</summary>
    /// <param name="toWarehouse">O que a recusa ao armazém moveu (romaneio 12 da carga), quando houve.</param>
    private async Task ReturnAsync(decimal quantity, decimal toWarehouse = 0m)
    {
        if (toWarehouse > 0m)
            _ctx.Db.Context.StorageTransactions.Add(new StorageTransaction
            {
                Key = Guid.NewGuid(), Code = "R12", BranchCode = "01", CardCode = "C0001", ItemCode = "SOJA",
                UnitOfMeasureCode = "KG", WarehouseCode = "PORTO", TruckCode = "ABC1D23",
                TransactionType = StorageTransactionType.SalesShipmentReturn,
                TransactionStatus = StorageTransactionsStatus.Confirmed, GrossWeight = toWarehouse, NetWeight = toWarehouse,
                RefusedFromShipmentLoadKey = _ctx.Load.Key,
            });

        var invoice = SalesContractsAllocationTestSupport.NewInvoice(
            type: SalesInvoiceType.Return, originKey: _ctx.Invoice.Key);
        var item = SalesContractsAllocationTestSupport.NewItem(
            invoice, _contract.Key, _release.Key, quantity, originItemKey: _ctx.Item.Key);
        item.DeliveredQuantity = quantity;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        var line = SalesContractsAllocationTestSupport.NewAllocation(
            _contract.Key, item.Key!.Value, -quantity, _release.Key, SalesContractAllocationOrigin.Return);
        line.OwnsDeliveryDifference = true;
        _ctx.Db.Context.AddRange(invoice, line);
        await _ctx.Db.Context.SaveChangesAsync();
        await SalesInvoicesRecalculateReturnedService.RecalculateAsync(_ctx.Db.Context, _ctx.Invoice.Key);
        await _ctx.Db.Context.SaveChangesAsync();
        _ctx.Db.Context.ChangeTracker.Clear();
    }

    private async Task ConferAsync(decimal delivered, Guid? itemKey = null)
    {
        var key = itemKey ?? _ctx.Item.Key!.Value;
        var tracked = await _ctx.Db.Context.SalesInvoicesItems.SingleAsync(x => x.Key == key);
        tracked.DeliveredQuantity = delivered;
        tracked.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await Service().ExecuteAsync(key, tracked, "tester");
    }

    private async Task<(StorageTransactionType Type, decimal Weight)> DischargeAsync()
    {
        var discharge = Assert.Single(await _ctx.DischargesAsync());
        return (discharge.TransactionType, discharge.NetWeight);
    }

    [Fact]
    public async Task Purchase_loss_uses_the_shipped_quantity()
    {
        await SeedAsync();

        await ConferAsync(37_900m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 100m), await DischargeAsync());
    }

    [Fact]
    public async Task Purchase_loss_without_advance_note_is_unchanged()
    {
        await SeedAsync(advance: false);

        await ConferAsync(37_900m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 2_100m), await DischargeAsync());
    }

    [Fact]
    public async Task Closed_delivery_still_takes_2100_from_the_contract()
    {
        await SeedAsync();

        await ConferAsync(37_900m);

        Assert.Equal(37_900m, await SalesContractsRecalculateBalanceService.CalculateAllocatedAsync(_ctx.Db.Context, _contract.Key));
        Assert.Equal(37_900m, await SalesShipmentReleasesRecalculateShippedService.CalculateShippedAsync(_ctx.Db.Context, _release.Key, null));
    }

    /// <summary>Entregue acima do expedido é sobra do fornecedor: 38.050 conferidos sobre 38.000 expedidos = +50.</summary>
    [Fact]
    public async Task Delivery_above_the_shipped_share_is_a_gain()
    {
        await SeedAsync();

        await ConferAsync(38_050m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeGain, 50m), await DischargeAsync());
    }

    /// <summary>Entregue entre o expedido e a NF: sobra sobre o expedido, nunca quebra sobre a NF.</summary>
    [Fact]
    public async Task Delivery_between_shipped_and_the_note_is_a_gain_over_the_shipped()
    {
        await SeedAsync(shipped: 37_900m);

        await ConferAsync(37_920m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeGain, 20m), await DischargeAsync());
    }

    /// <summary>Duas linhas na NF (30.000 + 10.000): o expedido da NF se reparte por elas, 28.500 para a primeira.</summary>
    [Fact]
    public async Task Shipped_share_is_split_among_the_lines_of_the_note()
    {
        await SeedAsync(secondLine: 10_000m);

        await ConferAsync(28_400m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 100m), await DischargeAsync());
    }

    /// <summary>A devolução parcial antes da conferência já saiu da base (correção da devolução parcial, mantida).</summary>
    [Fact]
    public async Task Partial_return_before_the_conference_is_not_charged_again()
    {
        await SeedAsync();
        await ReturnAsync(12_000m);

        await ConferAsync(27_900m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 100m), await DischargeAsync());
        Assert.Equal(27_900m, await SalesContractsRecalculateBalanceService.CalculateAllocatedAsync(_ctx.Db.Context, _contract.Key));
    }

    /// <summary>
    /// Recusa parcial de 12.000 ao armazém e depois a conferência: a base é o expedido que sobrou para a NF,
    /// 38.000 − 12.000 = 26.000, abaixo dos 28.000 que restam na NF.
    /// </summary>
    [Fact]
    public async Task Partial_refusal_to_warehouse_then_conference_uses_what_is_left_of_the_shipped()
    {
        await SeedAsync();
        await ReturnAsync(12_000m, toWarehouse: 12_000m);

        await ConferAsync(25_900m);

        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 100m), await DischargeAsync());
    }

    /// <summary>
    /// NF de duas linhas (20.000 + 20.000), recusa parcial de 10.000 da primeira ao armazém. O expedido da NF
    /// (38.000 − 10.000 = 28.000) se reparte pelo que resta em cada linha (10.000 e 20.000), não pela NF:
    /// 9.333,333 e 18.666,667 (Split). Conferidos 9.500 e 18.500 (os 28.000 que estavam no caminhão): sobra de
    /// 166,667 numa linha e quebra de 166,667 na outra, que se anulam no fornecedor.
    /// </summary>
    [Fact]
    public async Task Shipped_share_follows_what_is_left_on_each_line_after_a_partial_refusal()
    {
        await SeedAsync(secondLine: 20_000m);
        await ReturnAsync(10_000m, toWarehouse: 10_000m);

        await ConferAsync(9_500m);
        await ConferAsync(18_500m, _secondLineKey);

        var discharges = await _ctx.DischargesAsync();
        var first = Assert.Single(discharges, d => d.DischargeSalesInvoiceItemKey == _ctx.Item.Key);
        var second = Assert.Single(discharges, d => d.DischargeSalesInvoiceItemKey == _secondLineKey);
        Assert.Equal((StorageTransactionType.PurchaseDischargeGain, 166.667m), (first.TransactionType, first.NetWeight));
        Assert.Equal((StorageTransactionType.PurchaseDischargeLoss, 166.667m), (second.TransactionType, second.NetWeight));
    }
}
