using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 fatia 2 (spec 2026-11-30 §6.2): a recusa de carga tem um só caminho de conclusão. Na filial que emite pelo
/// fluxo do Siagro, a devolução de documento com NF-e nasce marcada para nota, é CONFIRMADA na hora (movimenta carga,
/// contrato e armazém) e a nota fica pendente; a recusa é gravada já concluída e os efeitos do destino são aplicados
/// uma vez só, pela própria recusa.
/// </summary>
public class ShipmentLoadsRefuseConfirmFirstTests
{
    private static RefusalRequest Request(NfeLoadRefusalScenario s, decimal quantity,
        RefusalDestination destination = RefusalDestination.Rebilling, string? warehouse = null,
        TransitLossReason? lossReason = null) =>
        new(s.Load.Key, s.SaleKeys.Select(k => new RefusalLine(k, quantity)).ToList(), destination, warehouse,
            "Recusado por umidade", lossReason);

    private static Task<ShipmentLoad> LoadAsync(NfeLoadRefusalScenario s) =>
        s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync();

    private static Task<List<SalesInvoice>> ReturnsAsync(NfeLoadRefusalScenario s) =>
        s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return).OrderBy(i => i.InvoiceNumber).ToListAsync();

    private static Task<List<StorageTransaction>> EntriesAsync(NfeLoadRefusalScenario s, StorageTransactionType type) =>
        s.Db.Context.StorageTransactions.AsNoTracking().Where(t => t.TransactionType == type).ToListAsync();

    private static void AssertPendingTaxDocument(SalesInvoice r, Guid refusalKey)
    {
        Assert.Equal(InvoiceStatus.Confirmed, r.InvoiceStatus);
        Assert.True(r.IsNfeReturn);
        Assert.Equal(NfeStatus.None, r.NfeStatus);
        Assert.True(SalesReturnTaxDocument.IsPending(r));
        Assert.Equal(refusalKey, r.ShipmentLoadRefusalKey);
    }

    [Fact]
    public async Task Standalone_total_refusal_to_warehouse_completes_at_once_with_the_tax_document_pending()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            Request(s, 30_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");

        var refusal = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();
        Assert.Equal(refusal.Key, result.RefusalKey);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, refusal.Status);
        Assert.Equal("tester", refusal.CompletedBy);
        Assert.NotNull(refusal.CompletedAt);
        Assert.Equal("tester", refusal.CreatedBy);
        Assert.Equal(RefusalDestination.Warehouse, refusal.Destination);
        Assert.Equal(NfeLoadRefusalTestSeed.DestinationWarehouse, refusal.DestinationWarehouseCode);
        Assert.Equal("ARMAZEM RETAGUARDA", refusal.DestinationWarehouseName);
        Assert.Equal("Recusado por umidade", refusal.Reason);
        Assert.Null(refusal.TransitLossReason);

        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(StorageTransactionsStatus.Confirmed, entry.TransactionStatus);
        Assert.Equal(30_000m, entry.NetWeight);
        Assert.Equal(s.Load.Key, entry.RefusedFromShipmentLoadKey);

        var returned = Assert.Single(await ReturnsAsync(s));
        AssertPendingTaxDocument(returned, refusal.Key!.Value);
        Assert.Equal(30_000m, returned.Items.Single().Quantity);
        Assert.Equal(entry.Key, returned.RefusalStorageTransactionKey);
        Assert.StartsWith("Recusa da carga CG000001. Devolução da NF-e", returned.Comments);
        Assert.EndsWith("Motivo: Recusado por umidade", returned.Comments);

        var load = await LoadAsync(s);
        Assert.NotEqual(ShipmentLoadStatus.RefusalPending, load.Status);
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Equal(decimal.Zero, load.InvoicedQuantity);
        Assert.Equal(30_000m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(decimal.Zero, load.AvailableQuantity);

        var origin = await s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.SaleKeys[0]);
        Assert.Equal(InvoiceStatus.Returned, origin.InvoiceStatus);
        Assert.DoesNotContain(await s.Db.Context.ShipmentLoadMovements.AsNoTracking().ToListAsync(),
            m => m.Description!.Contains("aguardando NF-e"));
    }

    [Fact]
    public async Task Partial_refusal_moves_proportional_quantities_and_the_load_goes_back_to_billing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 10_000m), "tester");

        var refusal = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, refusal.Status);
        var returned = Assert.Single(await ReturnsAsync(s));
        AssertPendingTaxDocument(returned, result.RefusalKey!.Value);
        Assert.Equal(10_000m, returned.Items.Single().Quantity);
        Assert.Equal(10_000m, returned.NetWeight);

        var load = await LoadAsync(s);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, load.Status);
        Assert.Equal(20_000m, load.InvoicedQuantity);
        Assert.Equal(10_000m, load.AvailableQuantity);
        Assert.Equal(InvoiceStatus.Confirmed,
            (await s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.SaleKeys[0])).InvoiceStatus);
    }

    /// <summary>
    /// A confirmação de cada devolução passa por <c>ShipmentLoadRefusalCompleteService.ApplyAsync</c>: a recusa já
    /// está concluída e ela não age — o destino é aplicado uma vez, pela recusa (um romaneio, saldo não dobrado).
    /// </summary>
    [Fact]
    public async Task Two_documents_to_warehouse_apply_the_destination_exactly_once()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            Request(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");

        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(20_000m, entry.NetWeight);

        var returns = await ReturnsAsync(s);
        Assert.Equal(2, returns.Count);
        Assert.All(returns, r =>
        {
            AssertPendingTaxDocument(r, result.RefusalKey!.Value);
            Assert.Equal(10_000m, r.Items.Single().Quantity);
            Assert.Equal(entry.Key, r.RefusalStorageTransactionKey);
        });

        var load = await LoadAsync(s);
        Assert.Equal(40_000m, load.InvoicedQuantity);
        Assert.Equal(20_000m, load.ReturnedToWarehouseQuantity);
        Assert.Equal(ShipmentLoadStatus.Returned, load.Status);
        Assert.Single(await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Transshipment_opens_at_once()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            Request(s, 10_000m, RefusalDestination.Transshipment, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");

        var transshipment = await s.Db.Context.ShipmentLoadsTransshipments.AsNoTracking().SingleAsync();
        Assert.Equal(10_000m, transshipment.OutgoingQuantity);
        Assert.Equal(TransshipmentOrigin.Refusal, transshipment.Origin);
        Assert.Equal(ShipmentLoadStatus.InTransshipment, (await LoadAsync(s)).Status);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Transit_loss_creates_the_entry_at_once_with_the_reason()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            Request(s, 10_000m, RefusalDestination.TransitLoss, lossReason: TransitLossReason.Accident), "tester");

        var refusal = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, refusal.Status);
        Assert.Equal(TransitLossReason.Accident, refusal.TransitLossReason);
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.TransitLoss));
        Assert.Equal(10_000m, entry.NetWeight);
        Assert.Equal(TransitLossReason.Accident, entry.TransitLossReason);
        Assert.Equal(entry.Key, Assert.Single(await ReturnsAsync(s)).RefusalStorageTransactionKey);
        Assert.Equal(10_000m, (await LoadAsync(s)).TransitLossQuantity);
    }

    [Fact]
    public async Task Sale_without_authorized_nfe_is_refused_without_writing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        (await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == s.SaleKeys[0])).NfeStatus = NfeStatus.Rejected;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1_000m), "tester"));

        Assert.Equal("O documento 000002388 não tem NF-e autorizada: transmita a NF-e ou cancele o documento.", ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.Empty(await ReturnsAsync(s));
        var load = await LoadAsync(s);
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(30_000m, load.InvoicedQuantity);
    }

    [Fact]
    public async Task Sapb1_sale_issued_by_siagro_completes_at_once_keeping_the_sale_usage()
    {
        // Em SAPB1 a natureza vem do SAP e não tem natureza de devolução cadastrada: a devolução leva a da venda (a nota
        // de crédito do SAP usa a mesma, spec §4.1). Sem natureza de devolução, o STANDALONE recusaria.
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0]);
        (await s.Db.Context.Usages.SingleAsync(u => u.Name == "Venda de grãos")).ReturnUsageCode = null;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        var saleUsage = (await s.Db.Context.SalesInvoicesItems.AsNoTracking()
            .SingleAsync(i => i.SalesInvoiceKey == s.SaleKeys[0])).UsageCode;

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 10_000m), "tester");

        var refusal = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();
        Assert.Equal(refusal.Key, result.RefusalKey);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, refusal.Status);
        var returned = Assert.Single(await ReturnsAsync(s));
        AssertPendingTaxDocument(returned, refusal.Key!.Value);
        Assert.Equal(saleUsage, returned.Items.Single().UsageCode);
        // A Task 10 cria o esboço no SAP na confirmação; até lá a devolução confirma sem esboço.
        Assert.Null(returned.SapDraftEntry);
        Assert.Null(returned.SapDocEntry);

        var load = await LoadAsync(s);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, load.Status);
        Assert.Equal(20_000m, load.InvoicedQuantity);
    }

    [Fact]
    public async Task Sapb1_sale_not_issued_by_siagro_keeps_the_unmarked_synchronous_return()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s);

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 10_000m), "tester");

        Assert.Null(result.RefusalKey);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        var returned = Assert.Single(await ReturnsAsync(s));
        Assert.False(returned.IsNfeReturn);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Null(returned.ShipmentLoadRefusalKey);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, (await LoadAsync(s)).Status);
    }

    /// <summary>
    /// Fix round 1: em SAPB1 a origem emitida pelo Siagro no SAP só entra no acompanhamento com a NF-e autorizada e
    /// chave de 44 dígitos. Fora disso (ex.: Rejeitada, que a sincronização mantém), a devolução síncrona sem marca de
    /// antes — no SAPB1 não há como transmitir nem cancelar pelo Siagro, então recusar a recusa travaria a carga.
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.Rejected, true)]
    [InlineData(NfeStatus.Authorized, false)]
    public async Task Sapb1_issued_sale_without_authorized_nfe_keeps_the_unmarked_synchronous_return(
        NfeStatus status, bool keepKey)
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0]);
        var sale = await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == s.SaleKeys[0]);
        sale.NfeStatus = status;
        if (!keepKey) sale.ChaveNFe = null;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 10_000m), "tester");

        Assert.Null(result.RefusalKey);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        var returned = Assert.Single(await ReturnsAsync(s));
        Assert.False(returned.IsNfeReturn);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Null(returned.ShipmentLoadRefusalKey);
        Assert.Equal(10_000m, returned.Items.Single().Quantity);
        var load = await LoadAsync(s);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, load.Status);
        Assert.Equal(20_000m, load.InvoicedQuantity);
        Assert.Equal(10_000m, load.AvailableQuantity);
    }

    [Fact]
    public async Task Sapb1_mixing_authorized_and_rejected_issued_sales_is_refused_without_writing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0], s.SaleKeys[1]);
        (await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == s.SaleKeys[1])).NfeStatus = NfeStatus.Rejected;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 1_000m), "tester"));

        Assert.Equal(RefusalTaxDocumentRule.MixedMessage, ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.Empty(await ReturnsAsync(s));
    }

    [Fact]
    public async Task Sapb1_mixing_issued_and_not_issued_sales_is_refused_without_writing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0]);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 1_000m), "tester"));

        Assert.Equal(RefusalTaxDocumentRule.MixedMessage, ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.Empty(await ReturnsAsync(s));
    }

    /// <summary>
    /// A recusa concluída na hora é igual, para a reabertura, à concluída pela autorização: quando a NF-e emitida
    /// depois for cancelada, os efeitos são desfeitos e a carga volta a faturada.
    /// </summary>
    [Fact]
    public async Task Cancelling_the_later_nfe_reopens_the_refusal_like_a_legacy_completed_one()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            Request(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");
        var returnKey = Assert.Single(await ReturnsAsync(s)).Key;
        s.Db.Context.ChangeTracker.Clear();

        var cancel = NfeLoadRefusalTestSeed.CancelService(
            s.Db, NfeLoadRefusalTestSeed.Complete(s.Db), NfeLoadRefusalTestSeed.Reopen(s.Db));
        var invoice = await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returnKey);
        invoice.NfeStatus = NfeStatus.Authorized; // a nota emitida depois (Task 3)
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await cancel.EnsureCanCancelAsync(returnKey);
        s.Db.Context.ChangeTracker.Clear();
        (await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returnKey)).NfeStatus = NfeStatus.Cancelled;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await NfeLoadRefusalTestSeed.CancelService(
            s.Db, NfeLoadRefusalTestSeed.Complete(s.Db), NfeLoadRefusalTestSeed.Reopen(s.Db)).CancelAfterNfeAsync(returnKey, "tester");
        s.Db.Context.ChangeTracker.Clear();

        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(StorageTransactionsStatus.Cancelled,
            Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).TransactionStatus);
        var load = await LoadAsync(s);
        Assert.Equal(ShipmentLoadStatus.Invoiced, load.Status);
        Assert.Equal(30_000m, load.InvoicedQuantity);
        Assert.Equal(decimal.Zero, load.ReturnedToWarehouseQuantity);
    }

    /// <summary>Legado: recusa Pendente gravada antes do deploy continua concluindo pela autorização da NF-e.</summary>
    [Fact]
    public async Task Legacy_pending_refusal_still_completes_when_the_nfe_is_authorized()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.RegisterLegacyPendingRefusalAsync(
            s.Db, Request(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse));
        var returnKey = Assert.Single(await ReturnsAsync(s)).Key;
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(ShipmentLoadStatus.RefusalPending, (await LoadAsync(s)).Status);

        // A recusa nova é barrada pela trava da pendente.
        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1_000m), "tester"));
        Assert.Equal(ShipmentLoadRefusalRules.PendingMessage("CG000001"), ex.Message);
        s.Db.Context.ChangeTracker.Clear();

        await NfeLoadRefusalTestSeed.AuthorizeAndConfirmAsync(
            s.Db, returnKey, NfeLoadRefusalTestSeed.ConfirmService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db)));
        s.Db.Context.ChangeTracker.Clear();

        Assert.Equal(ShipmentLoadRefusalStatus.Completed,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(10_000m, Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).NetWeight);
        var load = await LoadAsync(s);
        Assert.Equal(20_000m, load.InvoicedQuantity);
        Assert.Equal(10_000m, load.ReturnedToWarehouseQuantity);
    }

    [Fact]
    public async Task Legacy_pending_refusal_can_still_be_cancelled()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.RegisterLegacyPendingRefusalAsync(s.Db, Request(s, 10_000m));
        s.Db.Context.ChangeTracker.Clear();

        await NfeLoadRefusalTestSeed.CancelRefusalService(s.Db).ExecuteAsync(s.Load.Key, "tester");

        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(InvoiceStatus.Cancelled, Assert.Single(await ReturnsAsync(s)).InvoiceStatus);
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await LoadAsync(s)).Status);
    }
}
