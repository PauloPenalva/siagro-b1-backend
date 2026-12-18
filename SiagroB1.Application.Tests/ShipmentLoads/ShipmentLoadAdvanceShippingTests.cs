using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §7.2/§7.3: depois da NF antecipada, os romaneios entram na carga (vincular ou "Expedir") enquanto o
/// expedido for menor que o faturado, e saem desde que o expedido restante cubra as notas que não são antecipadas.
/// </summary>
public class ShipmentLoadAdvanceShippingTests
{
    private const string Refused =
        "A carga CG000001 já foi faturada e não aceita novos romaneios. " +
        "Cancele os documentos de saída antes de alterar a composição da carga.";

    [Fact]
    public async Task Shipping_less_leaves_excess()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        var shipment = await NewShipmentAsync(s, 38_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(38_000m, load.TotalQuantity);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);
        Assert.Equal(0m, load.AvailableQuantity);

        // O romaneio fica como o de uma carga faturada hoje: Invoiced, fora da Montagem.
        Assert.Equal(StorageTransactionsStatus.Invoiced, (await ShipmentAsync(s, shipment)).TransactionStatus);
    }

    /// <summary>Revisão final B2: com NF acima do expedido, a recusa de faturar mostra o saldo zerado, nunca negativo (§7.3).</summary>
    [Fact]
    public async Task Billing_refusal_never_shows_a_negative_balance()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var shipment = await NewShipmentAsync(s, 38_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(1_000m));

        Assert.StartsWith("Quantidade a faturar (1.000,000) maior que o saldo da carga CG000001 (0,000).", e.Message);
        Assert.DoesNotContain("-", e.Message);
    }

    [Fact]
    public async Task Shipping_more_leaves_balance()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        var shipment = await NewShipmentAsync(s, 45_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(5_000m, load.AvailableQuantity);
        Assert.Equal(StorageTransactionsStatus.Confirmed, (await ShipmentAsync(s, shipment)).TransactionStatus);

        // O resto sai numa NF normal, pela regra de hoje (o teto é o expedido menos o faturado).
        var rest = await s.BillAsync(5_000m);

        await using var read = s.Read();
        Assert.False((await read.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == rest.Key)).IsAdvanceBilling);
        load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(StorageTransactionsStatus.Invoiced, (await ShipmentAsync(s, shipment)).TransactionStatus);
    }

    [Fact]
    public async Task Two_shipments_of_20000_enter()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);

        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [await NewShipmentAsync(s, 20_000m)], null, "tester");
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(20_000m, load.InvoiceExcessQuantity);

        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [await NewShipmentAsync(s, 20_000m)], null, "tester");
        load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(40_000m, load.TotalQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Fact]
    public async Task Third_shipment_is_refused()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [await NewShipmentAsync(s, 20_000m)], null, "tester");
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [await NewShipmentAsync(s, 20_000m)], null, "tester");

        var third = await NewShipmentAsync(s, 1_000m);
        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [third], null, "tester"));

        Assert.Equal(Refused, e.Message);
        Assert.Null((await ShipmentAsync(s, third)).ShipmentLoadKey);
    }

    [Fact]
    public async Task Load_billed_after_shipping_still_refuses_new_shipments()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ShipAsync(40_000m);
        var invoice = await s.BillAsync(30_000m);
        Assert.False(invoice.IsAdvanceBilling);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, (await s.LoadAsync()).Status);
        await s.BillAsync(10_000m);

        var extra = await NewShipmentAsync(s, 1_000m);
        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [extra], null, "tester"));
        Assert.Equal(Refused, e.Message);

        var request = await ShipRequestAsync(s, 1_000m);
        var ship = await Assert.ThrowsAsync<ApplicationException>(() => Ship(s, s.NewDb()).ExecuteAsync(request, "tester"));
        Assert.Equal("A carga CG000001 não aceita expedição nesta situação.", ship.Message);
    }

    [Fact]
    public async Task Ship_from_the_load_screen_works_when_AdvanceInvoiced()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var request = await ShipRequestAsync(s, 38_000m);

        var result = await Ship(s, s.NewDb()).ExecuteAsync(request, "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(38_000m, load.TotalQuantity);
        Assert.Equal(2_000m, load.InvoiceExcessQuantity);
        var exit = await ShipmentAsync(s, result.StorageTransactionKey);
        Assert.Equal(s.Load.Key, exit.ShipmentLoadKey);
        Assert.Equal(StorageTransactionsStatus.Invoiced, exit.TransactionStatus);

        // A liberação de embarque (estoque) é baixada pelo romaneio; a de venda, só pela NF — nada em dobro.
        await using var read = s.Read();
        Assert.Equal(38_000m, (await read.ShipmentReleases.AsNoTracking().SingleAsync(r => r.Key == request.ShipmentReleaseKey)).ShippedQuantity);
        Assert.Equal(40_000m, (await read.SalesShipmentReleases.AsNoTracking().SingleAsync(r => r.Key == s.Release.Key)).ShippedQuantity);
        Assert.Equal(40_000m, await read.SalesContractsAllocations.SumAsync(a => a.Volume));
    }

    [Fact]
    public async Task Ship_works_with_excess_and_refuses_once_covered()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        await Ship(s, s.NewDb()).ExecuteAsync(await ShipRequestAsync(s, 38_000m), "tester");

        await Ship(s, s.NewDb()).ExecuteAsync(await ShipRequestAsync(s, 2_000m), "tester");
        Assert.Equal(0m, (await s.LoadAsync()).InvoiceExcessQuantity);

        var e = await Assert.ThrowsAsync<ApplicationException>(async () =>
            await Ship(s, s.NewDb()).ExecuteAsync(await ShipRequestAsync(s, 1_000m), "tester"));
        Assert.Equal("A carga CG000001 não aceita expedição nesta situação.", e.Message);
    }

    [Fact]
    public async Task Detaching_all_returns_to_AdvanceInvoiced_and_the_shipment_to_Confirmed()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var first = await NewShipmentAsync(s, 20_000m);
        var second = await NewShipmentAsync(s, 18_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [first, second], null, "tester");

        await Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [first], "tester");
        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(22_000m, load.InvoiceExcessQuantity);

        await Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [second], "tester");
        load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.AdvanceInvoiced, load.Status);
        Assert.Equal(0m, load.TotalQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(0m, load.AvailableQuantity);

        foreach (var key in new[] { first, second })
        {
            var shipment = await ShipmentAsync(s, key);
            Assert.Null(shipment.ShipmentLoadKey);
            Assert.Equal(StorageTransactionsStatus.Confirmed, shipment.TransactionStatus);
        }
    }

    [Fact]
    public async Task Detach_must_cover_the_non_advance_notes()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var big = await NewShipmentAsync(s, 40_000m);
        var small = await NewShipmentAsync(s, 5_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [big, small], null, "tester");
        Assert.False((await s.BillAsync(5_000m)).IsAdvanceBilling);
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await s.LoadAsync()).Status);

        // Tirar os dois deixaria a NF normal de 5.000 sem romaneio nenhum.
        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [big, small], "tester"));
        Assert.Equal(
            "A carga CG000001 ficaria com 0,000 expedido(s), abaixo dos 5.000,000 faturado(s) por documentos de saída " +
            "que não são NF antecipada. Cancele ou devolva esses documentos antes.", e.Message);
        Assert.Equal(s.Load.Key, (await ShipmentAsync(s, small)).ShipmentLoadKey);

        // Tirar o de 40.000 passa: os 5.000 restantes cobrem a NF normal; a antecipada vira sobra.
        await Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [big], "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(5_000m, load.TotalQuantity);
        Assert.Equal(40_000m, load.InvoiceExcessQuantity);
        Assert.Equal(StorageTransactionsStatus.Confirmed, (await ShipmentAsync(s, big)).TransactionStatus);
    }

    [Fact]
    public async Task Detach_without_advance_note_keeps_todays_refusal()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var shipment = await NewShipmentAsync(s, 40_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");
        var invoice = await s.BillAsync(40_000m);

        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], "tester"));

        Assert.Equal(
            $"A carga CG000001 ainda tem {40_000m:N3} consumido(s) pelo documento de saída {invoice.InvoiceNumber} " +
            "(situação Confirmed) e sua composição não pode ser alterada. Cancele ou devolva o documento antes.", e.Message);
    }

    [Fact]
    public async Task Cancelling_the_note_after_shipping_reopens_the_load()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var invoice = await s.BillAsync(40_000m);
        var shipment = await NewShipmentAsync(s, 38_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");

        await SalesInvoices.SalesInvoicesCancelServiceTests.Service(s.NewDb()).ExecuteAsync(invoice.Key, "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Open, load.Status);
        Assert.Equal(0m, load.InvoicedQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(38_000m, load.AvailableQuantity);
        Assert.Equal(StorageTransactionsStatus.Confirmed, (await ShipmentAsync(s, shipment)).TransactionStatus);

        await using var read = s.Read();
        var links = await read.FiscalCoverageLinks.AsNoTracking().ToListAsync();
        Assert.NotEmpty(links);
        Assert.All(links, l => Assert.Equal(FiscalCoverageStatus.Reversed, l.Status));
    }

    /// <summary>
    /// Ligada ou desligada a emissão antecipada, quem decide é a nota viva: a carga com NF antecipada continua
    /// recebendo e soltando romaneios depois que a chave é desligada.
    /// </summary>
    [Fact]
    public async Task Feature_switched_off_after_the_note_still_ships_and_detaches()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        await s.ChangeAsync((c, _) =>
        {
            var settings = c.SapIntegrationSettings.Single();
            settings.AdvanceBillingEnabled = false;
            settings.FiscalCoverageEnabled = false;
        });

        var result = await Ship(s, s.NewDb()).ExecuteAsync(await ShipRequestAsync(s, 38_000m), "tester");
        Assert.Equal(2_000m, (await s.LoadAsync()).InvoiceExcessQuantity);

        await Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [result.StorageTransactionKey], "tester");
        Assert.Equal(ShipmentLoadStatus.AdvanceInvoiced, (await s.LoadAsync()).Status);
    }

    /// <summary>
    /// A NF antecipada devolvida inteira continua "viva" (Returned), mas não consome nada: a carga volta a Planejada e
    /// recebe romaneio como qualquer planejada, sem sobra.
    /// </summary>
    [Fact]
    public async Task Load_whose_advance_note_was_fully_returned_receives_shipments_as_planned()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        var invoice = await s.BillAsync(40_000m);
        await s.ChangeAsync((c, _) =>
        {
            c.SalesInvoices.Single(i => i.Key == invoice.Key).InvoiceStatus = InvoiceStatus.Returned;
            var back = new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = AdvanceBillingScenario.CardCode, BranchCode = "01",
                InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Confirmed,
                SalesInvoiceOriginKey = invoice.Key, InvoiceDate = new DateTime(2026, 12, 17),
            };
            back.AddItem(new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 40_000m });
            c.SalesInvoices.Add(back);
        });
        await Recalculate(s);
        Assert.Equal(ShipmentLoadStatus.Planned, (await s.LoadAsync()).Status);

        var shipment = await NewShipmentAsync(s, 38_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [shipment], null, "tester");

        var load = await s.LoadAsync();
        Assert.Equal(ShipmentLoadStatus.Open, load.Status);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
        Assert.Equal(38_000m, load.AvailableQuantity);
    }

    /// <summary>
    /// Dois usuários vinculando romaneios diferentes ao mesmo tempo, com sobra de 20.000: cada um, sozinho, passaria.
    /// O segundo a gravar cai na RowVersion da carga — a primeira gravação do vínculo — e nada dele fica.
    /// </summary>
    [Fact]
    public async Task Two_simultaneous_attaches_cannot_push_past_the_excess()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [await NewShipmentAsync(s, 20_000m)], null, "tester");

        var first = await NewShipmentAsync(s, 20_000m);
        var second = await NewShipmentAsync(s, 20_000m);
        var race = new BeforeFirstSaveInterceptor(() =>
            Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [first], null, "first"));

        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Attach(s.NewDb(race)).ExecuteAsync(s.Load.Key, [second], null, "second"));

        Assert.True(race.Fired);
        Assert.Equal(
            "A carga CG000001 foi alterada por outra operação enquanto os romaneios eram vinculados. Nada foi gravado: " +
            "confira a carga e vincule de novo.", e.Message);
        Assert.Null((await ShipmentAsync(s, second)).ShipmentLoadKey);

        var load = await s.LoadAsync();
        Assert.Equal(40_000m, load.TotalQuantity);
        Assert.Equal(0m, load.InvoiceExcessQuantity);
    }

    [Theory]
    [InlineData(ShipmentLoadStatus.AdvanceInvoiced, 0, false, true)]
    [InlineData(ShipmentLoadStatus.Invoiced, 2_000, true, true)]
    [InlineData(ShipmentLoadStatus.Discharged, 2_000, true, true)]
    [InlineData(ShipmentLoadStatus.Invoiced, 2_000, false, false)]
    [InlineData(ShipmentLoadStatus.Invoiced, 0.001, true, false)]
    [InlineData(ShipmentLoadStatus.Completed, 2_000, true, false)]
    [InlineData(ShipmentLoadStatus.PartiallyInvoiced, 0, true, false)]
    [InlineData(ShipmentLoadStatus.RefusalPending, 2_000, true, false)]
    public void AcceptsShipments_rule(ShipmentLoadStatus status, double excess, bool hasLive, bool expected)
    {
        var load = new ShipmentLoad { ItemCode = "SOJA", UnitOfMeasureCode = "KG", Status = status, InvoiceExcessQuantity = (decimal)excess };

        Assert.Equal(expected, ShipmentLoadAdvanceBilling.AcceptsShipments(load, hasLive));
    }

    /// <summary>
    /// Revisão 1: a saída do transbordo devolve à carga o volume transbordado. Tirá-la com nota viva (antecipada ou não)
    /// deixaria o saldo negativo: continua a recusa de hoje, também no transbordo nascido de uma recusa.
    /// </summary>
    [Theory]
    [InlineData(TransshipmentOrigin.Planned)]
    [InlineData(TransshipmentOrigin.Refusal)]
    public async Task Detaching_a_transshipment_exit_keeps_todays_refusal(TransshipmentOrigin origin)
    {
        var (s, _, exit) = await TransshippedLoadAsync(origin);

        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [exit], "tester"));

        Assert.StartsWith($"A carga CG000001 ainda tem {45_000m:N3} consumido(s) pelo documento de saída", e.Message);
        Assert.EndsWith("Cancele ou devolva o documento antes.", e.Message);
        Assert.Equal(s.Load.Key, (await ShipmentAsync(s, exit)).ShipmentLoadKey);
    }

    /// <summary>
    /// Revisão 1: o expedido que fica precisa cobrir as notas não antecipadas DEPOIS do que o saldo desconta
    /// (transbordo, devolução ao armazém, quebra, divergência). Tirar a origem de 45.000 deixa a saída de 5.000, que só
    /// repõe os 5.000 transbordados: nada sobra para a NF normal de 5.000.
    /// </summary>
    [Fact]
    public async Task Detach_uses_the_shipped_net_of_transshipment()
    {
        var (s, originShipment, _) = await TransshippedLoadAsync(TransshipmentOrigin.Planned);

        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [originShipment], "tester"));

        Assert.Equal(
            "A carga CG000001 ficaria com 0,000 expedido(s), abaixo dos 5.000,000 faturado(s) por documentos de saída " +
            "que não são NF antecipada. Cancele ou devolva esses documentos antes.", e.Message);
    }

    /// <summary>
    /// Revisão 1: dois desvínculos simultâneos na carga com NF antecipada — o segundo cai na RowVersion da carga, com
    /// mensagem de negócio, e nada dele fica.
    /// </summary>
    [Fact]
    public async Task Two_simultaneous_detaches_get_a_business_message()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var first = await NewShipmentAsync(s, 20_000m);
        var second = await NewShipmentAsync(s, 18_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [first, second], null, "tester");

        var race = new BeforeFirstSaveInterceptor(() => Detach(s.NewDb()).ExecuteAsync(s.Load.Key, [first], "first"));

        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            Detach(s.NewDb(race)).ExecuteAsync(s.Load.Key, [second], "second"));

        Assert.True(race.Fired);
        Assert.Equal(
            "A carga CG000001 foi alterada por outra operação enquanto os romaneios eram desvinculados. Nada foi gravado: " +
            "confira a carga e desvincule de novo.", e.Message);
        Assert.Equal(s.Load.Key, (await ShipmentAsync(s, second)).ShipmentLoadKey);
        Assert.Equal(18_000m, (await s.LoadAsync()).TotalQuantity);
    }

    // ── apoio ──

    /// <summary>
    /// NF antecipada de 40.000, origem de 45.000, transbordo de 5.000 (o saldo) com a saída de 5.000 vinculada pelo
    /// papel, e NF normal de 5.000 sobre o saldo que a saída repôs.
    /// </summary>
    private static async Task<(AdvanceBillingScenario S, Guid Origin, Guid Exit)> TransshippedLoadAsync(TransshipmentOrigin origin)
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.BillAsync(40_000m);
        var originShipment = await NewShipmentAsync(s, 45_000m);
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [originShipment], null, "tester");

        var transshipmentKey = Guid.NewGuid();
        await s.ChangeAsync((c, _) =>
        {
            var entry = new StorageTransaction
            {
                Key = Guid.NewGuid(), Code = "E" + Guid.NewGuid().ToString("N")[..6], CardCode = AdvanceBillingScenario.CardCode,
                ItemCode = "SOJA", UnitOfMeasureCode = "KG", WarehouseCode = "ARM02", BranchCode = "01",
                TruckCode = AdvanceBillingScenario.Truck, GrossWeight = 5_000m, NetWeight = 5_000m,
                TransactionType = StorageTransactionType.TransshipmentReceipt,
                TransactionStatus = StorageTransactionsStatus.Confirmed,
            };
            c.StorageTransactions.Add(entry);
            c.ShipmentLoadsTransshipments.Add(new ShipmentLoadTransshipment
            {
                Key = transshipmentKey, ShipmentLoadKey = s.Load.Key, Sequence = 1, Origin = origin,
                WarehouseCode = "ARM02", OutgoingQuantity = 5_000m, EntryQuantity = 5_000m,
                EntryStorageTransactionKey = entry.Key, CreatedBy = "tester",
            });
        });
        await Recalculate(s);
        Assert.Equal(ShipmentLoadStatus.InTransshipment, (await s.LoadAsync()).Status);

        var db = s.NewDb();
        var exit = new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R" + Guid.NewGuid().ToString("N")[..6], CardCode = AdvanceBillingScenario.CardCode,
            ItemCode = "SOJA", UnitOfMeasureCode = "KG", WarehouseCode = "ARM02", BranchCode = "01",
            TruckCode = AdvanceBillingScenario.Truck, GrossWeight = 5_000m, NetWeight = 5_000m,
            TransactionType = StorageTransactionType.SalesShipment, TransactionStatus = StorageTransactionsStatus.Confirmed,
        };
        db.Context.StorageTransactions.Add(exit);
        await db.SaveChangesAsync();
        await Attach(s.NewDb()).ExecuteAsync(s.Load.Key, [exit.Key], transshipmentKey, "tester");
        Assert.Equal(5_000m, (await s.LoadAsync()).AvailableQuantity);

        Assert.False((await s.BillAsync(5_000m)).IsAdvanceBilling);
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await s.LoadAsync()).Status);

        return (s, originShipment, exit.Key);
    }

    private static ShipmentLoadsAttachTransactionsService Attach(UnitOfWork db) =>
        new(db, new ShipmentLoadsMovementLogService(db.Context));

    private static ShipmentLoadsDetachTransactionsService Detach(UnitOfWork db) =>
        new(db, new ShipmentLoadsCompositionGuardService(db.Context), new ShipmentLoadsMovementLogService(db.Context));

    private static async Task Recalculate(AdvanceBillingScenario s)
    {
        var db = s.NewDb();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, s.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
    }

    /// <summary>Romaneio de embarque Confirmado, fora de carga, homogêneo com a carga do cenário.</summary>
    private static async Task<Guid> NewShipmentAsync(AdvanceBillingScenario s, decimal grossWeight)
    {
        var db = s.NewDb();
        var shipment = new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R" + Guid.NewGuid().ToString("N")[..6], CardCode = AdvanceBillingScenario.CardCode,
            ItemCode = "SOJA", UnitOfMeasureCode = "KG", WarehouseCode = "ARM01", BranchCode = "01",
            TruckCode = AdvanceBillingScenario.Truck, GrossWeight = grossWeight, NetWeight = grossWeight,
            TransactionType = StorageTransactionType.SalesShipment, TransactionStatus = StorageTransactionsStatus.Confirmed,
        };
        db.Context.StorageTransactions.Add(shipment);
        await db.SaveChangesAsync();
        return shipment.Key;
    }

    private static async Task<StorageTransaction> ShipmentAsync(AdvanceBillingScenario s, Guid key)
    {
        await using var read = s.Read();
        return await read.StorageTransactions.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    /// <summary>Contrato de compra e liberação de embarque (estoque) para o "Expedir" da carga.</summary>
    private static async Task<ShipmentLoadShipRequest> ShipRequestAsync(AdvanceBillingScenario s, decimal weight)
    {
        var db = s.NewDb();
        var contract = new PurchaseContract
        {
            Key = Guid.NewGuid(), Code = "PC-" + Guid.NewGuid().ToString("N")[..4], CardCode = "F0001", CardName = "Fornecedor",
            ItemCode = "SOJA", UnitOfMeasureCode = "KG", HarvestSeasonCode = "2026", DeliveryLocationCode = "ARM01",
            Status = ContractStatus.Approved, TotalVolume = 1_000_000m, AllocatedVolume = 0m,
        };
        var release = new ShipmentRelease
        {
            Key = Guid.NewGuid(), PurchaseContractKey = contract.Key, DeliveryLocationCode = "ARM01",
            ReleasedQuantity = 1_000_000m, ShippedQuantity = 0m, Status = ReleaseStatus.Actived,
        };
        db.Context.PurchaseContracts.Add(contract);
        db.Context.ShipmentReleases.Add(release);
        await db.SaveChangesAsync();

        return new ShipmentLoadShipRequest(
            s.Load.Key, release.Key, "ARM01", "M001", new DateTime(2026, 12, 16), weight, "teste");
    }

    private static ShipmentLoadsShipService Ship(AdvanceBillingScenario s, UnitOfWork db)
    {
        var recalc = new ShipmentReleasesRecalculateShippedService(db.Context);
        var guard = new ShipmentReleaseMovementGuardService(db.Context);
        var docNumbers = new FakeDocNumberSequenceService();
        var storageCreate = new StorageTransactionsCreateService(
            db, docNumbers, new FakeBusinessPartnerService(new() { ["F0001"] = "Fornecedor" }),
            new FakeItemService(new() { ["SOJA"] = "SOJA EM GRAOS" }), new FakeWarehouseService(new() { ["ARM01"] = "Armazém 01" }),
            recalc, guard, NullLogger<StorageTransactionsCreateService>.Instance);
        var storageConfirmed = new StorageTransactionsConfirmedService(
            db, new FakeStringLocalizer<Resource>(), recalc, guard, NullLogger<StorageTransactionsConfirmedService>.Instance);
        var storageCopy = new StorageTransactionsCopyService(db, docNumbers, storageCreate, new FakeStringLocalizer<Resource>());
        var allocation = new PurchaseContractsAllocationCreateService(
            db, new StorageTransactionsGetService(db, NullLogger<StorageTransactionsGetService>.Instance));
        var shipping = new ShippingTransactionsCreateService(
            db, storageCreate, storageConfirmed, storageCopy, allocation, recalc, new FakeStorageAddressBalanceReader(1_000_000m));

        return new ShipmentLoadsShipService(db, shipping, Attach(db), recalc, NullLogger<ShipmentLoadsShipService>.Instance);
    }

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
}
