using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §7.1/§7.2: a NF emitida pela carga planejada, antes da expedição — o cliente precisa dela para agendar a
/// descarga no porto antes de o caminhão carregar.
/// </summary>
public class ShipmentLoadAdvanceBillingTests
{
    [Fact]
    public async Task Planned_load_bills_in_advance()
    {
        var s = await AdvanceBillingScenario.CreateAsync();

        var invoice = await s.BillAsync(40_000m);

        await using var read = s.Read();
        var saved = await read.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.True(saved.IsAdvanceBilling);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);

        // Contrato e liberação baixados na emissão, como hoje.
        var allocation = await read.SalesContractsAllocations.AsNoTracking().SingleAsync();
        Assert.Equal(40_000m, allocation.Volume);
        Assert.Equal(s.Release.Key, allocation.SalesShipmentReleaseKey);
        Assert.Equal(40_000m, (await read.SalesShipmentReleases.AsNoTracking().SingleAsync(r => r.Key == s.Release.Key)).ShippedQuantity);

        var load = await read.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadStatus.AdvanceInvoiced, load.Status);
        Assert.Equal(40_000m, load.InvoicedQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        // Sem volume expedido, o saldo da carga nunca aparece negativo (§7.3).
        Assert.Equal(0m, load.AvailableQuantity);

        var link = Assert.Single(await read.FiscalCoverageLinks.AsNoTracking().ToListAsync());
        Assert.Equal(FiscalCoverageStatus.Pending, link.Status);
        Assert.Equal(invoice.Items.Single().Key, link.SalesInvoiceItemKey);
    }

    [Theory]
    [InlineData("chave desligada")]
    [InlineData("cobertura desligada")]
    [InlineData("standalone")]
    [InlineData("sem placa")]
    [InlineData("sem motorista")]
    [InlineData("sem transportadora")]
    [InlineData("liberação não planejada")]
    [InlineData("planejada sem quantidade")]
    [InlineData("acima do planejado")]
    public async Task Refusals(string situation)
    {
        var s = situation switch
        {
            "chave desligada" => await AdvanceBillingScenario.CreateAsync(advanceEnabled: false),
            "cobertura desligada" => await AdvanceBillingScenario.CreateAsync(coverageEnabled: false),
            "standalone" => await AdvanceBillingScenario.CreateAsync(erp: "STANDALONE"),
            "planejada sem quantidade" => await AdvanceBillingScenario.CreateAsync(planned: null),
            _ => await AdvanceBillingScenario.CreateAsync(),
        };

        if (situation == "sem placa") await s.ChangeAsync((_, l) => l.TruckCode = null);
        if (situation == "sem motorista") await s.ChangeAsync((_, l) => { l.TruckDriverCode = null; l.TruckDriverName = null; });
        if (situation == "sem transportadora") await s.ChangeAsync((_, l) => { l.CarrierCardCode = null; l.CarrierName = null; });

        var invoice = situation switch
        {
            "liberação não planejada" => s.Invoice(10_000m, s.OtherRelease.Key),
            "acima do planejado" => s.Invoice(40_001m),
            _ => s.Invoice(10_000m),
        };

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.Billing(s.NewDb()).ExecuteAsync(invoice, "tester"));

        var expected = situation switch
        {
            "chave desligada" or "cobertura desligada" or "standalone" =>
                "A carga CG000001 ainda está apenas planejada. Vincule os romaneios de embarque antes de faturá-la.",
            "sem placa" or "sem motorista" => "Informe placa e motorista na carga CG000001 antes de emitir a NF.",
            "sem transportadora" =>
                "A carga CG000001 está sem transportadora informada. Informe a transportadora da carga antes de faturá-la.",
            "liberação não planejada" => "A liberação escolhida não está em Contratos Planejados da carga CG000001.",
            "planejada sem quantidade" => "Informe a quantidade planejada da liberação antes de emitir a NF.",
            _ => "Quantidade a faturar (40.001,000) maior que o planejado disponível (40.000,000).",
        };
        Assert.Equal(expected, e.Message);

        await using var read = s.Read();
        Assert.Empty(await read.SalesInvoices.AsNoTracking().ToListAsync());
        Assert.Empty(await read.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(ShipmentLoadStatus.Planned, (await read.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Second_advance_note_for_the_rest_is_accepted()
    {
        var s = await AdvanceBillingScenario.CreateAsync();

        await s.BillAsync(25_000m);
        await s.BillAsync(15_000m);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(1m));
        Assert.Equal("Quantidade a faturar (1,000) maior que o planejado disponível (0,000).", e.Message);

        await using var read = s.Read();
        Assert.Equal(2, await read.SalesInvoices.CountAsync(i => i.IsAdvanceBilling));
        var load = await read.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadStatus.AdvanceInvoiced, load.Status);
        Assert.Equal(40_000m, load.InvoicedQuantity);
    }

    [Fact]
    public async Task Advance_note_weights_are_the_billed_quantity()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var invoice = s.Invoice(40_000m);
        invoice.GrossWeight = 0m;
        invoice.NetWeight = 0m;
        invoice.TruckCode = "ZZZ9Z99";

        await s.Billing(s.NewDb()).ExecuteAsync(invoice, "tester");

        await using var read = s.Read();
        var saved = await read.SalesInvoices.AsNoTracking().SingleAsync();
        // Sem romaneio: bruto = líquido = faturado; o veículo é o planejado na carga.
        Assert.Equal(40_000m, saved.GrossWeight);
        Assert.Equal(40_000m, saved.NetWeight);
        Assert.Equal(AdvanceBillingScenario.Truck, saved.TruckCode);
        Assert.Equal(AdvanceBillingScenario.Carrier, saved.TruckingCompanyCode);
    }

    /// <summary>
    /// Review Focus 4: as duas emissões passam pela guarda antes de qualquer uma gravar. A segunda tem de cair pela
    /// RowVersion da carga, gravada na MESMA gravação do documento, e não deixar documento, alocação nem esboço no SAP.
    /// </summary>
    [Fact]
    public async Task Two_simultaneous_advance_notes_cannot_exceed_the_planned()
    {
        var s = await AdvanceBillingScenario.CreateAsync();

        // A primeira emissão roda inteira no meio da segunda, quando a segunda já passou pela guarda e vai gravar.
        var first = s.Invoice(40_000m);
        var race = new BeforeFirstSaveInterceptor(() => s.Billing(s.NewDb()).ExecuteAsync(first, "first"));
        var draft = new RecordingErpDraft();
        var second = s.Invoice(40_000m);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.Billing(s.NewDb(race), draft).ExecuteAsync(second, "second"));

        Assert.True(race.Fired);
        Assert.Equal(
            "A carga CG000001 foi alterada por outra operação enquanto o documento era emitido. Nada foi gravado: " +
            "confira a carga e fature de novo.", e.Message);
        Assert.Empty(draft.Created);

        await using var read = s.Read();
        Assert.Equal(first.Key, (await read.SalesInvoices.AsNoTracking().SingleAsync()).Key);
        Assert.Equal(40_000m, (await read.SalesContractsAllocations.AsNoTracking().SingleAsync()).Volume);
        Assert.Equal(40_000m, (await read.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }

    /// <summary>§7.1: com ao menos um romaneio na carga, vale a regra de hoje — o teto é o expedido menos o faturado.</summary>
    [Fact]
    public async Task Load_with_a_shipment_uses_the_physical_balance()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ShipAsync(30_000m);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(35_000m));
        Assert.StartsWith("Quantidade a faturar (35.000,000) maior que o saldo da carga CG000001", e.Message);

        await s.BillAsync(30_000m);

        await using var read = s.Read();
        Assert.False((await read.SalesInvoices.AsNoTracking().SingleAsync()).IsAdvanceBilling);
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await read.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Cancelling_the_advance_note_returns_the_load_to_Planned()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var invoice = await s.BillAsync(40_000m);

        await SalesInvoices.SalesInvoicesCancelServiceTests.Service(s.NewDb()).ExecuteAsync(invoice.Key, "tester");

        await using var read = s.Read();
        var load = await read.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadStatus.Planned, load.Status);
        Assert.Equal(0m, load.InvoicedQuantity);
        // Contrato e liberação voltam: a alocação sai junto com a nota.
        Assert.Equal(0m, await read.SalesContractsAllocations.SumAsync(a => a.Volume));
        Assert.Equal(0m, (await read.SalesShipmentReleases.AsNoTracking().SingleAsync(r => r.Key == s.Release.Key)).ShippedQuantity);

        // E o planejado inteiro volta a ficar disponível.
        await s.BillAsync(40_000m);
    }

    [Theory]
    [InlineData("placa", "A carga CG000001 está Faturada antecipada e a placa não pode mais ser alterada.")]
    [InlineData("produto", "A carga CG000001 está Faturada antecipada e o produto não pode mais ser alterado.")]
    [InlineData("data", "A carga CG000001 está Faturada antecipada e a data não pode mais ser alterada.")]
    [InlineData("unidade", "A carga CG000001 já foi faturada e a unidade de medida não pode mais ser alterada.")]
    public async Task AdvanceInvoiced_locks_truck_item_and_date(string field, string expected)
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        var input = Copy(await s.LoadAsync());
        switch (field)
        {
            case "placa": input.TruckCode = "XYZ9Z99"; break;
            case "produto": input.ItemCode = "MILHO"; break;
            case "data": input.LoadDate = input.LoadDate.AddDays(1); break;
            case "unidade": input.UnitOfMeasureCode = "SC"; break;
        }

        var db = s.NewDb();
        var e = await Assert.ThrowsAsync<ApplicationException>(() => new ShipmentLoadsUpdateService(db,
            new ShipmentLoadsMovementLogService(db.Context), new ShipmentLoadsChangeLogService(db.Context))
            .ExecuteAsync(input, "tester"));

        Assert.Equal(expected, e.Message);
    }

    [Fact]
    public async Task AdvanceInvoiced_refuses_refusal_transshipment_ticket_and_delivery_check()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var invoice = await s.BillAsync(40_000m);
        const string expected = "A carga CG000001 ainda não foi expedida.";
        var load = await s.LoadAsync();

        var db = s.NewDb();
        var refuse = new ShipmentLoadsRefuseService(db, null!, null!, null!, null!, null!,
            NullLogger<ShipmentLoadsRefuseService>.Instance);
        var refusal = await Assert.ThrowsAsync<ApplicationException>(() => refuse.ExecuteAsync(new RefusalRequest(
            load.Key, [new RefusalLine(invoice.Key, 40_000m)], RefusalDestination.Warehouse, "ARM01", "Recusado"), "tester"));
        Assert.Equal(expected, refusal.Message);

        Assert.Equal(expected,
            Assert.Throws<ApplicationException>(() => ShipmentLoadTransshipmentRules.EnsureLoadAcceptsTransshipment(load)).Message);
        Assert.Equal(expected,
            Assert.Throws<DefaultException>(() => ShipmentLoadDischargeRules.EnsureLoadAcceptsChanges(load)).Message);

        // Conferência de entrega (Conferência de Entregas): a linha da NF antecipada não é conferida antes do romaneio.
        var itemDb = s.NewDb();
        var item = await itemDb.Context.SalesInvoicesItems.SingleAsync();
        var change = await itemDb.Context.SalesInvoicesItems.AsNoTracking().SingleAsync();
        change.DeliveredQuantity = 40_000m;
        change.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        var check = await Assert.ThrowsAnyAsync<Exception>(() => ItemUpdate(itemDb).ExecuteAsync(item.Key!.Value, change, "tester"));
        Assert.Equal(expected, check.Message);

        await using var read = s.Read();
        var saved = await read.SalesInvoicesItems.AsNoTracking().SingleAsync();
        Assert.Equal(SalesInvoiceDeliveryStatus.Open, saved.DeliveryStatus);
    }

    [Fact]
    public async Task Cancel_or_delete_load_requires_cancelling_the_note()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        var db = s.NewDb();
        var guard = new ShipmentLoadsCompositionGuardService(db.Context);
        var cancel = await Assert.ThrowsAsync<ApplicationException>(() => new ShipmentLoadsCancelService(db, guard,
            new ShipmentLoadsMovementLogService(db.Context), new ShipmentLoadsChangeLogService(db.Context))
            .ExecuteAsync(s.Load.Key, "desistência", "tester"));
        Assert.Contains("Cancele ou devolva o documento antes.", cancel.Message);

        var delete = await Assert.ThrowsAsync<ApplicationException>(() =>
            new ShipmentLoadsDeleteService(db, guard).ExecuteAsync(s.Load.Key));
        Assert.Equal("A carga CG000001 possui documentos de saída e não pode ser excluída.", delete.Message);

        Assert.Equal(ShipmentLoadStatus.AdvanceInvoiced, (await s.LoadAsync()).Status);
    }

    /// <summary>
    /// O recálculo grava a sobra da NF antecipada (faturado acima do expedido) e o saldo não fica negativo.
    /// </summary>
    [Fact]
    public async Task Shipping_less_than_the_advance_note_records_the_excess()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        await s.ShipAsync(38_000m);

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);
        Assert.Equal(0m, load.AvailableQuantity);
    }

    [Fact]
    public async Task Billing_over_a_shipment_without_advance_note_has_no_excess()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ShipAsync(38_000m);
        await s.BillAsync(38_000m);

        Assert.Equal(0m, (await s.LoadAsync()).InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Advance_releases_list_the_planned_releases_with_the_remaining()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(25_000m);

        var rows = await AdvanceReleases(s).ExecuteAsync(s.Load.Key);

        var row = Assert.Single(rows);
        Assert.Equal(s.Release.Key.ToString(), row.SalesShipmentReleaseKey);
        Assert.Equal(15_000m, row.AvailableQuantity);
        Assert.Equal(s.Contract.Code, row.SalesContractCode);
    }

    [Theory]
    [InlineData(false, true, "SAPB1")]
    [InlineData(true, false, "SAPB1")]
    [InlineData(true, true, "STANDALONE")]
    public async Task Advance_releases_are_empty_with_the_feature_off(bool advance, bool coverage, string erp)
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: advance, coverageEnabled: coverage, erp: erp);

        Assert.Empty(await AdvanceReleases(s).ExecuteAsync(s.Load.Key));
    }

    [Fact]
    public async Task Advance_releases_skip_a_planned_release_without_quantity()
    {
        var s = await AdvanceBillingScenario.CreateAsync(planned: null);

        Assert.Empty(await AdvanceReleases(s).ExecuteAsync(s.Load.Key));
    }

    /// <summary>Sobra, alerta e data do alerta são do servidor: a criação nunca os aceita do corpo.</summary>
    [Fact]
    public async Task Creating_a_load_resets_the_server_owned_fiscal_fields()
    {
        var db = TestDb.CreateUnitOfWork();
        var load = new ShipmentLoad
        {
            BranchCode = "01", ItemCode = "SOJA", UnitOfMeasureCode = "KG", TruckCode = "ABC1D23", WarehouseCode = "ARM01",
            InvoiceExcessQuantity = 5m, FiscalAlert = "NF cancelada no SAP", FiscalAlertAt = DateTime.Now,
        };

        await new ShipmentLoadsCreateService(db, new FakeDocNumberSequenceService(), new ShipmentLoadsMovementLogService(db.Context))
            .ExecuteAsync(load, "tester");

        var saved = await db.Context.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(0m, saved.InvoiceExcessQuantity);
        Assert.Null(saved.FiscalAlert);
        Assert.Null(saved.FiscalAlertAt);
    }

    /// <summary>A edição da carga não toca nos campos do servidor, venha o que vier.</summary>
    [Fact]
    public async Task Updating_a_load_keeps_the_server_owned_fiscal_fields()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var alertAt = new DateTime(2026, 12, 16, 10, 0, 0);
        await s.ChangeAsync((_, l) => { l.InvoiceExcessQuantity = 2_000m; l.FiscalAlert = "aviso"; l.FiscalAlertAt = alertAt; });

        var input = Copy(await s.LoadAsync());
        input.Comments = "nova observação";
        input.InvoiceExcessQuantity = 0m;
        input.FiscalAlert = null;
        input.FiscalAlertAt = null;

        var db = s.NewDb();
        await new ShipmentLoadsUpdateService(db, new ShipmentLoadsMovementLogService(db.Context),
            new ShipmentLoadsChangeLogService(db.Context)).ExecuteAsync(input, "tester");

        var saved = await s.LoadAsync();
        Assert.Equal("nova observação", saved.Comments);
        Assert.Equal(2_000m, saved.InvoiceExcessQuantity);
        Assert.Equal("aviso", saved.FiscalAlert);
        Assert.Equal(alertAt, saved.FiscalAlertAt);
    }

    [Fact]
    public void The_status_reads_Faturada_antecipada()
    {
        Assert.Equal("Faturada antecipada", ShipmentLoadChangeLogFields.DescribeStatus(ShipmentLoadStatus.AdvanceInvoiced));
        Assert.Equal("Faturada antecipada", SiagroB1.Reports.Helpers.LogisticsReportText.LoadStatusText(
            new ShipmentLoad { ItemCode = "SOJA", UnitOfMeasureCode = "KG", Status = ShipmentLoadStatus.AdvanceInvoiced }));
    }

    private static ShipmentLoadsGetAdvanceReleasesService AdvanceReleases(AdvanceBillingScenario s)
    {
        var db = s.NewDb();
        return new ShipmentLoadsGetAdvanceReleasesService(db,
            new SalesShipmentReleasesGetAvailableService(db, new FakeBusinessPartnerService(),
                NullLogger<SalesShipmentReleasesGetAvailableService>.Instance),
            TestConfiguration.Erp(s.Erp));
    }

    private static SalesInvoicesItemsUpdateService ItemUpdate(UnitOfWork db) =>
        new(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
            PurchaseDischargeTestServices.Sync(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    private static ShipmentLoad Copy(ShipmentLoad load) => new()
    {
        Key = load.Key, Code = load.Code, BranchCode = load.BranchCode, LoadDate = load.LoadDate, TruckCode = load.TruckCode,
        TruckDriverCode = load.TruckDriverCode, TruckDriverName = load.TruckDriverName,
        CarrierCardCode = load.CarrierCardCode, CarrierName = load.CarrierName, ItemCode = load.ItemCode,
        ItemName = load.ItemName, UnitOfMeasureCode = load.UnitOfMeasureCode, WarehouseCode = load.WarehouseCode,
        WarehouseName = load.WarehouseName, CardCode = load.CardCode, CardName = load.CardName, HasExcess = load.HasExcess,
        FreightPrice = load.FreightPrice, Comments = load.Comments, TrailerPlates = load.TrailerPlates,
    };

    /// <summary>Roda <paramref name="action"/> uma vez, no primeiro <c>SaveChanges</c> do contexto — antes de ele gravar.</summary>
    private sealed class BeforeFirstSaveInterceptor(Func<Task> action) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await action();
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Esboço no SAP de mentira: só registra o que foi pedido.</summary>
    private sealed class RecordingErpDraft : ISalesInvoiceErpDraft
    {
        public List<Guid> Created { get; } = [];

        public Task CreateAsync(SalesInvoice invoice, string userName)
        {
            Created.Add(invoice.Key);
            return Task.CompletedTask;
        }

        public Task CompensateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
        public Task DeleteAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
    }
}
