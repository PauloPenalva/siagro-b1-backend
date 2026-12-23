using SiagroB1.Application.Services.Financials;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Tests.Support;

/// <param name="DatabaseName">A base InMemory do cenário — para abrir um segundo contexto com interceptor de falha.</param>
public sealed record NfeLoadRefusalScenario(UnitOfWork Db, ShipmentLoad Load, IReadOnlyList<Guid> SaleKeys, string DatabaseName);

/// <summary>
/// Carga faturada na CEAGUI (filial com NF-e pelo Siagro): a venda AUTORIZADA do <see cref="NfeReturnTestSeed"/>
/// — e, com <c>documents = 2</c>, uma segunda venda autorizada igual — pendurada numa carga de 30 t por venda,
/// com o romaneio de embarque. A carga sai do recálculo REAL (Faturada).
/// </summary>
public static class NfeLoadRefusalTestSeed
{
    public const string OriginWarehouse = "ARM01";
    public const string DestinationWarehouse = "ARM99";

    public static async Task<NfeLoadRefusalScenario> SeedAsync(int documents = 1)
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var db = s.Sale.Db;
        var context = db.Context;

        var sale = await context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == s.Sale.InvoiceKey);
        var keys = new List<Guid> { sale.Key };

        var load = new ShipmentLoad
        {
            Key = Guid.NewGuid(), Code = "CG000001", BranchCode = "01", ItemCode = "SOJA", ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG", TruckCode = "ABC-1D23", CarrierCardCode = "T-001",
            CarrierName = "TRANSPORTADORA TESTE LTDA", WarehouseCode = OriginWarehouse,
            TotalQuantity = 30_000m * documents, Status = ShipmentLoadStatus.Open,
        };
        context.ShipmentLoads.Add(load);
        context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R1", CardCode = NfeTestSeed.CardCode, ItemCode = "SOJA", UnitOfMeasureCode = "KG",
            WarehouseCode = OriginWarehouse, BranchCode = "01", TruckCode = "ABC-1D23",
            GrossWeight = 30_000m * documents, NetWeight = 30_000m * documents,
            TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Confirmed, ShipmentLoadKey = load.Key,
        });
        sale.ShipmentLoadKey = load.Key;

        if (documents == 2)
        {
            var item = sale.Items.Single();
            var second = new SalesInvoice
            {
                Key = Guid.NewGuid(), BranchCode = "01", CardCode = NfeTestSeed.CardCode, CardName = sale.CardName,
                InvoiceType = SalesInvoiceType.Normal, InvoiceStatus = InvoiceStatus.Confirmed, InvoiceNumber = "000002389",
                InvoiceDate = sale.InvoiceDate, GrossWeight = 30_000m, NetWeight = 30_000m,
                TruckingCompanyCode = "T-001", TruckCode = "ABC-1D23", FreightTerms = FreightTerms.Cif,
                ShipmentLoadKey = load.Key, NfeStatus = NfeStatus.Authorized, TaxDocumentNumber = "000000002",
                TaxDocumentSeries = "1", NfeRandomCode = "48151624",
                ChaveNFe = "35261012345678000195550010000000021481516240",
            };
            second.AddItem(new SalesInvoiceItem
            {
                Key = Guid.NewGuid(), ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG",
                Quantity = 30_000m, UnitPrice = 2m, UsageCode = item.UsageCode, UsageName = item.UsageName,
                Cfop = item.Cfop, Ncm = item.Ncm, GoodsOrigin = 0, CstIcms = item.CstIcms, IcmsRate = item.IcmsRate,
                CstPis = item.CstPis, CstCofins = item.CstCofins, IbsCbsCst = item.IbsCbsCst,
                IbsCbsClassCode = item.IbsCbsClassCode, CbsRate = item.CbsRate, IbsStateRate = item.IbsStateRate,
                NfeItemNumber = 1,
            });
            context.SalesInvoices.Add(second);
            keys.Add(second.Key);
        }

        await db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(context, load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();

        return new NfeLoadRefusalScenario(db, load, keys, s.Sale.DatabaseName);
    }

    private static FakeBusinessPartnerService Partners() =>
        new(names: new() { [NfeTestSeed.CardCode] = "CLIENTE BA LTDA", ["T-001"] = "TRANSPORTADORA TESTE LTDA" },
            states: new() { [NfeTestSeed.CardCode] = "BA" });

    private static FakeItemService Items() => new(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" });

    public static FakeWarehouseService Warehouses() =>
        new(new Dictionary<string, string> { [OriginWarehouse] = "ARMAZEM ORIGEM", [DestinationWarehouse] = "ARMAZEM RETAGUARDA" });

    /// <param name="erp">
    /// Modo do deploy. Em SAPB1 a natureza continua vindo do <c>UsageService</c> local (o do SAP lê o OUSG), mas a
    /// guarda da natureza, o cálculo de tributos e o complemento fiscal seguem as regras do modo.
    /// </param>
    private static SalesInvoicesCreateService Create(UnitOfWork db, string erp = "STANDALONE")
    {
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var partners = Partners();

        return new SalesInvoicesCreateService(
            db, partners, Items(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages, TaxTestServices.Config(erp), TaxTestServices.IssuanceGate(db, erp)),
            new SalesInvoicesCfopResolveService(db, usages, partners), TaxTestServices.Apply(db, partners, erp),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesCreateService>.Instance);
    }

    /// <summary>
    /// SAPB1 (GAC-1226 fatia 2): filial "01" ligada ao envio da nota ao SAP e, com <paramref name="issuedBySiagro"/>,
    /// as vendas marcadas como emitidas pelo Siagro no SAP (esboço e nota).
    /// </summary>
    public static async Task ConfigureSapB1Async(NfeLoadRefusalScenario s, params Guid[] issuedBySiagro)
    {
        var branch = await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.SapNfSequenceCode = 44;
        branch.SapWarehouseCode = "02";

        var docEntry = 500;
        foreach (var key in issuedBySiagro)
        {
            var sale = await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == key);
            sale.SapDraftEntry = docEntry + 100;
            sale.SapDocEntry = docEntry++;
        }

        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    public static ShipmentLoadRefusalEffectsService Effects(IUnitOfWork db) =>
        new(db,
            new StorageTransactionsCreateService(
                db, new FakeDocNumberSequenceService(), Partners(), Items(), Warehouses(),
                new ShipmentReleasesRecalculateShippedService(db.Context), new ShipmentReleaseMovementGuardService(db.Context),
                NullLogger<StorageTransactionsCreateService>.Instance),
            new StorageTransactionsConfirmedService(
                db, new FakeStringLocalizer<Resource>(), new ShipmentReleasesRecalculateShippedService(db.Context),
                new ShipmentReleaseMovementGuardService(db.Context), NullLogger<StorageTransactionsConfirmedService>.Instance),
            new ShipmentLoadsMovementLogService(db.Context),
            new ShipmentReleasesFromReturnService(db.Context));

    /// <summary>Segundo tempo da recusa (spec 2026-10-09 §5.3), com os efeitos reais do destino.</summary>
    public static ShipmentLoadRefusalCompleteService Complete(IUnitOfWork db) =>
        new(db, Effects(db), new ShipmentLoadsMovementLogService(db.Context));

    /// <param name="complete">
    /// Conclusão da recusa. <c>null</c> (padrão) é a confirmação do fluxo síncrono, a que <see cref="RefuseService"/> usa.
    /// </param>
    /// <param name="erpDraft">Esboço no ERP (GAC-1226 parte B). Informado, a confirmação recebe também o gate de emissão
    /// do modo, como no container.</param>
    public static SalesInvoicesConfirmService ConfirmService(
        IUnitOfWork db, ShipmentLoadRefusalCompleteService? complete = null, string erp = "STANDALONE",
        IAccountingPostingService? accounting = null, ISalesInvoiceErpDraft? erpDraft = null,
        FinancialDocumentsSalesFirmSyncService? salesFirmSync = null,
        FinancialDocumentsSalesNoContractService? salesNoContract = null,
        IFiscalAdjustmentLineLock? lineLock = null) =>
        new(db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesInvoicesUsageGuardService(new UsageService(db, NullLogger<UsageService>.Instance)),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>(),
            TaxTestServices.Gate(db, erp),
            complete,
            salesFirmSync: salesFirmSync,
            salesNoContract: salesNoContract,
            accounting: accounting,
            issuanceGate: erpDraft is null ? null : TaxTestServices.IssuanceGate(db, erp),
            erpDraft: erpDraft,
            fiscalReturnGuard: FiscalReturnGuard(db, erp, lineLock));

    /// <summary>
    /// A guarda da devolução fiscal (GAC-1226 I1), como no container: só age em SAPB1. <paramref name="lineLock"/>: a trava
    /// da linha (padrão a do SQL Server, que no InMemory não faz nada).
    /// </summary>
    public static PhysicalReturnFiscalGuard FiscalReturnGuard(IUnitOfWork db, string erp,
        IFiscalAdjustmentLineLock? lineLock = null) =>
        new(db, TaxTestServices.Config(erp), lineLock);

    /// <summary>
    /// A recusa com as dependências do deploy: a confirmação das devoluções leva a conclusão da recusa
    /// (<see cref="Complete"/>), como no container — é o que prova que a recusa concluída na hora não aplica os
    /// efeitos duas vezes.
    /// </summary>
    /// <param name="transaction">Unidade de trabalho da própria recusa (ex.: a que registra Begin/Commit/Rollback);
    /// padrão, <paramref name="db"/>.</param>
    /// <param name="erpDraft">Esboço no ERP (GAC-1226 §7.1), entregue à recusa e à confirmação, como no container.</param>
    public static ShipmentLoadsRefuseService RefuseService(UnitOfWork db, string erp = "STANDALONE",
        IUnitOfWork? transaction = null, ISalesInvoiceErpDraft? erpDraft = null,
        FinancialDocumentsSalesFirmSyncService? salesFirmSync = null, IFiscalAdjustmentLineLock? lineLock = null) =>
        new(transaction ?? db,
            Create(db, erp),
            ConfirmService(db, Complete(db), erp, erpDraft: erpDraft, salesFirmSync: salesFirmSync, lineLock: lineLock),
            Effects(db),
            new ShipmentLoadsMovementLogService(db.Context),
            Warehouses(),
            NullLogger<ShipmentLoadsRefuseService>.Instance,
            new RefusalTaxDocumentRule(TaxTestServices.Gate(db, erp), TaxTestServices.IssuanceGate(db, erp)),
            new SalesInvoiceNfeReturnBuilder(db, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone),
            erpDraft,
            FiscalReturnGuard(db, erp));

    /// <summary>
    /// Devolução marcada para nota ainda Pendente, como o "Devolver" do documento de saída a grava (GAC-1226 §6.3): a
    /// confirmação dela é o "Confirmar" da tela. Em SAPB1 mantém a natureza da venda.
    /// </summary>
    public static async Task<Guid> CreatePendingTrackedReturnAsync(UnitOfWork db, Guid saleKey, decimal quantity,
        string erp = "STANDALONE")
    {
        var origin = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == saleKey);
        var built = await new SalesInvoiceNfeReturnBuilder(db, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone)
            .BuildAsync(origin, new Dictionary<Guid, decimal> { [origin.Items.Single().Key!.Value] = quantity },
                $"{SalesInvoiceNfeReturnBuilder.ReferenceText(origin)} Motivo: avaria", "tester",
                issuedThroughSap: erp == "SAPB1");

        await Create(db, erp).ExecuteAsync(built, "tester", CommitMode.Deferred, nfeReturn: true);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return built.Key;
    }

    /// <summary>
    /// Recusa <see cref="ShipmentLoadRefusalStatus.Pending"/> do fluxo antigo (até GAC-1226 fatia 2), gravada como a
    /// recusa em dois tempos gravava: uma devolução Pendente com NF-e própria por documento, ligada à recusa, e a carga
    /// recalculada (RefusalPending). Recusa nova não nasce mais assim; estas recusas existem nos bancos implantados e
    /// continuam concluindo pela autorização da NF-e (<see cref="ShipmentLoadRefusalCompleteService"/>) ou pelo
    /// "Cancelar recusa". Os documentos do cenário têm um item só: a quantidade da linha vai inteira para ele.
    /// </summary>
    public static async Task<Guid> RegisterLegacyPendingRefusalAsync(UnitOfWork db, RefusalRequest request)
    {
        var context = db.Context;
        var load = await context.ShipmentLoads.SingleAsync(l => l.Key == request.ShipmentLoadKey);
        var builder = new SalesInvoiceNfeReturnBuilder(db, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone);
        var warehouse = request.DestinationWarehouseCode is { } code ? await Warehouses().GetByIdAsync(code) : null;

        var refusal = new ShipmentLoadRefusal
        {
            ShipmentLoadKey = load.Key,
            Destination = request.Destination,
            DestinationWarehouseCode = warehouse?.Code,
            DestinationWarehouseName = warehouse?.Name,
            Reason = request.Reason.Trim(),
            TransitLossReason = request.Destination == RefusalDestination.TransitLoss ? request.TransitLossReason : null,
            CreatedBy = "tester",
        };
        context.ShipmentLoadRefusals.Add(refusal);
        await db.SaveChangesAsync();

        foreach (var line in request.Lines)
        {
            var origin = await context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == line.SalesInvoiceKey);
            var built = await builder.BuildAsync(
                origin,
                new Dictionary<Guid, decimal> { [origin.Items.Single().Key!.Value] = line.Quantity },
                $"Recusa da carga {load.Code}. {SalesInvoiceNfeReturnBuilder.ReferenceText(origin)} " +
                $"Motivo: {request.Reason.Trim()}",
                "tester");

            await Create(db).ExecuteAsync(built, "tester", CommitMode.Deferred, nfeReturn: true);
            built.ShipmentLoadRefusalKey = refusal.Key;
            await db.SaveChangesAsync();
        }

        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(context, load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();

        return refusal.Key!.Value;
    }

    /// <summary>Cancelamento do documento de saída com as dependências reais do banco.</summary>
    /// <param name="complete">Reavaliação da recusa no cancelamento pós-SEFAZ (2b). <c>null</c> (padrão): sem ela.</param>
    /// <param name="reopen">Estorno da recusa concluída no cancelamento da NF-e. <c>null</c> (padrão): a recusa concluída barra.</param>
    /// <param name="erpDraft">Esboço no ERP (GAC-1226 parte B).</param>
    /// <param name="transaction">Unidade de trabalho do próprio cancelamento; padrão, <paramref name="db"/>.</param>
    public static SalesInvoicesCancelService CancelService(
        UnitOfWork db, ShipmentLoadRefusalCompleteService? complete = null, ShipmentLoadRefusalReopenService? reopen = null,
        IAccountingPostingService? accounting = null, ISalesInvoiceErpDraft? erpDraft = null, IUnitOfWork? transaction = null,
        FinancialDocumentsSalesFirmSyncService? salesFirmSync = null) =>
        new(transaction ?? db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationDeleteForInvoiceService(db),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            NullLogger<SalesInvoicesCancelService>.Instance,
            complete,
            salesFirmSync: salesFirmSync,
            accounting: accounting,
            refusalReopen: reopen,
            erpDraft: erpDraft);

    /// <summary>
    /// Reabertura da recusa concluída: cancelamento da NF-e da devolução ou "Cancelar" da devolução com a nota pendente.
    /// A substituta é criada e confirmada como a recusa cria e confirma as devoluções dela, na regra do modo.
    /// </summary>
    public static ShipmentLoadRefusalReopenService Reopen(IUnitOfWork db, string erp = "STANDALONE",
        IAccountingPostingService? accounting = null, ISalesInvoiceErpDraft? erpDraft = null,
        FinancialDocumentsSalesFirmSyncService? salesFirmSync = null) =>
        new(db, new ShipmentReleasesRecalculateShippedService(db.Context), new ShipmentLoadsMovementLogService(db.Context),
            new SalesInvoiceNfeReturnBuilder(db, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone), Create((UnitOfWork)db, erp),
            ConfirmService(db, Complete(db), erp, accounting, erpDraft, salesFirmSync),
            new RefusalTaxDocumentRule(TaxTestServices.Gate(db, erp), TaxTestServices.IssuanceGate(db, erp)));

    /// <summary>"Cancelar recusa" (spec 2026-10-09 §5.4).</summary>
    public static ShipmentLoadsCancelRefusalService CancelRefusalService(UnitOfWork db) =>
        new(db, CancelService(db), new ShipmentLoadsMovementLogService(db.Context),
            NullLogger<ShipmentLoadsCancelRefusalService>.Instance);

    /// <summary>O que o retorno da SEFAZ faz: grava Autorizada e confirma em transação própria (Auto).</summary>
    /// <param name="confirm">Padrão: <see cref="ConfirmService"/> do mesmo banco.</param>
    public static async Task AuthorizeAndConfirmAsync(UnitOfWork db, Guid returnKey, SalesInvoicesConfirmService? confirm = null)
    {
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == returnKey);
        invoice.NfeStatus = NfeStatus.Authorized;
        await db.SaveChangesAsync();

        await (confirm ?? ConfirmService(db)).ExecuteAsync(returnKey, "tester");
    }
}
