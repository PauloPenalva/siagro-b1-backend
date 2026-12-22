using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Services;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226 parte A, tarefa 2 (spec 2026-12-21 §2 anti-objetivos e §5.1): o complemento e a devolução fiscal são só
/// fiscais. Confirmar, cancelar ou tentar estornar/editar um deles nunca muda alocação, saldo de contrato, carga,
/// romaneio, quantidade devolvida da NF nem estoque fiscal.
/// </summary>
public class SalesFiscalOnlyDocumentEffectsTests
{
    private const string User = "tester";

    /// <summary>
    /// Carga com uma NF Normal Confirmada (30 t, alocada no CV000045) e um romaneio de embarque. De propósito, o saldo
    /// gravado da carga e do contrato NÃO é recalculado: qualquer recálculo disparado pelo documento só fiscal muda
    /// esses números e o teste acusa.
    /// </summary>
    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice Sale, SalesInvoice FiscalOnly)> SeedAsync(
        SalesInvoiceType type, InvoiceStatus status = InvoiceStatus.Pending)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(30_000m, seed.Contract45);

        seed.Db.Context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R000001", CardCode = FiscalCoverageSeed.Customer, ItemCode = FiscalCoverageSeed.Product,
            UnitOfMeasureCode = "KG", WarehouseCode = "ARM01", BranchCode = "01", TruckCode = "ABC-1D23",
            GrossWeight = 30_000m, NetWeight = 30_000m, TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Invoiced, ShipmentLoadKey = seed.Load.Key,
        });

        var saleItem = sale.Items.Single();
        var doc = seed.NewInvoice(type, 1_000m);
        doc.InvoiceStatus = status;
        doc.ShipmentLoadKey = seed.Load.Key;
        doc.SalesInvoiceOriginKey = sale.Key;
        doc.IsNfeReturn = type == SalesInvoiceType.FiscalReturn;
        var line = FiscalCoverageSeed.NewLine(1_000m, type == SalesInvoiceType.Complement ? 0.10m : saleItem.UnitPrice, seed.Contract45);
        line.SalesContractKey = null;
        if (type == SalesInvoiceType.FiscalReturn)
            line.SalesInvoiceItemOriginKey = saleItem.Key;
        doc.AddItem(line);
        seed.Db.Context.SalesInvoices.Add(doc);

        await seed.Db.SaveChangesAsync();
        return (seed, sale, doc);
    }

    private sealed record Snapshot(
        int Allocations, decimal AllocatedVolume, decimal AvailableVolume,
        decimal LoadInvoiced, decimal LoadAvailable, ShipmentLoadStatus LoadStatus, int LoadMovements, int LoadChangeLogs,
        string Transactions, decimal SaleReturned, decimal SaleItemReturned, InvoiceStatus? SaleStatus,
        SalesInvoiceDeliveryStatus SaleItemDelivery, decimal SaleItemDelivered);

    private static async Task<Snapshot> SnapshotAsync(FiscalCoverageSeed seed, SalesInvoice sale)
    {
        var ctx = seed.NewDb().Context;
        var contract = await ctx.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract45.Key);
        var load = await ctx.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        var transactions = await ctx.StorageTransactions.AsNoTracking().OrderBy(t => t.Code).ToListAsync();
        var saleRow = await ctx.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == sale.Key);
        var saleItem = saleRow.Items.Single();

        return new Snapshot(
            await ctx.SalesContractsAllocations.CountAsync(), contract.AllocatedVolume, contract.AvaiableVolume,
            load.InvoicedQuantity, load.AvailableQuantity, load.Status,
            await ctx.ShipmentLoadMovements.CountAsync(), await ctx.ShipmentLoadsChangeLogs.CountAsync(),
            string.Join(";", transactions.Select(t =>
                $"{t.Code}|{t.TransactionStatus}|{t.SalesInvoiceKey}|{t.ReturnInvoiceKey}|{t.InvoiceQty}|{t.IsInvoiced}")),
            saleRow.ReturnedQuantity, saleItem.ReturnedQuantity, saleRow.InvoiceStatus,
            saleItem.DeliveryStatus, saleItem.DeliveredQuantity);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Confirm_fiscal_only_does_not_touch_contract_or_load(SalesInvoiceType type)
    {
        var (seed, sale, doc) = await SeedAsync(type);
        var before = await SnapshotAsync(seed, sale);

        await seed.ConfirmAsync(doc.Key, User);

        Assert.Equal(before, await SnapshotAsync(seed, sale));
        var confirmed = await seed.NewDb().Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == doc.Key);
        Assert.Equal(InvoiceStatus.Confirmed, confirmed.InvoiceStatus);
        // Nem a linha do documento só fiscal se "fecha" como a da devolução física.
        Assert.Equal((0m, SalesInvoiceDeliveryStatus.Open),
            (confirmed.Items.Single().DeliveredQuantity, confirmed.Items.Single().DeliveryStatus));
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Cancel_fiscal_only_does_not_touch_contract_or_load(SalesInvoiceType type)
    {
        var (seed, sale, doc) = await SeedAsync(type);
        var before = await SnapshotAsync(seed, sale);

        await seed.ConfirmAsync(doc.Key, User);
        await seed.CancelAsync(doc.Key, User);

        Assert.Equal(before, await SnapshotAsync(seed, sale));
        Assert.Equal(InvoiceStatus.Cancelled,
            (await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == doc.Key)).InvoiceStatus);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Confirm_fiscal_only_creates_the_erp_draft(SalesInvoiceType type)
    {
        var (seed, _, doc) = await SeedAsync(type);
        var draft = new RecordingDraft();
        var db = seed.NewDb();

        await NfeLoadRefusalTestSeed.ConfirmService(db, erp: "SAPB1", erpDraft: draft).ExecuteAsync(doc.Key, User);

        Assert.Equal([doc.Key], draft.Created);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public void ConsumesShipments_is_false_for_fiscal_only(SalesInvoiceType type)
    {
        var invoice = new SalesInvoice { CardCode = "C1", InvoiceType = type, ShipmentLoadKey = Guid.NewGuid() };

        Assert.False(SalesInvoiceOriginResolver.ConsumesShipments(invoice));
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task ResolveShipmentLoadKeyAsync_returns_null(SalesInvoiceType type)
    {
        var (seed, _, doc) = await SeedAsync(type);

        Assert.Null(await SalesInvoiceOriginResolver.ResolveShipmentLoadKeyAsync(seed.NewDb().Context, doc));
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Reverse_confirm_is_refused(SalesInvoiceType type)
    {
        var (seed, sale, doc) = await SeedAsync(type, InvoiceStatus.Confirmed);
        var before = await SnapshotAsync(seed, sale);

        var e = await Assert.ThrowsAsync<DefaultException>(() => seed.ReverseConfirmationAsync(doc.Key, User));

        Assert.Equal("Documento de ajuste fiscal não tem estorno de confirmação: cancele o documento.", e.Message);
        Assert.Equal(before, await SnapshotAsync(seed, sale));
    }

    private const string EditMessage = "Documento de ajuste fiscal não é editado: cancele e emita outro.";

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Item_edit_is_refused(SalesInvoiceType type)
    {
        var (seed, _, doc) = await SeedAsync(type);
        var lineKey = doc.Items.Single().Key!.Value;

        var db = seed.NewDb();
        var created = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsCreateService(db, new FakeItemService(), TaxTestServices.InactiveApply(db),
                    TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesItemsCreateService>.Instance)
                .ExecuteAsync(new SalesInvoiceItem
                {
                    Key = Guid.NewGuid(), SalesInvoiceKey = doc.Key, ItemCode = FiscalCoverageSeed.Product,
                    UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m,
                }, User));

        db = seed.NewDb();
        var line = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == lineKey);
        line.Quantity = 2_000m;
        var updated = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsUpdateService(db, new FakeItemService(),
                    new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
                    TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
                    PurchaseDischargeTestServices.Sync(db), NullLogger<SalesInvoicesUpdateService>.Instance)
                .ExecuteAsync(lineKey, line, User));

        db = seed.NewDb();
        var deleted = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsDeleteService(db, TaxTestServices.InactiveApply(db),
                NullLogger<SalesInvoicesItemsDeleteService>.Instance).ExecuteAsync(lineKey));

        db = seed.NewDb();
        var header = await db.Context.SalesInvoices.SingleAsync(i => i.Key == doc.Key);
        header.TaxPayerComments = "OUTRO TEXTO";
        var headerUpdated = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesUpdateService(db, new FakeBusinessPartnerService(), TaxTestServices.InactiveApply(db),
                    TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance)
                .ExecuteAsync(doc.Key, header, User));

        Assert.All([created, updated, deleted, headerUpdated], e => Assert.Equal(EditMessage, e.Message));

        var stored = await seed.NewDb().Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == doc.Key);
        Assert.Equal((1_000m, 1), (stored.Items.Single().Quantity, stored.Items.Count));
        Assert.Null(stored.TaxPayerComments);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Header_update_does_not_turn_a_document_into_fiscal_only(SalesInvoiceType type)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var pendingSale = await seed.InvoiceAsync(5_000m, seed.Contract45, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Pending);

        var db = seed.NewDb();
        var header = await db.Context.SalesInvoices.SingleAsync(i => i.Key == pendingSale.Key);
        header.InvoiceType = type;
        await new SalesInvoicesUpdateService(db, new FakeBusinessPartnerService(), TaxTestServices.InactiveApply(db),
                TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance)
            .ExecuteAsync(pendingSale.Key, header, User);

        Assert.Equal(SalesInvoiceType.Normal,
            (await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == pendingSale.Key)).InvoiceType);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Fiscal_stock_ledger_ignores_fiscal_only(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var buy = InvoiceReportSeed.PurchaseItem(quantity: 10m, unitPrice: 100m);
        buy.Cfop = "1101";
        buy.MovesFiscalInventory = true;
        db.Context.PurchaseInvoices.Add(InvoiceReportSeed.Purchase("C1", new DateTime(2026, 9, 2), items: [buy]));

        var saleItem = InvoiceReportSeed.SaleItem(quantity: 4m, unitPrice: 200m);
        saleItem.Cfop = "5101";
        saleItem.MovesFiscalInventory = true;
        var sale = InvoiceReportSeed.Sale("V1", new DateTime(2026, 9, 10), items: saleItem);
        sale.NfeStatus = NfeStatus.Authorized;

        var docItem = InvoiceReportSeed.SaleItem(quantity: 1m, unitPrice: 200m);
        docItem.Cfop = type == SalesInvoiceType.Complement ? "5101" : "1202";
        docItem.MovesFiscalInventory = true;
        docItem.SalesInvoiceItemOriginKey = saleItem.Key;
        var doc = InvoiceReportSeed.Sale("AF1", new DateTime(2026, 9, 20), type: type, items: docItem);
        doc.SalesInvoiceOriginKey = sale.Key;
        doc.IsNfeReturn = type == SalesInvoiceType.FiscalReturn;
        doc.NfeStatus = NfeStatus.Authorized;
        doc.NfeAuthorizedAt = new DateTime(2026, 9, 20, 10, 0, 0);

        db.Context.SalesInvoices.AddRange(sale, doc);
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();

        var september = await new FiscalKardexService(new FiscalStockLedgerLoader(db)).BuildAsync(new FiscalKardexRequest
        {
            BranchCode = "01", FromDate = new DateTime(2026, 9, 1), ToDate = new DateTime(2026, 9, 30),
        });

        var item = Assert.Single(september.Items);
        Assert.DoesNotContain(item.Lines, l => l.InternalNumber == "AF1");
        Assert.Equal(6m, item.ClosingQuantity);
    }

    [Fact]
    public async Task Create_marks_only_return_documents_as_nfe_return()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "SP" });
        await db.SaveChangesAsync();
        await new UsageService(db, NullLogger<UsageService>.Instance).CreateAsync(new SiagroB1.Domain.Models.UsageModel
        {
            Name = "Venda", CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102", RequiresQuantity = true, IsDefault = true,
        });
        var partners = new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE" }, states: new() { ["C1"] = "SP" });
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var service = new SalesInvoicesCreateService(db, partners, new FakeItemService(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages), new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
            NullLogger<SalesInvoicesCreateService>.Instance);

        SalesInvoice New(SalesInvoiceType type) => new()
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C1", InvoiceType = type, InvoiceDate = new DateTime(2026, 12, 10),
            Items = [new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m }],
        };

        var fiscalReturn = New(SalesInvoiceType.FiscalReturn);
        var complement = New(SalesInvoiceType.Complement);
        // Pela entrada interna do serviço de ajustes fiscais: o POST cru recusa os dois tipos.
        await service.ExecuteAsync(fiscalReturn, User, nfeReturn: true, fiscalAdjustment: true);
        await service.ExecuteAsync(complement, User, nfeReturn: true, fiscalAdjustment: true);

        Assert.True(fiscalReturn.IsNfeReturn);
        Assert.False(complement.IsNfeReturn);
    }

    /// <summary>Natureza de retorno de armazenagem: papel de custódia de saída.</summary>
    private const int CustodyUsage = 950;

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Confirm_with_custody_usage_skips_the_custody_guard(SalesInvoiceType type)
    {
        var (seed, sale, doc) = await SeedAsync(type);
        seed.Db.Context.UsageEffects.Add(new UsageEffect { UsageCode = CustodyUsage, StorageCustodyRole = StorageCustodyRole.StorageReturn });
        var line = await seed.Db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == doc.Items.Single().Key);
        line.UsageCode = CustodyUsage;
        await seed.Db.SaveChangesAsync();
        var before = await SnapshotAsync(seed, sale);

        await seed.ConfirmAsync(doc.Key, User);

        var stored = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == doc.Key);
        Assert.Equal((InvoiceStatus.Confirmed, StorageCustodyRole.None, (Guid?)null),
            (stored.InvoiceStatus, stored.CustodyRole, stored.CustodyStorageTransactionKey));
        Assert.Equal(before, await SnapshotAsync(seed, sale));
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Create_with_custody_usage_skips_the_custody_guard(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "SP" });
        await db.SaveChangesAsync();
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        await usages.CreateAsync(new SiagroB1.Domain.Models.UsageModel
        {
            Name = "Retorno de armazenagem", CfopOutgoingInState = "5906", CfopOutgoingOutState = "6906",
            RequiresQuantity = true,
        });
        var partners = new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE" }, states: new() { ["C1"] = "SP" });
        var service = new SalesInvoicesCreateService(db, partners, new FakeItemService(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages), new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
            NullLogger<SalesInvoicesCreateService>.Instance);
        var usageCode = (await db.Context.Usages.AsNoTracking().SingleAsync()).Code;
        // O papel de custódia mora no efeito da natureza (o mesmo registro que a guarda lê).
        var effect = await db.Context.UsageEffects.SingleOrDefaultAsync(e => e.UsageCode == usageCode);
        if (effect is null)
            db.Context.UsageEffects.Add(new UsageEffect { UsageCode = usageCode, StorageCustodyRole = StorageCustodyRole.StorageReturn });
        else
            effect.StorageCustodyRole = StorageCustodyRole.StorageReturn;
        await db.SaveChangesAsync();
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C1", InvoiceType = type, InvoiceDate = new DateTime(2026, 12, 10),
            Items = [new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m, UsageCode = usageCode }],
        };

        await service.ExecuteAsync(invoice, User, nfeReturn: type == SalesInvoiceType.FiscalReturn, fiscalAdjustment: true);

        Assert.Equal(StorageCustodyRole.None, invoice.CustodyRole);
        Assert.Null(invoice.CustodyStorageTransactionKey);
    }

    [Fact]
    public async Task Sap_cancelled_credit_memo_cancels_the_fiscal_return()
    {
        var (seed, sale, doc) = await SeedAsync(SalesInvoiceType.FiscalReturn, InvoiceStatus.Confirmed);
        var stored = await seed.Db.Context.SalesInvoices.SingleAsync(i => i.Key == doc.Key);
        stored.SapDraftEntry = 501;
        stored.SapDocEntry = 77;
        await seed.Db.SaveChangesAsync();
        var before = await SnapshotAsync(seed, sale);

        await SalesInvoicesCancelServiceTests.Service(seed.NewDb()).CancelForSapCancelledCreditMemoAsync(doc.Key, 77, User);

        Assert.Equal(InvoiceStatus.Cancelled,
            (await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == doc.Key)).InvoiceStatus);
        Assert.Equal(before, await SnapshotAsync(seed, sale));
    }

    // --- pontos que perguntam "!= Normal" (passo 3) ---

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Discharge_refuses_fiscal_only_with_its_own_message(SalesInvoiceType type)
    {
        var (seed, _, doc) = await SeedAsync(type, InvoiceStatus.Confirmed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => ShipmentLoadDischargeRules.ResolveLinesAsync(
            seed.NewDb().Context, seed.Load.Key, [new ShipmentLoadDischargeLine(doc.Items.Single().Key!.Value, 1_000m)]));

        Assert.Equal($"O documento {doc.InvoiceNumber} é de ajuste fiscal e não recebe descarga.", e.Message);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Load_refusal_refuses_fiscal_only_with_its_own_message(SalesInvoiceType type)
    {
        var (seed, _, doc) = await SeedAsync(type, InvoiceStatus.Confirmed);

        var e = await Assert.ThrowsAsync<ApplicationException>(() => NfeLoadRefusalTestSeed.RefuseService(seed.NewDb())
            .ExecuteAsync(new RefusalRequest(seed.Load.Key, [new RefusalLine(doc.Key, 1_000m)],
                RefusalDestination.Rebilling, null, "teste"), User));

        Assert.Equal($"O documento {doc.InvoiceNumber} é de ajuste fiscal e não pode ser recusado.", e.Message);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Physical_return_of_fiscal_only_is_refused(SalesInvoiceType type)
    {
        var (seed, sale, doc) = await SeedAsync(type, InvoiceStatus.Confirmed);
        var stored = await seed.Db.Context.SalesInvoices.SingleAsync(i => i.Key == doc.Key);
        stored.ShipmentLoadKey = null; // emitido pela tela avulsa
        await seed.Db.SaveChangesAsync();
        var before = await SnapshotAsync(seed, sale);

        var db = seed.NewDb();
        var e = await Assert.ThrowsAsync<ApplicationException>(() =>
            new SalesInvoicesReturnService(db, null!, null!, null!, null!, null!, null!,
                    NullLogger<SalesInvoicesReturnService>.Instance, TaxTestServices.Gate(db, "SAPB1"))
                .ExecuteAsync(new SalesInvoiceReturnRequest(doc.Key, [], RefusalDestination.Rebilling, null, "Recusa"), User));

        Assert.Equal($"O documento {doc.InvoiceNumber} é de ajuste fiscal e não pode ser retornado.", e.Message);
        Assert.Equal(before, await SnapshotAsync(seed, sale));
    }

    [Fact]
    public void Report_labels_name_the_new_types()
    {
        Assert.Equal("Complemento", SalesInvoicesByPeriodReportService.DescribeType(SalesInvoiceType.Complement));
        Assert.Equal("Devolução fiscal", SalesInvoicesByPeriodReportService.DescribeType(SalesInvoiceType.FiscalReturn));
    }

    private sealed class RecordingDraft : ISalesInvoiceErpDraft
    {
        public List<Guid> Created { get; } = [];

        public Task CreateAsync(SalesInvoice invoice, string userName)
        {
            Created.Add(invoice.Key);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
        public Task CompensateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
    }
}
