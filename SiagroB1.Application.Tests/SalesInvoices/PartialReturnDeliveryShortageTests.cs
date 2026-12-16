using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Tests.PurchaseDischarges;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Reports.Helpers;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Devolução parcial + conferência da entrega. A devolução já tira o que voltou do contrato (linha negativa no ledger);
/// a quebra da conferência não pode tirar o mesmo peso de novo. A ORDEM importa: só o que voltou ANTES da conferência
/// está fora do "Entregue" digitado.
/// </summary>
public class PartialReturnDeliveryShortageTests
{
    private readonly PurchaseDischargeTestContext _ctx = new();
    private SalesContract _contract = null!;
    private SalesShipmentRelease _release = null!;
    private PurchaseContract _purchase = null!;

    private SalesInvoicesItemsUpdateService Service() => new(
        _ctx.Db,
        new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
        new ShipmentLoadsClosureHookService(_ctx.Db.Context, new ShipmentLoadsChangeLogService(_ctx.Db.Context)),
        TaxTestServices.InactiveApply(_ctx.Db),
        TaxTestServices.InactiveFiscalComplement(_ctx.Db),
        _ctx.Sync(),
        new TestLogger<SalesInvoicesUpdateService>());

    private async Task SeedAsync()
    {
        await _ctx.SeedLoadAndInvoiceAsync(40_000m);
        _purchase = await _ctx.SeedContractAsync(total: 100_000m);
        await _ctx.SeedExpeditionAsync(_purchase, 40_000m);

        _contract = SalesContractsAllocationTestSupport.NewContract(100_000m);
        _release = SalesContractsAllocationTestSupport.NewRelease(_contract.Key, 100_000m);
        var line = SalesContractsAllocationTestSupport.NewAllocation(
            _contract.Key, _ctx.Item.Key!.Value, 40_000m, _release.Key);
        line.OwnsDeliveryDifference = true;
        _ctx.Db.Context.AddRange(_contract, _release, line);
        await _ctx.Db.Context.SaveChangesAsync();
    }

    /// <summary>O que a confirmação da devolução grava: linha negativa no ledger e a quantidade devolvida da origem.</summary>
    private async Task<SalesInvoice> ReturnAsync(decimal quantity)
    {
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
        return invoice;
    }

    private async Task ConferAsync(
        decimal delivered, decimal loss = 0m, SalesInvoiceDeliveryStatus status = SalesInvoiceDeliveryStatus.Closed)
    {
        var tracked = await _ctx.Db.Context.SalesInvoicesItems.SingleAsync(x => x.Key == _ctx.Item.Key);
        tracked.DeliveredQuantity = delivered;
        tracked.QuantityLoss = loss;
        tracked.DeliveryStatus = status;
        await Service().ExecuteAsync(_ctx.Item.Key!.Value, tracked, "tester");
    }

    /// <summary>Contrato e liberação pela projeção que o banco usa; os dois eixos nunca divergem.</summary>
    private async Task AssertConsumedAsync(decimal expected)
    {
        Assert.Equal(expected, await SalesContractsRecalculateBalanceService
            .CalculateAllocatedAsync(_ctx.Db.Context, _contract.Key));
        Assert.Equal(expected, await SalesShipmentReleasesRecalculateShippedService
            .CalculateShippedAsync(_ctx.Db.Context, _release.Key, null));
    }

    [Fact]
    public async Task Return_before_the_conference_is_not_discounted_twice()
    {
        await SeedAsync();
        await ReturnAsync(12_000m);

        await ConferAsync(28_000m);

        await AssertConsumedAsync(28_000m);
        Assert.Equal(28_000m, (await SalesContractsAllocationTestSupport.ContractAsync(_ctx.Db, _contract.Key)).AllocatedVolume);
        Assert.Equal(28_000m, (await SalesContractsAllocationTestSupport.ReleaseAsync(_ctx.Db, _release.Key)).ShippedQuantity);
    }

    [Fact]
    public async Task Supplier_is_not_charged_for_the_returned_weight()
    {
        await SeedAsync();
        await ReturnAsync(12_000m);

        await ConferAsync(27_900m);

        var discharge = Assert.Single(await _ctx.DischargesAsync());
        Assert.Equal(100m, discharge.NetWeight);
    }

    [Fact]
    public async Task Return_after_the_conference_keeps_the_assessed_shortage()
    {
        await SeedAsync();
        await ConferAsync(37_900m);

        await ReturnAsync(5_000m);

        await AssertConsumedAsync(32_900m);
    }

    [Fact]
    public async Task Changing_only_the_discount_keeps_the_delivered_weight_meaning()
    {
        await SeedAsync();
        await ConferAsync(37_900m);
        await ReturnAsync(5_000m);

        await ConferAsync(37_900m, loss: 100m);

        await AssertConsumedAsync(32_800m);
    }

    [Fact]
    public async Task Reopening_and_closing_again_reads_the_return_already_made()
    {
        await SeedAsync();
        await ReturnAsync(12_000m);
        await ConferAsync(28_000m, status: SalesInvoiceDeliveryStatus.Open);

        await ConferAsync(28_000m);

        await AssertConsumedAsync(28_000m);
    }

    [Fact]
    public async Task Row_conferred_before_the_fix_is_repaired_by_reopening_and_closing()
    {
        await SeedAsync();
        await ConferAsync(28_000m);
        await ReturnAsync(12_000m); // sem fotografia do devolvido: é como a linha antiga está no banco
        await AssertConsumedAsync(16_000m);

        await ConferAsync(28_000m, status: SalesInvoiceDeliveryStatus.Open);
        await ConferAsync(28_000m);

        await AssertConsumedAsync(28_000m);
    }

    [Fact]
    public async Task Cancelling_the_return_gives_the_weight_back_to_the_customer()
    {
        await SeedAsync();
        var back = await ReturnAsync(12_000m);
        await ConferAsync(28_000m);

        back.InvoiceStatus = InvoiceStatus.Cancelled;
        _ctx.Db.Context.SalesContractsAllocations.RemoveRange(
            await _ctx.Db.Context.SalesContractsAllocations.Where(a => a.SalesInvoiceItemKey == back.Items.First().Key).ToListAsync());
        await SalesInvoicesRecalculateReturnedService.RecalculateAsync(_ctx.Db.Context, _ctx.Invoice.Key);
        await _ctx.Db.Context.SaveChangesAsync();

        await AssertConsumedAsync(40_000m);
    }

    [Fact]
    public async Task Client_cannot_write_the_snapshot()
    {
        await SeedAsync();
        var tracked = await _ctx.Db.Context.SalesInvoicesItems.SingleAsync(x => x.Key == _ctx.Item.Key);
        tracked.ReturnedQuantityAtDelivery = 5_000m;

        await ConferAsync(40_000m);

        Assert.Equal(0m, (await _ctx.Db.Context.SalesInvoicesItems.AsNoTracking()
            .SingleAsync(x => x.Key == _ctx.Item.Key)).ReturnedQuantityAtDelivery);
    }

    [Fact]
    public async Task Reports_and_customer_return_list_use_the_same_shortage()
    {
        await SeedAsync();
        await ReturnAsync(12_000m);
        await ConferAsync(27_900m);

        var shortage = await ContractPositionData.SalesShortageQuery(
            _ctx.Db.Context, _ctx.Db.Context.SalesContracts.Where(c => c.Key == _contract.Key).Select(c => c.Key)).SingleAsync();
        var origin = Assert.Single(
            await new PurchaseInvoicesGetOriginItemsService(_ctx.Db).QueryByCardCode("C0001").ToListAsync(),
            x => x.SalesInvoiceItemKey == _ctx.Item.Key);

        Assert.Equal(100m, shortage.Sum);
        Assert.Equal(100m, origin.AssessedShortage);
    }
}
