using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentBilling;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// Recusa/devolução de carga faturada, nos dois destinos físicos.
/// </summary>
/// <remarks>
/// A carga é montada e faturada pelo caminho REAL
/// (<see cref="ShipmentBillingCreateSalesInvoiceService"/>) antes de cada recusa: testar a
/// recusa sobre um estado inventado à mão provaria menos do que parece, porque metade das
/// armadilhas está justamente em como o faturamento por carga deixa as coisas (nota sem
/// romaneio, romaneio sem nota).
/// </remarks>
public class ShipmentLoadsRefuseServiceTests
{
    // internal: reaproveitados por ShipmentLoadsRefuseTransshipmentTests (GAC-1181, Task 8), que
    // monta a carga faturada pelo mesmo caminho REAL em vez de inventar uma fixture paralela.
    internal const string CardCode = "C0001";
    internal const string Carrier = "F004702";
    internal const string OriginWarehouse = "ARM01";
    internal const string DestinationWarehouse = "ARM99";

    internal readonly UnitOfWork _db = TestDb.CreateUnitOfWork();

    private static IBusinessPartnerService Partners() =>
        new FakeBusinessPartnerService(
            names: new Dictionary<string, string> { [CardCode] = "CLIENTE TESTE" },
            states: new Dictionary<string, string> { [CardCode] = "RS" });

    private static FakeItemService Items() =>
        new(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" });

    private static FakeWarehouseService Warehouses() =>
        new(new Dictionary<string, string>
        {
            [OriginWarehouse] = "ARMAZEM CEAGESP",
            [DestinationWarehouse] = "ARMAZEM RETAGUARDA",
        });

    private SalesInvoicesCreateService CreateService()
    {
        var usages = new UsageService(_db, NullLogger<UsageService>.Instance);
        var partners = Partners();

        return new SalesInvoicesCreateService(
            _db,
            partners,
            Items(),
            new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages),
            new SalesInvoicesCfopResolveService(_db, usages, partners),
            TaxTestServices.InactiveApply(_db),
            TaxTestServices.InactiveFiscalComplement(_db), NullLogger<SalesInvoicesCreateService>.Instance);
    }

    private SalesInvoicesConfirmService ConfirmService() =>
        new(_db,
            new SalesShipmentReleasesRecalculateShippedService(_db.Context),
            new SalesContractsAllocationCreateService(
                _db, new SalesContractsFixedVolumeService(_db.Context)),
            new SalesContractsAllocationCreateForReturnService(
                _db, new SalesContractsFixedVolumeService(_db.Context)),
            new SalesInvoicesUsageGuardService(
                new UsageService(_db, NullLogger<UsageService>.Instance)),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(
                _db, new SalesContractsFixedVolumeService(_db.Context)),
            new ShipmentLoadsBalanceHookService(_db.Context, new ShipmentLoadsMovementLogService(_db.Context)),
            new ShipmentLoadsClosureHookService(_db.Context, new ShipmentLoadsChangeLogService(_db.Context)),
            new FakeStringLocalizer<Resource>());

    internal StorageTransactionsCreateService StorageCreate(IWarehouseService? warehouses = null) =>
        new(_db,
            new FakeDocNumberSequenceService(),
            Partners(),
            Items(),
            warehouses ?? Warehouses(),
            new ShipmentReleasesRecalculateShippedService(_db.Context),
            new ShipmentReleaseMovementGuardService(_db.Context),
            NullLogger<StorageTransactionsCreateService>.Instance);

    internal StorageTransactionsConfirmedService StorageConfirm() =>
        new(_db,
            new FakeStringLocalizer<Resource>(),
            new ShipmentReleasesRecalculateShippedService(_db.Context),
            new ShipmentReleaseMovementGuardService(_db.Context),
            NullLogger<StorageTransactionsConfirmedService>.Instance);

    internal ShipmentLoadRefusalEffectsService Effects(IWarehouseService? warehouses = null) =>
        new(_db,
            StorageCreate(warehouses),
            StorageConfirm(),
            new ShipmentLoadsMovementLogService(_db.Context),
            new ShipmentReleasesFromReturnService(_db.Context));

    internal ShipmentLoadsRefuseService Service(IWarehouseService? warehouses = null) =>
        new(_db,
            CreateService(),
            ConfirmService(),
            Effects(warehouses),
            new ShipmentLoadsMovementLogService(_db.Context),
            warehouses ?? Warehouses(),
            NullLogger<ShipmentLoadsRefuseService>.Instance);

    internal ShipmentBillingCreateSalesInvoiceService BillingService()
    {
        return new ShipmentBillingCreateSalesInvoiceService(
            _db,
            CreateService(),
            new ShipmentBillingTransactionGuardService(_db.Context),
            new SalesShipmentReleaseMovementGuardService(_db.Context),
            new SalesShipmentReleasesRecalculateShippedService(_db.Context),
            new SalesContractsAllocationCreateService(
                _db, new SalesContractsFixedVolumeService(_db.Context)),
            new ShipmentLoadsBillingGuardService(_db.Context),
            new ShipmentLoadsRecalculateInvoicedService(_db, new ShipmentLoadsChangeLogService(_db.Context)),
            new ShipmentLoadsMovementLogService(_db.Context),
            NullLogger<ShipmentBillingCreateSalesInvoiceService>.Instance);
    }

    internal async Task<(ShipmentLoad Load, SalesContract Contract, SalesShipmentRelease Release,
        StorageTransaction Shipment)> SeedAsync(decimal totalQuantity = 40_000m)
    {
        var load = new ShipmentLoad
        {
            Key = Guid.NewGuid(),
            Code = "CG000007",
            BranchCode = "01",
            ItemCode = "SOJA",
            ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG",
            TruckCode = "ABC1D23",
            // O guard de faturamento exige transportadora na carga e igual à do documento.
            CarrierCardCode = Carrier,
            CarrierName = "TRANSPORTES YOKOTOBI LTDA",
            WarehouseCode = OriginWarehouse,
            TotalQuantity = totalQuantity,
            Status = ShipmentLoadStatus.Open,
        };

        var contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000_000m);
        var release = SalesContractsAllocationTestSupport.NewRelease(contract.Key, released: 1_000_000m);

        var shipment = new StorageTransaction
        {
            Key = Guid.NewGuid(),
            Code = "R1",
            CardCode = CardCode,
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            WarehouseCode = OriginWarehouse,
            BranchCode = "01",
            TruckCode = "ABC1D23",
            GrossWeight = totalQuantity,
            NetWeight = totalQuantity,
            TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Confirmed,
            ShipmentLoadKey = load.Key,
        };

        _db.Context.ShipmentLoads.Add(load);
        _db.Context.SalesContracts.Add(contract);
        _db.Context.SalesShipmentReleases.Add(release);
        _db.Context.StorageTransactions.Add(shipment);
        _db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "RS" });
        await _db.SaveChangesAsync();

        return (load, contract, release, shipment);
    }

    internal static SalesInvoice InvoiceFor(
        ShipmentLoad load, SalesContract contract, SalesShipmentRelease release, decimal quantity,
        string deliveryCardCode = "D0001")
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = CardCode,
            BranchCode = "01",
            ShipmentLoadKey = load.Key,
            TruckingCompanyCode = Carrier,
            DeliveryCardCode = deliveryCardCode,
            InvoiceStatus = InvoiceStatus.Pending,
            InvoiceType = SalesInvoiceType.Normal,
        };

        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(),
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            Quantity = quantity,
            UnitPrice = 90m,
            SalesContractKey = contract.Key,
            SalesShipmentReleaseKey = release.Key,
        });

        return invoice;
    }

    /// <summary>
    /// Monta e fatura a carga inteira, devolvendo a nota emitida. <paramref name="quantity"/>
    /// dimensiona TANTO o total montado da carga quanto a nota — a carga nasce sem saldo sobrando,
    /// como o cenário do cliente (30 t de Expedição, faturados por inteiro) exige.
    /// </summary>
    internal async Task<(ShipmentLoad Load, SalesInvoice Invoice)> BilledLoadAsync(decimal quantity = 40_000m)
    {
        var (load, contract, release, _) = await SeedAsync(quantity);
        var invoice = InvoiceFor(load, contract, release, quantity);

        await BillingService().ExecuteAsync(invoice, "tester");

        return (load, invoice);
    }

    /// <summary>
    /// GAC-1226: carga de <paramref name="loadQuantity"/> faturada por um documento que espelha a NF do SAP de
    /// <paramref name="invoiceQuantity"/>, com o registro de divergência Open (efetivo − NF). O faturamento passa pelo
    /// caminho REAL; a NF MAIOR que a carga (divergência negativa) não passa pela trava do faturamento, então o
    /// documento é faturado pelo efetivo e a quantidade dele é levada à da NF depois — o estado que o vínculo deixa.
    /// </summary>
    internal async Task<(ShipmentLoad Load, SalesInvoice Invoice)> DivergentBilledLoadAsync(
        decimal invoiceQuantity = 29_800m, decimal loadQuantity = 30_000m)
    {
        var (load, contract, release, _) = await SeedAsync(loadQuantity);
        var invoice = InvoiceFor(load, contract, release, Math.Min(invoiceQuantity, loadQuantity));

        await BillingService().ExecuteAsync(invoice, "tester");

        if (invoiceQuantity > loadQuantity)
        {
            var item = await _db.Context.SalesInvoicesItems.SingleAsync(x => x.SalesInvoiceKey == invoice.Key);
            item.Quantity = invoiceQuantity;
            await _db.SaveChangesAsync();
        }

        await AddDivergenceAsync(load, invoice, effectiveQuantity: loadQuantity, invoiceQuantity: invoiceQuantity);

        return (load, invoice);
    }

    /// <summary>
    /// Grava o registro Open de divergência (efetivo − NF) de um documento já faturado e recalcula a carga pelo
    /// escritor real.
    /// </summary>
    internal async Task AddDivergenceAsync(
        ShipmentLoad load, SalesInvoice invoice, decimal effectiveQuantity, decimal invoiceQuantity)
    {
        _db.Context.SalesInvoiceDivergences.Add(new SalesInvoiceDivergence
        {
            Key = Guid.NewGuid(),
            SalesInvoiceKey = invoice.Key,
            ShipmentLoadKey = load.Key,
            LinkType = SapLinkType.QuantityAndValueDivergent,
            EffectiveQuantity = effectiveQuantity,
            InvoiceQuantity = invoiceQuantity,
            QuantityDifference = effectiveQuantity - invoiceQuantity,
            EffectiveValue = effectiveQuantity * 90m,
            InvoiceValue = invoiceQuantity * 90m,
            ValueDifference = (effectiveQuantity - invoiceQuantity) * 90m,
            Status = SalesInvoiceDivergenceStatus.Open,
            CreatedAt = DateTime.Now,
            CreatedBy = "tester",
        });
        await _db.SaveChangesAsync();

        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(_db.Context, load.Key, null);
        await _db.SaveChangesAsync();
        _db.Context.ChangeTracker.Clear();
    }

    internal static RefusalRequest Request(
        ShipmentLoad load,
        SalesInvoice invoice,
        decimal quantity,
        RefusalDestination destination = RefusalDestination.Rebilling,
        string? warehouseCode = null) =>
        new(load.Key,
            [new RefusalLine(invoice.Key, quantity)],
            destination,
            warehouseCode,
            "Recusado por qualidade no porto");

    internal Task<ShipmentLoad> LoadAsync(Guid key) =>
        _db.Context.ShipmentLoads.AsNoTracking().SingleAsync(x => x.Key == key);

    // ─── Destino: o caminhão segue para outro destino (refaturamento) ───

    [Fact]
    public async Task A_second_refusal_is_refused_while_one_is_pending()
    {
        var (load, invoice) = await BilledLoadAsync();
        (await _db.Context.ShipmentLoads.SingleAsync(x => x.Key == load.Key)).Status = ShipmentLoadStatus.RefusalPending;
        await _db.Context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<SiagroB1.Domain.Exceptions.DefaultException>(
            () => Service().ExecuteAsync(Request(load, invoice, 1m), "tester"));

        Assert.Equal(
            "A carga CG000007 tem uma recusa aguardando NF-e de entrada: emita as NF-e ou cancele a recusa.",
            ex.Message);
    }

    /// <summary>
    /// Recusa TOTAL para refaturamento: o saldo inteiro volta e a carga reaparece disponível.
    /// É o caminho que faz "disponibilizar a carga para faturamento" acontecer.
    /// </summary>
    [Fact]
    public async Task A_total_refusal_for_rebilling_returns_the_whole_balance()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester");

        var refused = await LoadAsync(load.Key);

        Assert.Equal(ShipmentLoadStatus.Open, refused.Status);
        Assert.Equal(decimal.Zero, refused.InvoicedQuantity);
        Assert.Equal(decimal.Zero, refused.ReturnedToWarehouseQuantity);
        Assert.Equal(40_000m, refused.AvailableQuantity);
    }

    /// <summary>
    /// Recusa PARCIAL: só o volume recusado volta, e o resto continua faturado para o cliente
    /// original.
    /// </summary>
    [Fact]
    public async Task A_partial_refusal_returns_only_the_refused_volume()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 15_000m), "tester");

        var refused = await LoadAsync(load.Key);

        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, refused.Status);
        Assert.Equal(25_000m, refused.InvoicedQuantity);
        Assert.Equal(15_000m, refused.AvailableQuantity);
    }

    /// <summary>
    /// A origem de uma recusa PARCIAL continua Confirmada e com a entrega aberta — é o que
    /// permite a SEGUNDA recusa do mesmo documento. Carimbá-la como Returned a fecharia e a
    /// segunda tentativa morreria em "Invoice closed.", sem saída pela tela.
    /// </summary>
    [Fact]
    public async Task A_partial_refusal_leaves_the_origin_confirmed_and_open()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 15_000m), "tester");

        var origin = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == invoice.Key);

        Assert.Equal(InvoiceStatus.Confirmed, origin.InvoiceStatus);
        Assert.Equal(SalesInvoiceDeliveryStatus.Open, origin.DeliveryStatus);
    }

    /// <summary>
    /// GAC-1171 (melhorias): a carga Concluída (Conferência toda encerrada) foi ACEITA no destino,
    /// e uma recusa por cima contradiria a marca. A trava de <c>Validate</c> a barra antes de
    /// qualquer escrita, e a carga continua Concluída.
    /// </summary>
    /// <remarks>
    /// Este teste substitui <c>Returning_a_whole_load_invoice_leaves_the_load_out_of_completed</c>
    /// (Task 6), que recusava por inteiro uma carga Concluída e esperava vê-la voltar a Open. Com
    /// a trava do spec §2.8 (Task 7), a carga Concluída Normal não aceita mais recusa, e aquele
    /// caminho ficou inalcançável. O cenário foi mantido, com a mesma semeadura pelo caminho real,
    /// e só a expectativa mudou: a recusa é barrada e a situação não sai de Completed. A mensagem
    /// manda estornar a conferência, e não "excluir o ticket": a Concluída vence a Descarregada,
    /// então excluir o ticket não tiraria a carga de Concluída.
    /// </remarks>
    [Fact]
    public async Task Refusing_a_completed_normal_load_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        // Concluída pelo caminho real: a Conferência fecha os itens e o recálculo deriva o status.
        var items = await _db.Context.SalesInvoicesItems
            .Where(i => i.SalesInvoiceKey == invoice.Key)
            .ToListAsync();
        foreach (var item in items)
        {
            item.DeliveredQuantity = item.Quantity;
            item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        }
        await _db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(_db.Context, load.Key, excludedInvoiceKeys: null);
        await _db.SaveChangesAsync();
        Assert.Equal(ShipmentLoadStatus.Completed, (await LoadAsync(load.Key)).Status);

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester"));

        Assert.Equal(
            "A carga CG000007 já foi concluída. Estorne a conferência de entrega antes de registrar recusa.",
            error.Message);
        Assert.Equal(ShipmentLoadStatus.Completed, (await LoadAsync(load.Key)).Status);
        Assert.Empty(await _db.Context.SalesInvoices
            .AsNoTracking()
            .Where(x => x.InvoiceType == SalesInvoiceType.Return)
            .ToListAsync());
    }

    /// <summary>Recusa total marca a origem como Retornada, como o caminho de sempre.</summary>
    [Fact]
    public async Task A_total_refusal_marks_the_origin_as_returned()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester");

        var origin = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == invoice.Key);

        Assert.Equal(InvoiceStatus.Returned, origin.InvoiceStatus);
    }

    /// <summary>
    /// Duas recusas parciais do mesmo documento acumulam, e a terceira que ultrapassa o total é
    /// recusada com o saldo devolvível na mensagem.
    /// </summary>
    [Fact]
    public async Task Sequential_partial_refusals_accumulate_and_the_excess_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 15_000m), "tester");
        await Service().ExecuteAsync(Request(load, invoice, 10_000m), "tester");

        var refused = await LoadAsync(load.Key);
        Assert.Equal(15_000m, refused.InvoicedQuantity);

        var excess = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(load, invoice, 20_000m), "tester"));

        Assert.Contains("maior que o saldo devolvível", excess.Message);
    }

    /// <summary>A devolução criada aponta a MESMA carga da origem — é o que liga as duas na fórmula.</summary>
    [Fact]
    public async Task The_return_document_points_at_the_same_load()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester");

        var returnInvoice = await _db.Context.SalesInvoices
            .AsNoTracking()
            .SingleAsync(x => x.InvoiceType == SalesInvoiceType.Return);

        Assert.Equal(load.Key, returnInvoice.ShipmentLoadKey);
        Assert.Equal(invoice.Key, returnInvoice.SalesInvoiceOriginKey);
        Assert.Equal(InvoiceStatus.Confirmed, returnInvoice.InvoiceStatus);
    }

    // ─── Destino: a mercadoria volta para um armazém ───

    /// <summary>
    /// O caso do cliente: carregou no CEAGESP, recusaram no porto, a mercadoria voltou para um
    /// armazém DIFERENTE do de origem. Um único romaneio de devolução, no armazém escolhido.
    /// </summary>
    [Fact]
    public async Task A_refusal_to_a_warehouse_creates_one_return_shipment_at_the_chosen_warehouse()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var entry = await _db.Context.StorageTransactions
            .AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);

        Assert.Equal(DestinationWarehouse, entry.WarehouseCode);
        Assert.NotEqual(load.WarehouseCode, entry.WarehouseCode);
        Assert.Equal(40_000m, entry.GrossWeight);
        Assert.Equal(StorageTransactionsStatus.Confirmed, entry.TransactionStatus);
        Assert.Equal(load.Key, entry.RefusedFromShipmentLoadKey);
    }

    /// <summary>
    /// As TRÊS chaves que o romaneio de devolução não pode carregar, cada uma com um estrago
    /// próprio: <c>ShipmentLoadKey</c> infla o volume embarcado da carga,
    /// <c>ShipmentReleaseKey</c> move saldo de liberação de compra e <c>ReturnInvoiceKey</c> faz
    /// o estorno de confirmação sequestrar este romaneio.
    /// </summary>
    [Fact]
    public async Task The_return_shipment_carries_none_of_the_three_forbidden_keys()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var entry = await _db.Context.StorageTransactions
            .AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);

        Assert.Null(entry.ShipmentLoadKey);
        Assert.Null(entry.ShipmentReleaseKey);
        Assert.Null(entry.ReturnInvoiceKey);
    }

    /// <summary>
    /// A simetria do anterior: o volume EMBARCADO da carga não pode crescer por causa da
    /// devolução.
    /// </summary>
    [Fact]
    public async Task A_refusal_to_a_warehouse_does_not_inflate_the_loads_total_quantity()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        await ShipmentLoadsRecalculateTotalService.RecalculateAsync(_db.Context, load.Key);
        await _db.SaveChangesAsync();

        Assert.Equal(40_000m, (await LoadAsync(load.Key)).TotalQuantity);
    }

    /// <summary>
    /// Devolvida ao armazém, a carga fica SEM saldo e encerrada — senão voltaria a se oferecer
    /// no Faturamento de Expedição com a mercadoria já creditada em outro armazém.
    /// </summary>
    [Fact]
    public async Task A_total_refusal_to_a_warehouse_leaves_the_load_closed_without_balance()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var refused = await LoadAsync(load.Key);

        Assert.Equal(ShipmentLoadStatus.Returned, refused.Status);
        Assert.Equal(40_000m, refused.ReturnedToWarehouseQuantity);
        Assert.Equal(decimal.Zero, refused.AvailableQuantity);
    }

    /// <summary>
    /// Recusa PARCIAL ao armazém: 15 voltam ao armazém, 25 seguem faturados. O saldo da carga
    /// fica zero — não há nada a refaturar, porque o que voltou saiu da carga.
    /// </summary>
    [Fact]
    public async Task A_partial_refusal_to_a_warehouse_removes_only_the_returned_volume()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 15_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var refused = await LoadAsync(load.Key);

        Assert.Equal(25_000m, refused.InvoicedQuantity);
        Assert.Equal(15_000m, refused.ReturnedToWarehouseQuantity);
        Assert.Equal(decimal.Zero, refused.AvailableQuantity);
        Assert.Equal(ShipmentLoadStatus.Returned, refused.Status);
    }

    /// <summary>
    /// O ponto do "retaguarda": a mercadoria devolvida tem de ficar DISPONÍVEL para novo
    /// embarque no armazém de destino. Prova pelo caminho real — confirmar um novo romaneio de
    /// embarque naquele armazém, que só passa se o saldo estiver lá.
    /// </summary>
    [Fact]
    public async Task The_returned_goods_become_available_for_a_new_shipment_at_the_destination()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var newShipment = new StorageTransaction
        {
            Key = Guid.NewGuid(),
            Code = "R2",
            CardCode = CardCode,
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            WarehouseCode = DestinationWarehouse,
            BranchCode = "01",
            GrossWeight = 40_000m,
            TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Pending,
        };

        _db.Context.StorageTransactions.Add(newShipment);
        await _db.SaveChangesAsync();

        // Não estoura: o saldo do armazém de destino cobre o embarque.
        await StorageConfirm().ExecuteAsync(newShipment, "tester");

        Assert.Equal(StorageTransactionsStatus.Confirmed, newShipment.TransactionStatus);
    }

    /// <summary>
    /// O contraponto que dá sentido ao teste anterior: sem a devolução, o mesmo embarque no
    /// mesmo armazém é RECUSADO por falta de saldo. Sem esta prova, aquele passaria mesmo que a
    /// devolução não creditasse nada.
    /// </summary>
    [Fact]
    public async Task Without_the_refusal_the_destination_warehouse_has_no_balance_to_ship()
    {
        await BilledLoadAsync();

        var newShipment = new StorageTransaction
        {
            Key = Guid.NewGuid(),
            Code = "R2",
            CardCode = CardCode,
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            WarehouseCode = DestinationWarehouse,
            BranchCode = "01",
            GrossWeight = 40_000m,
            TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Pending,
        };

        _db.Context.StorageTransactions.Add(newShipment);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAnyAsync<Exception>(
            () => StorageConfirm().ExecuteAsync(newShipment, "tester"));
    }

    // ─── Narrativa do frete ───

    /// <summary>
    /// A movimentação precisa contar a viagem: para onde foi, por que voltou e para qual
    /// armazém. É o que o financeiro lê para pagar o frete.
    /// </summary>
    [Fact]
    public async Task The_movement_history_records_customer_delivery_location_reason_and_warehouse()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var movements = await _db.Context.ShipmentLoadMovements
            .AsNoTracking()
            .Where(x => x.ShipmentLoadKey == load.Key)
            .ToListAsync();

        var billed = movements.Single(x => x.MovementType == ShipmentLoadMovementType.Billed);
        Assert.Equal(CardCode, billed.CardCode);
        Assert.Equal("D0001", billed.DeliveryCardCode);

        var refusal = movements.Single(x => x.MovementType == ShipmentLoadMovementType.Refused);
        Assert.Equal("Recusado por qualidade no porto", refusal.Reason);
        Assert.Equal(CardCode, refusal.CardCode);
        Assert.Equal("D0001", refusal.DeliveryCardCode);

        var toWarehouse = movements.Single(x => x.MovementType == ShipmentLoadMovementType.ReturnedToWarehouse);
        Assert.Equal(DestinationWarehouse, toWarehouse.WarehouseCode);
        Assert.Equal("ARMAZEM RETAGUARDA", toWarehouse.WarehouseName);
        Assert.Equal(-40_000m, toWarehouse.Quantity);
        Assert.Equal(decimal.Zero, toWarehouse.BalanceAfter);
        Assert.NotNull(toWarehouse.StorageTransactionKey);
    }

    /// <summary>
    /// Refaturar depois da recusa grava o NOVO cliente e o NOVO local de entrega — é o par de
    /// linhas que mostra os dois destinos da mesma carga.
    /// </summary>
    [Fact]
    public async Task Rebilling_after_a_refusal_records_the_new_destination_in_the_history()
    {
        var (load, contract, release, _) = await SeedAsync();
        var first = InvoiceFor(load, contract, release, 40_000m, deliveryCardCode: "D0001");
        await BillingService().ExecuteAsync(first, "tester");

        await Service().ExecuteAsync(Request(load, first, 40_000m), "tester");

        var second = InvoiceFor(load, contract, release, 40_000m, deliveryCardCode: "D0002");
        await BillingService().ExecuteAsync(second, "tester");

        var billings = await _db.Context.ShipmentLoadMovements
            .AsNoTracking()
            .Where(x => x.ShipmentLoadKey == load.Key &&
                        x.MovementType == ShipmentLoadMovementType.Billed)
            .OrderBy(x => x.RowId)
            .ToListAsync();

        Assert.Equal(2, billings.Count);
        Assert.Equal("D0001", billings[0].DeliveryCardCode);
        Assert.Equal("D0002", billings[1].DeliveryCardCode);
    }

    // ─── Guardas e atomicidade ───

    [Fact]
    public async Task A_refusal_without_a_reason_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var request = new RefusalRequest(
            load.Key, [new RefusalLine(invoice.Key, 40_000m)],
            RefusalDestination.Rebilling, null, "   ");

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(request, "tester"));

        Assert.Contains("motivo da recusa", error.Message);
    }

    [Fact]
    public async Task A_warehouse_refusal_without_a_warehouse_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(
                Request(load, invoice, 40_000m, RefusalDestination.Warehouse, warehouseCode: null),
                "tester"));

        Assert.Contains("armazém de destino", error.Message);
    }

    [Fact]
    public async Task An_unknown_destination_warehouse_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(
                Request(load, invoice, 40_000m, RefusalDestination.Warehouse, "NAOEXISTE"),
                "tester"));

        Assert.Contains("não encontrado", error.Message);
    }

    [Fact]
    public async Task A_document_of_another_load_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var otherLoad = new ShipmentLoad
        {
            Key = Guid.NewGuid(),
            Code = "CG000008",
            BranchCode = "01",
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            TruckCode = "XYZ9W87",
            TotalQuantity = 10_000m,
            InvoicedQuantity = 10_000m,
            Status = ShipmentLoadStatus.Invoiced,
        };
        _db.Context.ShipmentLoads.Add(otherLoad);
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(otherLoad, invoice, 40_000m), "tester"));

        Assert.Contains("não pertence à carga", error.Message);
    }

    [Fact]
    public async Task Zero_quantities_are_refused_before_anything_is_written()
    {
        var (load, invoice) = await BilledLoadAsync();

        await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(load, invoice, decimal.Zero), "tester"));

        Assert.Empty(await _db.Context.SalesInvoices
            .AsNoTracking()
            .Where(x => x.InvoiceType == SalesInvoiceType.Return)
            .ToListAsync());

        Assert.Equal(40_000m, (await LoadAsync(load.Key)).InvoicedQuantity);
    }

    /// <summary>
    /// <b>O teste que prova a transação única.</b> A entrada no armazém falha DEPOIS de as
    /// devoluções já terem sido criadas e confirmadas; nada pode sobrar gravado.
    /// </summary>
    /// <remarks>
    /// Se algum serviço interno for chamado em <c>CommitMode.Auto</c>, ele comita a transação
    /// deste serviço no meio do caminho e a devolução sobrevive à falha — deixando a carga
    /// reaberta para faturamento com a mercadoria fisicamente fora. É o pior modo de falha da
    /// feature, e este é o único teste que o pega.
    /// <para>
    /// ⚠️ O provider InMemory não tem transação de verdade (<c>TransactionIgnoredWarning</c> é
    /// suprimido em <c>TestDb</c>), então o rollback aqui NÃO é exercido pelo banco. O que este
    /// teste garante é que a falha acontece antes de qualquer efeito no saldo da carga e que o
    /// serviço propaga o erro em vez de engoli-lo — a atomicidade real depende da validação
    /// prévia do armazém, que é o que o torna determinístico.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task A_failure_resolving_the_warehouse_leaves_no_return_behind()
    {
        var (load, invoice) = await BilledLoadAsync();

        // Armazém inexistente: a resolução falha ANTES de abrir a transação, que é onde a
        // validação toda deve acontecer.
        await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(
                Request(load, invoice, 40_000m, RefusalDestination.Warehouse, "INEXISTENTE"),
                "tester"));

        Assert.Empty(await _db.Context.SalesInvoices
            .AsNoTracking()
            .Where(x => x.InvoiceType == SalesInvoiceType.Return)
            .ToListAsync());

        Assert.Empty(await _db.Context.StorageTransactions
            .AsNoTracking()
            .Where(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn)
            .ToListAsync());

        var untouched = await LoadAsync(load.Key);
        Assert.Equal(40_000m, untouched.InvoicedQuantity);
        Assert.Equal(decimal.Zero, untouched.ReturnedToWarehouseQuantity);
        Assert.Equal(ShipmentLoadStatus.Invoiced, untouched.Status);
    }

    /// <summary>Carga cancelada é estado terminal — não há o que recusar.</summary>
    [Fact]
    public async Task A_cancelled_load_cannot_be_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var tracked = await _db.Context.ShipmentLoads.SingleAsync(x => x.Key == load.Key);
        tracked.Status = ShipmentLoadStatus.Cancelled;
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester"));

        Assert.Contains("cancelada", error.Message);
    }

    /// <summary>
    /// GAC-1171 (melhorias): a carga Descarregada foi ACEITA no destino. Recusar por cima dela
    /// contradiria a marca, então a recusa é barrada e o caminho é excluir o ticket primeiro.
    /// </summary>
    [Fact]
    public async Task Refusing_a_discharged_load_is_refused()
    {
        var (load, invoice) = await BilledLoadAsync();

        var tracked = await _db.Context.ShipmentLoads.SingleAsync(x => x.Key == load.Key);
        tracked.Status = ShipmentLoadStatus.Discharged;
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => Service().ExecuteAsync(Request(load, invoice, 40_000m), "tester"));

        Assert.Equal(
            "A carga CG000007 já foi descarregada no destino. Exclua o ticket de descarga antes de registrar recusa.",
            error.Message);
        Assert.Empty(await _db.Context.SalesInvoices
            .AsNoTracking()
            .Where(x => x.InvoiceType == SalesInvoiceType.Return)
            .ToListAsync());
    }

    /// <summary>
    /// Depois de recusada ao armazém, a carga não pode voltar a ser faturada — o guard decide
    /// pelo status, com a mensagem que explica o porquê.
    /// </summary>
    [Fact]
    public async Task A_load_returned_to_a_warehouse_cannot_be_billed_again()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        await BillingService().ExecuteAsync(invoice, "tester");

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => BillingService().ExecuteAsync(
                InvoiceFor(load, contract, release, 10_000m), "tester"));

        Assert.Contains("devolvida ao armazém", error.Message);
    }

    // ─── O que a recusa devolve ao CONTRATO ───

    /// <summary>
    /// Recusar 15.000 de um documento de 40.000 devolve 15.000 ao contrato — e não os 40.000 da
    /// nota inteira.
    /// </summary>
    [Fact]
    public async Task A_partial_refusal_gives_back_only_the_refused_volume_to_the_contract()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        await BillingService().ExecuteAsync(invoice, "tester");

        Assert.Equal(40_000m, (await SalesContractsAllocationTestSupport.ContractAsync(_db, contract.Key)).AllocatedVolume);

        await Service().ExecuteAsync(
            Request(load, invoice, 15_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        Assert.Equal(25_000m, (await SalesContractsAllocationTestSupport.ContractAsync(_db, contract.Key)).AllocatedVolume);
        Assert.Equal(25_000m, (await SalesContractsAllocationTestSupport.ReleaseAsync(_db, release.Key)).ShippedQuantity);
    }

    /// <summary>A recusa TOTAL devolve o documento inteiro, e nada além dele.</summary>
    [Fact]
    public async Task A_total_refusal_gives_the_whole_document_back_to_the_contract()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        await BillingService().ExecuteAsync(invoice, "tester");

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        Assert.Equal(decimal.Zero, (await SalesContractsAllocationTestSupport.ContractAsync(_db, contract.Key)).AllocatedVolume);
    }

    /// <summary>
    /// Duas recusas parciais somam no contrato o que somaram na carga: a segunda não pode
    /// recontar o volume que a primeira já devolveu.
    /// </summary>
    [Fact]
    public async Task Sequential_partial_refusals_add_up_on_the_contract()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        await BillingService().ExecuteAsync(invoice, "tester");

        await Service().ExecuteAsync(Request(load, invoice, 15_000m), "tester");
        Assert.Equal(25_000m, (await SalesContractsAllocationTestSupport.ContractAsync(_db, contract.Key)).AllocatedVolume);

        await Service().ExecuteAsync(Request(load, invoice, 10_000m), "tester");
        Assert.Equal(15_000m, (await SalesContractsAllocationTestSupport.ContractAsync(_db, contract.Key)).AllocatedVolume);
    }

    // ---------- porta de saída: a liberação que devolve o grão à Expedição ----------

    /// <summary>
    /// Pendura o romaneio da carga numa liberação de COMPRA, que é por onde o rastreio chega ao
    /// contrato que originou o grão (cadeia curta).
    /// </summary>
    internal async Task<PurchaseContract> SeedPurchaseOriginAsync(params Guid[] shipmentKeys)
    {
        var contract = new PurchaseContract
        {
            Key = Guid.NewGuid(),
            Code = "PC-ORIG",
            CardCode = "F0001",
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            HarvestSeasonCode = "2026",
            DeliveryLocationCode = OriginWarehouse,
            BranchCode = "01",
            Status = ContractStatus.Approved,
            TotalVolume = 1_000_000m,
        };
        var originRelease = new ShipmentRelease
        {
            Key = Guid.NewGuid(),
            PurchaseContractKey = contract.Key,
            DeliveryLocationCode = OriginWarehouse,
            ReleasedQuantity = 1_000_000m,
            Status = ReleaseStatus.Actived,
        };
        _db.Context.PurchaseContracts.Add(contract);
        _db.Context.ShipmentReleases.Add(originRelease);

        foreach (var key in shipmentKeys)
        {
            var tracked = await _db.Context.StorageTransactions.SingleAsync(x => x.Key == key);
            tracked.ShipmentReleaseKey = originRelease.Key;
        }

        await _db.SaveChangesAsync();
        return contract;
    }

    internal async Task<Guid> LoadShipmentKeyAsync(ShipmentLoad load) =>
        await _db.Context.StorageTransactions
            .Where(x => x.ShipmentLoadKey == load.Key &&
                        x.TransactionType == StorageTransactionType.SalesShipment)
            .Select(x => x.Key)
            .SingleAsync();

    [Fact]
    public async Task A_refusal_to_a_warehouse_emits_an_active_release_for_the_returned_goods()
    {
        var (load, invoice) = await BilledLoadAsync();
        var contract = await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var release = await _db.Context.ShipmentReleases
            .AsNoTracking()
            .SingleAsync(x => x.Origin == ReleaseOrigin.SalesReturn);

        Assert.Equal(contract.Key, release.PurchaseContractKey);
        Assert.Equal(DestinationWarehouse, release.DeliveryLocationCode);
        Assert.Equal(40_000m, release.ReleasedQuantity);
        Assert.Equal(ReleaseStatus.Actived, release.Status);
        Assert.Null(release.StorageAddressCode);
    }

    [Fact]
    public async Task A_refusal_release_is_linked_to_the_return_shipment_and_not_to_the_load()
    {
        var (load, invoice) = await BilledLoadAsync();
        await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var entry = await _db.Context.StorageTransactions
            .AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);
        var release = await _db.Context.ShipmentReleases
            .AsNoTracking()
            .SingleAsync(x => x.Origin == ReleaseOrigin.SalesReturn);

        // Pela ENTRADA, não pela carga: uma carga pode ser recusada em parcelas, e desfazer uma
        // delas pela carga derrubaria as liberações das outras.
        Assert.Equal(entry.Key, release.GeneratedByStorageTransactionKey);
        Assert.Null(entry.ShipmentReleaseKey);
    }

    [Fact]
    public async Task A_partial_refusal_emits_a_release_for_the_refused_quantity_only()
    {
        var (load, invoice) = await BilledLoadAsync();
        await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        await Service().ExecuteAsync(
            Request(load, invoice, 15_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var release = await _db.Context.ShipmentReleases
            .AsNoTracking()
            .SingleAsync(x => x.Origin == ReleaseOrigin.SalesReturn);

        Assert.Equal(15_000m, release.ReleasedQuantity);
    }

    [Fact]
    public async Task A_refusal_release_does_not_consume_the_purchase_contract()
    {
        var (load, invoice) = await BilledLoadAsync();
        var contract = await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var reloaded = await _db.Context.PurchaseContracts
            .AsNoTracking()
            .Include(x => x.ShipmentReleases)
            .SingleAsync(x => x.Key == contract.Key);

        Assert.Equal(1_000_000m, reloaded.TotalShipmentReleases); // só a liberação original
    }

    [Fact]
    public async Task Refuse_ToWarehouse_GivesTheContractBalanceBack()
    {
        var (load, invoice) = await BilledLoadAsync();
        var contract = await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        // O grão saiu do contrato na compra: 40.000 alocados.
        var purchase = await _db.Context.StorageTransactions.AsNoTracking()
            .FirstAsync(x => x.TransactionType == StorageTransactionType.SalesShipment);
        _db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
        {
            PurchaseContractKey = contract.Key, StorageTransactionKey = purchase.Key, Volume = 40_000m,
            ApprovedAt = DateTime.Now, ApprovedBy = "tester",
        });
        (await _db.Context.PurchaseContracts.SingleAsync(x => x.Key == contract.Key)).AllocatedVolume = 40_000m;
        await _db.SaveChangesAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 15_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        var entry = await _db.Context.StorageTransactions.AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);
        var reloaded = await _db.Context.PurchaseContracts.AsNoTracking().SingleAsync(x => x.Key == contract.Key);
        var negative = await _db.Context.PurchaseContractsAllocations.AsNoTracking()
            .SingleAsync(x => x.StorageTransactionKey == entry.Key);

        Assert.Equal(25_000m, reloaded.AllocatedVolume);
        Assert.Equal(-15_000m, negative.Volume);
    }

    [Fact]
    public async Task A_refusal_without_a_traceable_purchase_contract_still_succeeds()
    {
        var (load, invoice) = await BilledLoadAsync(); // sem SeedPurchaseOriginAsync

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Warehouse, DestinationWarehouse),
            "tester");

        Assert.Empty(await _db.Context.ShipmentReleases
            .AsNoTracking().Where(x => x.Origin == ReleaseOrigin.SalesReturn).ToListAsync());

        var entry = await _db.Context.StorageTransactions
            .AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);

        Assert.Equal(StorageTransactionsStatus.Confirmed, entry.TransactionStatus);
        Assert.Contains("sem contrato de compra rastreável", entry.Comments);
        Assert.True(entry.Comments!.Length <= 500);
    }

    [Fact]
    public async Task A_rebilling_refusal_emits_no_release()
    {
        var (load, invoice) = await BilledLoadAsync();
        await SeedPurchaseOriginAsync(await LoadShipmentKeyAsync(load));

        await Service().ExecuteAsync(
            Request(load, invoice, 40_000m, RefusalDestination.Rebilling, warehouseCode: null),
            "tester");

        Assert.Empty(await _db.Context.ShipmentReleases
            .AsNoTracking().Where(x => x.Origin == ReleaseOrigin.SalesReturn).ToListAsync());
    }

    // ─── GAC-1226: recusa de documento vinculado a NF do SAP com divergência ───

    private Task<StorageTransaction> ReturnEntryAsync() =>
        _db.Context.StorageTransactions.AsNoTracking()
            .SingleAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn);

    /// <summary>
    /// Carga de 30.000 faturada por NF de 29.800: devolvido o documento inteiro, o caminhão traz de volta os 30.000
    /// físicos. A devolução espelha a NF; o romaneio de entrada leva o efetivo.
    /// </summary>
    [Fact]
    public async Task Full_refusal_to_warehouse_moves_the_effective_quantity()
    {
        var (load, invoice) = await DivergentBilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 29_800m, RefusalDestination.Warehouse, DestinationWarehouse), "tester");

        var returnInvoice = await _db.Context.SalesInvoices.AsNoTracking().Include(x => x.Items)
            .SingleAsync(x => x.InvoiceType == SalesInvoiceType.Return);
        Assert.Equal(29_800m, returnInvoice.Items.Sum(x => x.Quantity));
        Assert.Equal(30_000m, (await ReturnEntryAsync()).NetWeight);

        var refused = await LoadAsync(load.Key);
        Assert.Equal(30_000m, refused.ReturnedToWarehouseQuantity);
        Assert.Equal(decimal.Zero, refused.InvoicedQuantity);
        Assert.Equal(decimal.Zero, refused.InvoiceDivergenceQuantity);
        Assert.Equal(decimal.Zero, refused.AvailableQuantity);
        Assert.Equal(ShipmentLoadStatus.Returned, refused.Status);
    }

    /// <summary>A recusa parcial move só o informado; o documento segue vivo e a divergência continua contando.</summary>
    [Fact]
    public async Task Partial_refusal_to_warehouse_moves_what_was_informed_and_keeps_the_divergence()
    {
        var (load, invoice) = await DivergentBilledLoadAsync();

        await Service().ExecuteAsync(
            Request(load, invoice, 10_000m, RefusalDestination.Warehouse, DestinationWarehouse), "tester");

        Assert.Equal(10_000m, (await ReturnEntryAsync()).NetWeight);

        var refused = await LoadAsync(load.Key);
        Assert.Equal(200m, refused.InvoiceDivergenceQuantity);
        Assert.Equal(decimal.Zero, refused.AvailableQuantity);
    }

    /// <summary>"Segue viagem" não move nada físico: a carga volta inteira ao faturamento, sem romaneio.</summary>
    [Fact]
    public async Task Full_refusal_that_follows_the_trip_frees_the_effective_quantity()
    {
        var (load, invoice) = await DivergentBilledLoadAsync();

        await Service().ExecuteAsync(Request(load, invoice, 29_800m), "tester");

        var refused = await LoadAsync(load.Key);
        Assert.Equal(30_000m, refused.AvailableQuantity);
        Assert.Equal(decimal.Zero, refused.InvoiceDivergenceQuantity);
        Assert.False(await _db.Context.StorageTransactions.AsNoTracking()
            .AnyAsync(x => x.TransactionType == StorageTransactionType.SalesShipmentReturn));
    }

    /// <summary>NF MAIOR que a carga (30.150 sobre 30.000, registro −150): o físico devolvido é o efetivo, 30.000.</summary>
    [Fact]
    public async Task Negative_divergence_reduces_the_physical_quantity()
    {
        var (load, invoice) = await DivergentBilledLoadAsync(invoiceQuantity: 30_150m);

        await Service().ExecuteAsync(
            Request(load, invoice, 30_150m, RefusalDestination.Warehouse, DestinationWarehouse), "tester");

        Assert.Equal(30_000m, (await ReturnEntryAsync()).NetWeight);

        var refused = await LoadAsync(load.Key);
        Assert.Equal(decimal.Zero, refused.InvoiceDivergenceQuantity);
        Assert.Equal(decimal.Zero, refused.AvailableQuantity);
        Assert.Equal(ShipmentLoadStatus.Returned, refused.Status);
    }

    /// <summary>
    /// Uma recusa de DOIS documentos (15.000 e 14.800, carga de 30.000): o primeiro devolvido em parte (5.000), o
    /// segundo por inteiro (14.800). Só o registro do documento devolvido por inteiro entra no físico.
    /// </summary>
    [Theory]
    [InlineData(true, 20_000)]   // registro de 200 no documento devolvido por inteiro → 19.800 + 200
    [InlineData(false, 19_800)]  // registro de 200 no documento devolvido em parte → sem ajuste
    public async Task Two_document_refusal_adjusts_only_the_fully_returned_divergent_document(
        bool divergenceOnFullyReturned, decimal expectedPhysical)
    {
        var (load, contract, release, _) = await SeedAsync(30_000m);
        var partial = InvoiceFor(load, contract, release, 15_000m);
        await BillingService().ExecuteAsync(partial, "tester");
        var full = InvoiceFor(load, contract, release, 14_800m);
        await BillingService().ExecuteAsync(full, "tester");

        if (divergenceOnFullyReturned)
            await AddDivergenceAsync(load, full, effectiveQuantity: 15_000m, invoiceQuantity: 14_800m);
        else
            await AddDivergenceAsync(load, partial, effectiveQuantity: 15_200m, invoiceQuantity: 15_000m);

        await Service().ExecuteAsync(
            new RefusalRequest(load.Key,
                [new RefusalLine(partial.Key, 5_000m), new RefusalLine(full.Key, 14_800m)],
                RefusalDestination.Warehouse, DestinationWarehouse, "Recusado por qualidade no porto"),
            "tester");

        Assert.Equal(expectedPhysical, (await ReturnEntryAsync()).NetWeight);
    }

    /// <summary>
    /// GAC-1226 parte B (R13): documento com esboço no SAP ainda não transmitido não tem nota fiscal nenhuma — recusá-lo
    /// o marcaria devolvido com o esboço vivo no SAP, que ainda poderia virar nota. Recusado antes de qualquer escrita.
    /// </summary>
    [Fact]
    public async Task Refusing_a_document_with_an_untransmitted_sap_draft_is_refused_before_any_write()
    {
        var (load, invoice) = await BilledLoadAsync();
        invoice.SapDraftEntry = 131416;
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(load, invoice, 40_000m, RefusalDestination.Rebilling), "tester"));

        Assert.Equal(
            $"O documento {invoice.InvoiceNumber} tem esboço no SAP e ainda não foi transmitido: estorne a confirmação ou transmita a NF-e antes de recusar a carga.",
            error.Message);
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Confirmed,
            (await _db.Context.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == invoice.Key)).InvoiceStatus);
        Assert.DoesNotContain(await _db.Context.SalesInvoices.AsNoTracking().ToListAsync(),
            x => x.InvoiceType == SalesInvoiceType.Return);
        Assert.Empty(await _db.Context.ShipmentLoadMovements.AsNoTracking()
            .Where(m => m.ShipmentLoadKey == load.Key && m.MovementType == ShipmentLoadMovementType.Refused).ToListAsync());
    }

    /// <summary>
    /// GAC-1226 (R20): nota emitida pelo Siagro no SAP aguardando a SEFAZ. Devolvido, o documento sairia da sincronização
    /// e nunca receberia a autorização: recusado antes de qualquer escrita.
    /// </summary>
    [Fact]
    public async Task Refusing_a_document_whose_sap_nfe_awaits_authorization_is_refused_before_any_write()
    {
        var (load, invoice) = await BilledLoadAsync();
        invoice.SapDraftEntry = 131416;
        invoice.SapDocEntry = 98765;
        invoice.NfeStatus = NfeStatus.Processing;
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Service().ExecuteAsync(Request(load, invoice, 40_000m, RefusalDestination.Rebilling), "tester"));

        Assert.Equal(
            $"O documento {invoice.InvoiceNumber} está aguardando a autorização da NF-e no SAP: use Atualizar situação e tente de novo depois de autorizada.",
            error.Message);
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Confirmed,
            (await _db.Context.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == invoice.Key)).InvoiceStatus);
        Assert.DoesNotContain(await _db.Context.SalesInvoices.AsNoTracking().ToListAsync(),
            x => x.InvoiceType == SalesInvoiceType.Return);
    }
}
