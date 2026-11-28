using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using UsageService = SiagroB1.Application.Services.UsageService;
using SiagroB1.Application.Services.ShipmentBilling;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// Faturamento de carga em SAPB1 com filial ligada à emissão pelo Siagro (GAC-1226 parte B, B9): carga, contrato
/// com complemento fiscal, filial com sequência e depósito do SAP, caminhão com UF, Service Layer de mentira e o
/// registro de pedidos gravando por outro escopo de DI sobre o mesmo banco InMemory.
/// </summary>
public sealed class SapDraftBillingScenario : IDisposable
{
    public const string CardCode = "C0001";
    public const string Carrier = "F004702";
    public const int DraftEntry = 131416;
    public const decimal Quantity = 40_000m;
    public const decimal Price = 90m;

    private readonly string _dbName = "sap-draft-" + Guid.NewGuid();
    private readonly ServiceProvider _scopes;

    public SapDraftBillingScenario()
    {
        Db = TestDb.CreateUnitOfWork(_dbName);

        var services = new ServiceCollection();
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddDbContext<AppDbContext>(o => o
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        _scopes = services.BuildServiceProvider();

        Log = new SapDocumentRequestLog(_scopes.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
    }

    public UnitOfWork Db { get; }
    public string DatabaseName => _dbName;
    public FakeSapServiceLayerClient Sap { get; } = new();
    public SapDocumentRequestLog Log { get; }
    public RecordingUnitOfWork? Recorder { get; private set; }

    public ShipmentLoad Load { get; private set; } = null!;
    public SalesContract Contract { get; private set; } = null!;
    public SalesShipmentRelease Release { get; private set; } = null!;

    public void Dispose() => _scopes.Dispose();

    /// <summary>Total que o documento terá (o SAPB1 não calcula imposto no Siagro).</summary>
    public static decimal Total => Quantity * Price;

    public static SapDocumentResult SapDraft(decimal docTotal, int entry = DraftEntry) =>
        new(entry, null, docTotal, null, null, [new SapDocumentLineResult("RTS-0001", "5502")]);

    public async Task SeedAsync(bool linkedBranch = true)
    {
        Load = new ShipmentLoad
        {
            Key = Guid.NewGuid(), Code = "CG000007", BranchCode = "01", ItemCode = "SOJA", ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG", TruckCode = "ABC1D23", CarrierCardCode = Carrier,
            CarrierName = "TRANSPORTES YOKOTOBI LTDA", TotalQuantity = 90_000m, Status = ShipmentLoadStatus.Open,
        };
        Contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000_000m, cardCode: CardCode);
        Release = SalesContractsAllocationTestSupport.NewRelease(Contract.Key, released: 1_000_000m);

        Db.Context.ShipmentLoads.Add(Load);
        Db.Context.SalesContracts.Add(Contract);
        Db.Context.SalesShipmentReleases.Add(Release);
        Db.Context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R1", CardCode = CardCode, ItemCode = "SOJA", UnitOfMeasureCode = "KG",
            WarehouseCode = "ARM01", BranchCode = "01", TruckCode = "ABC1D23", GrossWeight = 90_000m, NetWeight = 90_000m,
            TransactionType = StorageTransactionType.SalesShipment, TransactionStatus = StorageTransactionsStatus.Confirmed,
            ShipmentLoadKey = Load.Key,
        });
        Db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "RS", IssuesNfe = linkedBranch,
            SapNfSequenceCode = 44, SapWarehouseCode = "02",
        });
        Db.Context.States.Add(new State { Code = "PR", Name = "PARANA", Abbreviation = "PR" });
        Db.Context.Trucks.Add(new Truck { Code = "ABC1D23", Model = "SCANIA", StateKey = "PR" });
        await Db.SaveChangesAsync();

        var usage = await new UsageService(Db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "Venda", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102",
        });
        Db.Context.SalesContractFiscalComplements.Add(new SalesContractFiscalComplement
        {
            SalesContractKey = Contract.Key, UsageCode = usage.Code, PaymentConditionCode = 1,
        });
        await Db.SaveChangesAsync();
    }

    public SalesInvoice Invoice(string cardCode = CardCode, TaxDocumentKind kind = TaxDocumentKind.Nfe)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = cardCode, BranchCode = "01", ShipmentLoadKey = Load.Key,
            TruckingCompanyCode = Carrier, TruckCode = "ABC1D23", InvoiceStatus = InvoiceStatus.Pending,
            InvoiceType = SalesInvoiceType.Normal, TaxDocumentKind = kind,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = Quantity, UnitPrice = Price,
            SalesContractKey = Contract.Key, SalesShipmentReleaseKey = Release.Key,
        });
        return invoice;
    }

    /// <summary>Busca da nota pelo OINV.draftKey (R24) entregue aos serviços; nula = como antes (sem a segunda fonte).</summary>
    public SapInvoiceDraftKeyLookup? DraftKeyLookup { get; set; }

    public SapSalesInvoiceDraftService DraftService(IUnitOfWork db, string erp = "SAPB1",
        Application.Services.Nfe.NfeNumberReservationService? emissionLock = null) =>
        new(db, TaxTestServices.IssuanceGate(Db, erp), Sap, Log, NullLogger<SapSalesInvoiceDraftService>.Instance, emissionLock,
            draftKeyLookup: DraftKeyLookup);

    public ShipmentBillingCreateSalesInvoiceService Billing(bool failCommit = false, string erp = "SAPB1", bool withDraft = true)
    {
        Recorder = new RecordingUnitOfWork(Db, failCommit);
        var usages = new UsageService(Db, NullLogger<UsageService>.Instance);
        IBusinessPartnerService partners = new FakeBusinessPartnerService(
            names: new Dictionary<string, string> { [CardCode] = "CLIENTE TESTE", ["C0002"] = "OUTRO CLIENTE" },
            states: new Dictionary<string, string> { [CardCode] = "RS", ["C0002"] = "PR" });

        return new ShipmentBillingCreateSalesInvoiceService(
            Recorder,
            new SalesInvoicesCreateService(
                Db, partners,
                new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
                new FakeDocNumberSequenceService(),
                new SalesInvoicesUsageGuardService(usages, TestConfiguration.Erp(erp), TaxTestServices.IssuanceGate(Db, erp)),
                new SalesInvoicesCfopResolveService(Db, usages, partners),
                TaxTestServices.InactiveApply(Db),
                TaxTestServices.FiscalComplement(Db, erp), NullLogger<SalesInvoicesCreateService>.Instance),
            new ShipmentBillingTransactionGuardService(Db.Context),
            new SalesShipmentReleaseMovementGuardService(Db.Context),
            new SalesShipmentReleasesRecalculateShippedService(Db.Context),
            new SalesContractsAllocationCreateService(Db, new SalesContractsFixedVolumeService(Db.Context)),
            new ShipmentLoadsBillingGuardService(Db.Context),
            new ShipmentLoadsRecalculateInvoicedService(Db, new ShipmentLoadsChangeLogService(Db.Context)),
            new ShipmentLoadsMovementLogService(Db.Context),
            NullLogger<ShipmentBillingCreateSalesInvoiceService>.Instance,
            configuration: TestConfiguration.Erp(erp),
            erpDraft: withDraft ? DraftService(Recorder, erp) : null);
    }

    /// <summary>Pedidos ao SAP lidos por um contexto novo (o do registro é de outro escopo).</summary>
    public async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_dbName));
        return await context.SapDocumentRequests.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    /// <summary>
    /// Protocolo da transação (o InMemory não desfaz nada): Begin/Commit/Rollback na ordem em que ocorreram.
    /// Com <c>failCommit</c>, o commit lança — a falha entre a resposta do SAP e o commit.
    /// </summary>
    public sealed class RecordingUnitOfWork(UnitOfWork inner, bool failCommit = false) : IUnitOfWork
    {
        public List<string> Log { get; } = [];
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() { Log.Add("Begin"); return inner.BeginTransactionAsync(); }

        public Task CommitAsync()
        {
            Log.Add("Commit");
            return failCommit ? throw new InvalidOperationException("Falha simulada no commit.") : inner.CommitAsync();
        }

        public Task RollbackAsync() { Log.Add("Rollback"); return inner.RollbackAsync(); }
        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }
}
