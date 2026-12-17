using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §6: Real, Fiscal e Saldo calculados na leitura, por carga, contrato e documento. Cenário da
/// <see cref="FiscalCoverageSeed"/> (SAPB1, cobertura ligada desde 01/12/2026, CV000045 a 2,00 e CV000046 a 2,10).
/// </summary>
public class FiscalCoverageSummaryServiceTests
{
    private const string User = "maria";

    private static IConfiguration Erp(string erp) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp }).Build();

    private static FiscalCoverageSummaryService Service(FiscalCoverageSeed seed, string erp = "SAPB1", IUserPermissions? permissions = null)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(erp),
            permissions ?? new FakeUserPermissions());
    }

    /// <summary>Altera a linha única do documento num contexto novo (ticket, conferência, devolvido).</summary>
    private static async Task ItemAsync(FiscalCoverageSeed seed, SalesInvoice invoice, Action<SalesInvoiceItem> change)
    {
        var db = seed.NewDb();
        var key = invoice.Items.Single().Key;
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == key);
        change(item);
        await db.SaveChangesAsync();
    }

    private static Task CloseAsync(FiscalCoverageSeed seed, SalesInvoice invoice, decimal delivered) =>
        ItemAsync(seed, invoice, i =>
        {
            i.DeliveredQuantity = delivered;
            i.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        });

    private static Task TicketAsync(FiscalCoverageSeed seed, SalesInvoice invoice, decimal discharged) =>
        ItemAsync(seed, invoice, i => i.TicketDeliveredQuantity = discharged);

    private static async Task LoadAsync(FiscalCoverageSeed seed, decimal shipped, decimal excess)
    {
        var db = seed.NewDb();
        var load = await db.Context.ShipmentLoads.SingleAsync(l => l.Key == seed.Load.Key);
        load.TotalQuantity = shipped;
        load.InvoiceExcessQuantity = excess;
        await db.SaveChangesAsync();
    }

    private static async Task SettingsAsync(FiscalCoverageSeed seed, Action<SapIntegrationSettings> change)
    {
        var db = seed.NewDb();
        change(await db.Context.SapIntegrationSettings.SingleAsync());
        await db.SaveChangesAsync();
    }

    /// <summary>Gravação sem o interceptor: simula o que a sincronização não viu (escrita direta, concorrência).</summary>
    private static async Task RawAsync(FiscalCoverageSeed seed, Func<SiagroB1.Infra.Context.AppDbContext, Task> change)
    {
        var db = TestDb.CreateUnitOfWork(seed.DatabaseName);
        await change(db.Context);
        await db.Context.SaveChangesAsync();
    }

    private static Task MoveAsync(FiscalCoverageSeed seed, SalesInvoice invoice, SalesContract from, SalesContract to, decimal volume)
    {
        var db = seed.NewDb();
        return new SalesContractsReallocationCreateService(db, new SalesShipmentReleaseMovementGuardService(db.Context))
            .ExecuteWithTransactionAsync(invoice.Items.Single().Key!.Value, from.Key, to.Key, null, volume, User);
    }

    /// <summary>O exemplo do desenho: NF 40.000 a 2,00, expedido 38.000, ticket 37.920, conferido 37.900.</summary>
    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice Invoice)> ExampleAsync(bool close = true)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await LoadAsync(seed, 38_000m, 2_000m);
        await TicketAsync(seed, invoice, 37_920m);
        if (close) await CloseAsync(seed, invoice, 37_900m);
        return (seed, invoice);
    }

    [Fact]
    public async Task Example_of_the_design()
    {
        var (seed, invoice) = await ExampleAsync();

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.True(s.Enabled);
        Assert.Equal(FiscalCoverageSeed.StartDate, s.StartDate);
        Assert.False(s.HasOlderDeliveries);
        Assert.Equal(CoverageAssessment.Final, s.Assessment);
        Assert.Equal((40_000m, 80_000.00m, 1, 0), (s.InvoicedQuantity, s.InvoicedAmount, s.AuthorizedCount, s.PendingCount));
        Assert.Equal((38_000m, (decimal?)37_920m, (decimal?)37_900m), (s.ShippedQuantity, s.DischargedQuantity, s.CheckedQuantity));
        Assert.Equal(((decimal?)37_900m, (decimal?)75_800.00m), (s.RealQuantity, s.RealAmount));
        Assert.Equal((40_000m, 80_000.00m), (s.FiscalQuantity, s.FiscalAmount));
        Assert.Equal(((decimal?)-2_100m, (decimal?)-4_200.00m), (s.BalanceQuantity, s.BalanceAmount));
        Assert.Equal(2_000m, s.InvoiceExcessQuantity);
        Assert.False(s.MissingPrice);
        Assert.False(s.WithinTolerance);
        Assert.Equal((0, 0m, 0m), (s.UnassessedCount, s.UnassessedQuantity, s.UnassessedAmount));

        var link = Assert.Single(s.Links);
        Assert.Equal(invoice.Key, link.SalesInvoiceKey);
        Assert.Equal(invoice.InvoiceNumber, link.InvoiceNumber);
        Assert.Equal(("CV000045", "CG000001"), (link.ContractCode, link.LoadCode));
        Assert.Equal(("Invoice", "System", "Active", "Authorized"), (link.Kind, link.Origin, link.Status, link.NfeStatus));
        Assert.Equal((40_000m, 80_000.00m), (link.Quantity, link.Amount));

        var delivery = Assert.Single(s.Deliveries);
        Assert.Equal((invoice.Items.Single().Key!.Value, invoice.Key, seed.Contract45.Key, (Guid?)seed.Load.Key),
            (delivery.DeliveryItemKey, delivery.SalesInvoiceKey, delivery.SalesContractKey, delivery.ShipmentLoadKey));
        Assert.Equal(("CV000045", "CG000001", CoverageAssessment.Final), (delivery.ContractCode, delivery.LoadCode, delivery.Assessment));
        Assert.Equal(((decimal?)37_900m, (decimal?)75_800.00m, 40_000m, 80_000.00m, (decimal?)-2_100m, (decimal?)-4_200.00m),
            (delivery.RealQuantity, delivery.RealAmount, delivery.FiscalQuantity, delivery.FiscalAmount,
                delivery.BalanceQuantity, delivery.BalanceAmount));
    }

    [Fact]
    public async Task Ticket_only_is_provisional()
    {
        var (seed, _) = await ExampleAsync(close: false);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(CoverageAssessment.Provisional, s.Assessment);
        Assert.Null(s.CheckedQuantity);
        Assert.Equal(((decimal?)37_920m, (decimal?)75_840.00m), (s.RealQuantity, s.RealAmount));
        Assert.Equal(((decimal?)-2_080m, (decimal?)-4_160.00m), (s.BalanceQuantity, s.BalanceAmount));
        Assert.Equal(CoverageAssessment.Provisional, Assert.Single(s.Deliveries).Assessment);
    }

    [Fact]
    public async Task Closed_delivery_replaces_the_ticket()
    {
        var (seed, _) = await ExampleAsync();

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(CoverageAssessment.Final, s.Assessment);
        Assert.Equal((decimal?)37_900m, s.RealQuantity);
        Assert.Equal((decimal?)37_920m, s.DischargedQuantity);
    }

    [Fact]
    public async Task Without_ticket_nor_check_shows_only_invoiced_and_shipped()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await LoadAsync(seed, 38_000m, 2_000m);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(CoverageAssessment.None, s.Assessment);
        Assert.Equal((40_000m, 38_000m), (s.InvoicedQuantity, s.ShippedQuantity));
        Assert.Null(s.DischargedQuantity);
        Assert.Null(s.RealQuantity);
        Assert.Null(s.BalanceQuantity);
        Assert.Equal((0m, 0m), (s.FiscalQuantity, s.FiscalAmount));
        Assert.Equal((1, 40_000m, 80_000.00m), (s.UnassessedCount, s.UnassessedQuantity, s.UnassessedAmount));
        Assert.True(s.WithinTolerance);
        var delivery = Assert.Single(s.Deliveries);
        Assert.Equal(CoverageAssessment.None, delivery.Assessment);
        Assert.Null(delivery.RealQuantity);
        Assert.Null(delivery.BalanceQuantity);
    }

    [Fact]
    public async Task Unassessed_delivery_stays_out_of_both_sides()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoices = new List<SalesInvoice>();
        for (var i = 0; i < 10; i++)
            invoices.Add(await seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized));
        foreach (var invoice in invoices.Take(3))
            await CloseAsync(seed, invoice, 1_000m);

        var s = await Service(seed).ForContractAsync(seed.Contract45.Key);

        Assert.Equal(CoverageAssessment.Final, s.Assessment);
        Assert.Equal((10_000m, 20_000.00m, 10), (s.InvoicedQuantity, s.InvoicedAmount, s.AuthorizedCount));
        Assert.Equal(((decimal?)3_000m, 3_000m), (s.RealQuantity, s.FiscalQuantity));
        Assert.Equal(((decimal?)0m, (decimal?)0m), (s.BalanceQuantity, s.BalanceAmount));
        Assert.Equal((7, 7_000m, 14_000.00m), (s.UnassessedCount, s.UnassessedQuantity, s.UnassessedAmount));
        Assert.Equal(10, s.Deliveries.Count);
        Assert.Equal(0m, s.ShippedQuantity);
    }

    [Fact]
    public async Task Pending_note_does_not_count_as_fiscal()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        await CloseAsync(seed, invoice, 40_000m);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal((40_000m, 0, 1), (s.InvoicedQuantity, s.AuthorizedCount, s.PendingCount));
        Assert.Equal((0m, 0m), (s.FiscalQuantity, s.FiscalAmount));
        Assert.Equal(((decimal?)40_000m, (decimal?)40_000m), (s.RealQuantity, s.BalanceQuantity));
        Assert.Equal("Pending", Assert.Single(s.Links).Status);
    }

    [Fact]
    public async Task Link_of_a_dead_document_does_not_count()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await CloseAsync(seed, invoice, 40_000m);
        // A nota morreu no SAP e o vínculo ainda não foi estornado (a varredura não passou): o documento segue confirmado.
        await RawAsync(seed, async c =>
            (await c.SalesInvoices.SingleAsync(i => i.Key == invoice.Key)).SapNoteCancelledAt = new DateTime(2026, 12, 11));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal((0m, 0, 0), (s.InvoicedQuantity, s.AuthorizedCount, s.PendingCount));
        Assert.Equal((0m, 0m), (s.FiscalQuantity, s.FiscalAmount));
        // A falta de NF é a verdade: o Real continua.
        Assert.Equal(((decimal?)40_000m, (decimal?)40_000m), (s.RealQuantity, s.BalanceQuantity));
    }

    [Fact]
    public async Task Delivery_without_note_counts_in_real_with_fiscal_zero()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45,
            configure: (inv, _) => inv.WithoutTaxDocument = true);
        await CloseAsync(seed, invoice, 40_000m);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Empty(s.Links);
        Assert.Equal(((decimal?)40_000m, 0m, (decimal?)40_000m, (decimal?)80_000.00m),
            (s.RealQuantity, s.FiscalQuantity, s.BalanceQuantity, s.BalanceAmount));
        Assert.Equal(CoverageAssessment.Final, Assert.Single(s.Deliveries).Assessment);
    }

    [Fact]
    public async Task Delivery_before_the_start_is_out_of_everything()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var older = await seed.InvoiceAsync(5_000m, seed.Contract45, NfeStatus.Authorized,
            (inv, _) => inv.InvoiceDate = new DateTime(2026, 11, 20));
        await CloseAsync(seed, older, 5_000m);
        var current = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await CloseAsync(seed, current, 40_000m);
        // Vínculo apontando a entrega antiga (ex.: feito à mão a partir da NF atual).
        await RawAsync(seed, c =>
        {
            c.FiscalCoverageLinks.Add(new FiscalCoverageLink
            {
                SalesInvoiceItemKey = current.Items.Single().Key!.Value, DeliveryItemKey = older.Items.Single().Key!.Value,
                SalesContractKey = seed.Contract45.Key, ShipmentLoadKey = seed.Load.Key, Quantity = 1_000m, Amount = 2_000m,
                Kind = FiscalCoverageKind.Invoice, Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active,
                CreatedAt = DateTime.Now, CreatedBy = User,
            });
            return Task.CompletedTask;
        });

        foreach (var s in new[]
                 {
                     await Service(seed).ForLoadAsync(seed.Load.Key),
                     await Service(seed).ForContractAsync(seed.Contract45.Key),
                 })
        {
            Assert.True(s.HasOlderDeliveries);
            Assert.Equal((decimal?)40_000m, s.RealQuantity);
            Assert.Equal((40_000m, 40_000m), (s.FiscalQuantity, s.InvoicedQuantity));
            var delivery = Assert.Single(s.Deliveries);
            Assert.Equal(current.Key, delivery.SalesInvoiceKey);
            Assert.DoesNotContain(s.Links, l => l.DeliveryItemKey == older.Items.Single().Key);
        }
    }

    [Fact]
    public async Task Moved_delivery_uses_the_price_of_the_new_contract()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 40_000m);
        await CloseAsync(seed, invoice, 40_000m);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(((decimal?)40_000m, (decimal?)84_000.00m), (s.RealQuantity, s.RealAmount));
        Assert.Equal((40_000m, 80_000.00m), (s.FiscalQuantity, s.FiscalAmount));
        Assert.Equal(((decimal?)0m, (decimal?)4_000.00m), (s.BalanceQuantity, s.BalanceAmount));
        var delivery = Assert.Single(s.Deliveries);
        Assert.Equal("CV000046", delivery.ContractCode);
        // Histórico: o vínculo estornado aparece na lista, mas não conta.
        Assert.Contains(s.Links, l => l.Status == "Reversed" && l.ContractCode == "CV000045");
    }

    [Fact]
    public async Task Contract_without_price_or_in_dollar_shows_only_kg()
    {
        foreach (var change in new Action<SalesContract>[]
                 {
                     c => c.StandardCurrency = CurrencyType.Usd,
                     c => { c.Price = 0m; c.Type = ContractType.ToBeDetermined; },
                 })
        {
            var seed = await FiscalCoverageSeed.CreateAsync();
            var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
            await CloseAsync(seed, invoice, 39_000m);
            await RawAsync(seed, async c => change(await c.SalesContracts.SingleAsync(x => x.Key == seed.Contract45.Key)));

            var s = await Service(seed).ForLoadAsync(seed.Load.Key);

            Assert.True(s.MissingPrice);
            Assert.Equal(((decimal?)39_000m, (decimal?)-1_000m), (s.RealQuantity, s.BalanceQuantity));
            Assert.Null(s.RealAmount);
            Assert.Null(s.BalanceAmount);
            Assert.Equal(80_000.00m, s.FiscalAmount);
            var delivery = Assert.Single(s.Deliveries);
            Assert.Null(delivery.RealAmount);
            Assert.Null(delivery.BalanceAmount);
        }
    }

    [Fact]
    public async Task Confirmed_fixations_set_the_price()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        seed.Db.Context.SalesContractsPriceFixations.AddRange(
            new SalesContractPriceFixation
            {
                SalesContractKey = seed.Contract45.Key, FixationVolume = 10_000m, FixationPrice = 2.40m,
                Status = PriceFixationStatus.Confirmed,
            },
            new SalesContractPriceFixation
            {
                SalesContractKey = seed.Contract45.Key, FixationVolume = 30_000m, FixationPrice = 2.00m,
                Status = PriceFixationStatus.InApproval,
            });
        await seed.Db.SaveChangesAsync();
        var db = seed.NewDb();

        var prices = await new SalesContractsFixedVolumeService(db.Context)
            .ConfirmedUnitPricesAsync([seed.Contract45.Key, seed.Contract46.Key, Guid.NewGuid()]);

        Assert.Equal(2.40m, prices[seed.Contract45.Key]);
        Assert.Equal(2.10m, prices[seed.Contract46.Key]);
        Assert.Equal(2, prices.Count);
    }

    [Fact]
    public async Task Partial_return_then_delivery()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.ReturnAsync(invoice, 12_000m, (ret, _) => ret.NfeStatus = NfeStatus.Authorized);
        await ItemAsync(seed, invoice, i =>
        {
            i.ReturnedQuantity = 12_000m;
            i.ReturnedQuantityAtDelivery = 12_000m;
            i.DeliveredQuantity = 28_000m;
            i.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        });

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(((decimal?)28_000m, 28_000m), (s.RealQuantity, s.FiscalQuantity));
        Assert.Equal(((decimal?)0m, (decimal?)0m), (s.BalanceQuantity, s.BalanceAmount));
        Assert.Equal(2, s.Links.Count);
        Assert.Single(s.Deliveries);
    }

    [Fact]
    public async Task Ticket_after_a_partial_return_is_not_discounted_again()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.ReturnAsync(invoice, 12_000m, (ret, _) => ret.NfeStatus = NfeStatus.Authorized);
        await ItemAsync(seed, invoice, i =>
        {
            i.ReturnedQuantity = 12_000m;
            i.TicketDeliveredQuantity = 27_900m;
        });

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(CoverageAssessment.Provisional, s.Assessment);
        Assert.Equal(((decimal?)27_900m, (decimal?)-100m), (s.RealQuantity, s.BalanceQuantity));
    }

    [Fact]
    public async Task Real_matches_the_contract_balance()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await CloseAsync(seed, a, 39_500m);
        var b = await seed.InvoiceAsync(30_000m, seed.Contract45, NfeStatus.Authorized);
        await MoveAsync(seed, b, seed.Contract45, seed.Contract46, 10_000m);
        await CloseAsync(seed, b, 29_000m);
        var c = await seed.InvoiceAsync(20_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.ReturnAsync(c, 5_000m, (ret, _) => ret.NfeStatus = NfeStatus.Authorized);
        await ItemAsync(seed, c, i =>
        {
            i.ReturnedQuantity = 5_000m;
            i.ReturnedQuantityAtDelivery = 5_000m;
            i.DeliveredQuantity = 14_800m;
            i.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        });

        foreach (var contract in new[] { seed.Contract45, seed.Contract46 })
        {
            var s = await Service(seed).ForContractAsync(contract.Key);
            var balance = await SalesContractsRecalculateBalanceService.CalculateAllocatedAsync(seed.NewDb().Context, contract.Key);

            Assert.Equal(balance, s.Deliveries.Sum(d => d.RealQuantity ?? 0m));
            Assert.Equal(balance, s.RealQuantity);
            Assert.All(s.Deliveries, d => Assert.Equal(contract.Key, d.SalesContractKey));
        }

        var load = await Service(seed).ForLoadAsync(seed.Load.Key);
        Assert.Equal(39_500m + 29_000m + 14_800m, load.RealQuantity);
        Assert.Equal(39_500m + 29_000m + 14_800m, load.CheckedQuantity);
    }

    [Fact]
    public async Task Difference_within_tolerance_is_flagged()
    {
        var (seed, _) = await ExampleAsync();
        await SettingsAsync(seed, s =>
        {
            s.CoverageToleranceQuantity = 2_100m;
            s.CoverageToleranceAmount = 4_200m;
        });

        Assert.True((await Service(seed).ForLoadAsync(seed.Load.Key)).WithinTolerance);

        await SettingsAsync(seed, s => s.CoverageToleranceAmount = 4_199.99m);
        Assert.False((await Service(seed).ForLoadAsync(seed.Load.Key)).WithinTolerance);
    }

    [Fact]
    public async Task For_invoice_lists_its_links_and_the_deliveries_they_cover()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var other = await seed.InvoiceAsync(10_000m, seed.Contract45, NfeStatus.Authorized);
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var ret = await seed.ReturnAsync(invoice, 12_000m, (r, _) => r.NfeStatus = NfeStatus.Authorized);
        await LoadAsync(seed, 50_000m, 0m);
        await CloseAsync(seed, other, 10_000m);

        var ofInvoice = await Service(seed).ForInvoiceAsync(invoice.Key);
        var link = Assert.Single(ofInvoice.Links);
        Assert.Equal((invoice.Key, 40_000m), (link.SalesInvoiceKey, link.Quantity));
        var delivery = Assert.Single(ofInvoice.Deliveries);
        Assert.Equal(invoice.Items.Single().Key, delivery.DeliveryItemKey);
        // A entrega inteira, com a devolução que a desfaz.
        Assert.Equal(28_000m, delivery.FiscalQuantity);
        Assert.Equal(50_000m, ofInvoice.ShippedQuantity);

        var ofReturn = await Service(seed).ForInvoiceAsync(ret.Key);
        var returnLink = Assert.Single(ofReturn.Links);
        Assert.Equal(("Return", -12_000m), (returnLink.Kind, returnLink.Quantity));
        Assert.Equal(invoice.Items.Single().Key, Assert.Single(ofReturn.Deliveries).DeliveryItemKey);
    }

    [Fact]
    public async Task Unknown_key_is_not_found()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).ForLoadAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).ForContractAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).ForInvoiceAsync(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("STANDALONE", true)]
    [InlineData("SAPB1", false)]
    public async Task Off_or_standalone_returns_only_disabled(string erp, bool coverageEnabled)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var service = Service(seed, erp, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));

        foreach (var s in new[]
                 {
                     await service.ForLoadAsync(seed.Load.Key),
                     await service.ForContractAsync(seed.Contract45.Key),
                     await service.ForInvoiceAsync(invoice.Key),
                     // Nem procura a chave.
                     await service.ForLoadAsync(Guid.NewGuid()),
                 })
        {
            Assert.False(s.Enabled);
            Assert.Null(s.StartDate);
            Assert.Empty(s.Links);
            Assert.Empty(s.Deliveries);
        }

        var options = await service.OptionsAsync(User);
        Assert.Equal((false, false, (DateTime?)null, false),
            (options.Enabled, options.AdvanceBillingEnabled, options.StartDate, options.CanManage));
    }

    private sealed class AdminRole : IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(false);
        public Task<List<string>> GetAsync(string username) => Task.FromResult(new List<string>());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(roleCode == Roles.Admin);
    }

    [Fact]
    public async Task Options_tell_the_screens_the_flags_and_who_manages()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await SettingsAsync(seed, s => s.AdvanceBillingEnabled = true);

        var plain = await Service(seed).OptionsAsync(User);
        Assert.Equal((true, true, (DateTime?)FiscalCoverageSeed.StartDate, false),
            (plain.Enabled, plain.AdvanceBillingEnabled, plain.StartDate, plain.CanManage));

        Assert.True((await Service(seed, permissions: new FakeUserPermissions(PermissionCodes.FiscalCoverageManage)).OptionsAsync(User)).CanManage);
        Assert.True((await Service(seed, permissions: new AdminRole()).OptionsAsync(User)).CanManage);
    }

    [Fact]
    public async Task Unassessed_delivery_counts_its_pending_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45);

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal((1, 40_000m, 80_000.00m), (s.UnassessedCount, s.UnassessedQuantity, s.UnassessedAmount));
        Assert.Equal((0m, 0m), (s.FiscalQuantity, s.FiscalAmount));
        // A linha continua mostrando só o Fiscal (ativo).
        Assert.Equal(0m, Assert.Single(s.Deliveries).FiscalQuantity);
    }

    [Fact]
    public async Task Missing_kg_factor_warns_and_leaves_the_balance_unknown()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // "Sem NF": a confirmação não passa pela conversão, mas a entrega entra no Real.
        var invoice = await seed.InvoiceAsync(100m, seed.Contract45, configure: (inv, item) =>
        {
            inv.WithoutTaxDocument = true;
            item.UnitOfMeasureCode = FiscalCoverageSeed.BagUnit;
        });
        await ItemAsync(seed, invoice, i =>
        {
            i.TicketDeliveredQuantity = 99m;
            i.DeliveredQuantity = 99m;
            i.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        });

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal("O produto 100001 não tem conversão de SC60 para kg. Cadastre o fator no complemento do produto.", s.UnitWarning);
        Assert.Equal(CoverageAssessment.Final, s.Assessment);
        Assert.Null(s.RealQuantity);
        Assert.Null(s.RealAmount);
        Assert.Null(s.BalanceQuantity);
        Assert.Null(s.DischargedQuantity);
        Assert.Null(s.CheckedQuantity);
        Assert.False(s.WithinTolerance);
        Assert.Null(Assert.Single(s.Deliveries).RealQuantity);

        await seed.AddBagFactorAsync();
        var withFactor = await Service(seed).ForLoadAsync(seed.Load.Key);
        Assert.Null(withFactor.UnitWarning);
        Assert.Equal(((decimal?)5_940m, (decimal?)5_940m, (decimal?)5_940m), (withFactor.RealQuantity, withFactor.DischargedQuantity, withFactor.CheckedQuantity));
    }

    [Fact]
    public async Task Split_delivery_provisional_shortage_falls_only_on_the_owner_contract()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(30_000m, seed.Contract45, NfeStatus.Authorized);
        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);
        await TicketAsync(seed, invoice, 29_000m);
        var itemKey = invoice.Items.Single().Key!.Value;
        var owner = await seed.NewDb().Context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.SalesInvoiceItemKey == itemKey && a.OwnsDeliveryDifference)
            .Select(a => a.SalesContractKey)
            .SingleAsync();
        var nominal = new Dictionary<Guid, decimal> { [seed.Contract45.Key] = 20_000m, [seed.Contract46.Key] = 10_000m };

        var s = await Service(seed).ForLoadAsync(seed.Load.Key);

        Assert.Equal(CoverageAssessment.Provisional, s.Assessment);
        Assert.Equal(2, s.Deliveries.Count);
        foreach (var row in s.Deliveries)
            Assert.Equal(row.SalesContractKey == owner ? nominal[owner] - 1_000m : nominal[row.SalesContractKey], row.RealQuantity);
        Assert.Equal((decimal?)29_000m, s.RealQuantity);
    }
}
