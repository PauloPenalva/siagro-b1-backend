using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226: a nota AVULSA (sem romaneio) que consome ou restaura saldo do contrato pela natureza de operação grava
/// alocação <see cref="SalesContractAllocationOrigin.FiscalAdjustment"/>, mas não é entrega: não gera vínculo automático
/// e fica fora do Real, das linhas de entrega e da contagem sem apuração. O projeto 2 define o que ela cobre; até lá o
/// vínculo dela é só à mão.
/// </summary>
public class FiscalCoverageFiscalAdjustmentTests
{
    private const string User = "maria";

    private static UsageService Usages(UnitOfWork db) => new(db, NullLogger<UsageService>.Instance);

    private static SalesInvoicesConfirmService Confirm(UnitOfWork db) =>
        new(db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesInvoicesUsageGuardService(Usages(db)),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>());

    /// <summary>Nota avulsa de <paramref name="kg"/> kg no CV000045, confirmada pelo serviço real, com a natureza do efeito.</summary>
    private static async Task<SalesInvoice> StandaloneAsync(FiscalCoverageSeed seed, ContractBalanceEffect effect, decimal kg)
    {
        var usage = await Usages(seed.Db).CreateAsync(new UsageModel
        {
            Name = "Ajuste fiscal", CfopOutgoingInState = "5949", CfopOutgoingOutState = "6949",
            ContractBalanceEffect = effect, RequiresContract = true, RequiresQuantity = false,
        });

        var invoice = seed.NewInvoice(SalesInvoiceType.Normal, kg, NfeStatus.Authorized);
        invoice.InvoiceStatus = InvoiceStatus.Pending;
        var item = FiscalCoverageSeed.NewLine(kg, seed.Contract45.Price, seed.Contract45);
        item.UsageCode = usage.Code;
        invoice.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();

        await Confirm(seed.NewDb()).ExecuteAsync(invoice.Key, User);
        return invoice;
    }

    [Theory]
    [InlineData(ContractBalanceEffect.Consume)]
    [InlineData(ContractBalanceEffect.Restore)]
    public async Task Confirming_a_standalone_note_creates_no_link(ContractBalanceEffect effect)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);

        var standalone = await StandaloneAsync(seed, effect, 1_000m);

        var itemKey = standalone.Items.Single().Key;
        var allocation = Assert.Single(await seed.NewDb().Context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.SalesInvoiceItemKey == itemKey).ToListAsync());
        Assert.Equal(SalesContractAllocationOrigin.FiscalAdjustment, allocation.Origin);
        var links = await seed.LinksAsync();
        Assert.DoesNotContain(links, l => l.SalesInvoiceItemKey == itemKey || l.DeliveryItemKey == itemKey);
        Assert.Single(links);
    }

    [Theory]
    [InlineData(ContractBalanceEffect.Consume, 1_000)]
    [InlineData(ContractBalanceEffect.Restore, -1_000)]
    public async Task Contract_with_an_adjustment_shows_the_delivery_alone(ContractBalanceEffect effect, int adjustment)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == delivery.Items.Single().Key);
        item.DeliveredQuantity = 39_000m;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
        await StandaloneAsync(seed, effect, 1_000m);

        var context = seed.NewDb().Context;
        var s = await new FiscalCoverageSummaryService(context, new SalesContractsFixedVolumeService(context),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build(),
                new FakeUserPermissions())
            .ForContractAsync(seed.Contract45.Key);

        var row = Assert.Single(s.Deliveries);
        Assert.Equal(delivery.Key, row.SalesInvoiceKey);
        Assert.Equal((decimal?)39_000m, s.RealQuantity);
        Assert.Equal(await SalesContractsRecalculateBalanceService.CalculateAllocatedAsync(seed.NewDb().Context, seed.Contract45.Key) - adjustment,
            s.RealQuantity);
        Assert.Equal((0, false), (s.UnassessedCount, s.HasOlderDeliveries));
        Assert.Equal(40_000m, s.InvoicedQuantity);
    }
}
