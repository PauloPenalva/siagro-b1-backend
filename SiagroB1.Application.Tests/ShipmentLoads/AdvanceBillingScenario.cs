using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentBilling;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// NF antecipada pela carga planejada (GAC-1226, tarefa 8): SAPB1 com a cobertura e a emissão antecipada ligadas, carga
/// <c>CG000001</c> planejada (sem romaneio) com placa, motorista e transportadora, e a liberação <see cref="Release"/>
/// em "Contratos Planejados" com <see cref="Planned"/> kg. Todo contexto leva o interceptor da cobertura e o
/// <see cref="RowVersionInterceptor"/>, para a concorrência da carga valer como no SQL Server.
/// </summary>
public sealed class AdvanceBillingScenario
{
    public const string CardCode = "C0001";
    public const string Carrier = "F004702";
    public const string Truck = "ABC1D23";
    public const decimal Planned = 40_000m;
    public const decimal Price = 2m;

    private AdvanceBillingScenario(string databaseName, string erp)
    {
        DatabaseName = databaseName;
        Erp = erp;
        Db = NewDb();
    }

    public string DatabaseName { get; }
    public string Erp { get; }
    public UnitOfWork Db { get; }
    public ShipmentLoad Load { get; private set; } = null!;
    public SalesContract Contract { get; private set; } = null!;
    public SalesShipmentRelease Release { get; private set; } = null!;

    /// <summary>Liberação do mesmo contrato que NÃO está nos Contratos Planejados da carga.</summary>
    public SalesShipmentRelease OtherRelease { get; private set; } = null!;

    public static async Task<AdvanceBillingScenario> CreateAsync(
        bool advanceEnabled = true, bool coverageEnabled = true, string erp = "SAPB1", decimal? planned = Planned)
    {
        var scenario = new AdvanceBillingScenario(Guid.NewGuid().ToString(), erp);
        var context = scenario.Db.Context;

        context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            FiscalCoverageEnabled = coverageEnabled,
            FiscalCoverageStartDate = new DateTime(2026, 12, 1),
            AdvanceBillingEnabled = advanceEnabled,
        });
        context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "RS" });

        scenario.Contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000_000m, price: Price, cardCode: CardCode);
        scenario.Release = SalesContractsAllocationTestSupport.NewRelease(scenario.Contract.Key, released: 1_000_000m);
        scenario.OtherRelease = SalesContractsAllocationTestSupport.NewRelease(scenario.Contract.Key, released: 1_000_000m);
        context.SalesContracts.Add(scenario.Contract);
        context.SalesShipmentReleases.AddRange(scenario.Release, scenario.OtherRelease);

        scenario.Load = new ShipmentLoad
        {
            Key = Guid.NewGuid(), Code = "CG000001", BranchCode = "01", ItemCode = "SOJA", ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG", TruckCode = Truck, TruckDriverCode = "M001", TruckDriverName = "JOAO DA SILVA",
            CarrierCardCode = Carrier, CarrierName = "TRANSPORTES TESTE LTDA", WarehouseCode = "ARM01",
            LoadDate = new DateTime(2026, 12, 15), Status = ShipmentLoadStatus.Planned,
        };
        context.ShipmentLoads.Add(scenario.Load);

        context.ShipmentLoadsPlannedSalesContracts.Add(new ShipmentLoadPlannedSalesContract
        {
            Key = Guid.NewGuid(), ShipmentLoadKey = scenario.Load.Key, ContractKey = scenario.Contract.Key,
            SalesShipmentReleaseKey = scenario.Release.Key, PlannedQuantity = planned, CreatedBy = "tester",
        });

        await scenario.Db.SaveChangesAsync();
        return scenario;
    }

    /// <summary>Contexto novo sobre a mesma base; <paramref name="extra"/> entra depois dos dois interceptores.</summary>
    public UnitOfWork NewDb(IInterceptor? extra = null)
    {
        var interceptors = new List<IInterceptor> { new FiscalCoverageSyncInterceptor(Erp != "SAPB1"), new RowVersionInterceptor() };
        if (extra is not null) interceptors.Insert(0, extra);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(DatabaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .Options;

        return new UnitOfWork(new AppDbContext(options));
    }

    /// <summary>Contexto sem rastreador e sem interceptor, para conferir o que foi gravado.</summary>
    public AppDbContext Read() => new(TestDb.Options(DatabaseName));

    /// <param name="billingDb">Só o do serviço de faturamento (ex.: um que grava Begin/Commit/Rollback); os de dentro
    /// usam <paramref name="db"/>.</param>
    /// <param name="liveCheck">Consulta na hora ao SAP e ao add-on (GAC-1226 §8, tarefa 12).</param>
    public ShipmentBillingCreateSalesInvoiceService Billing(UnitOfWork? db = null, ISalesInvoiceErpDraft? erpDraft = null,
        IUnitOfWork? billingDb = null, IFiscalDocumentLiveCheck? liveCheck = null)
    {
        db ??= Db;
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        IBusinessPartnerService partners = new FakeBusinessPartnerService(
            names: new Dictionary<string, string> { [CardCode] = "CLIENTE TESTE", [Carrier] = "TRANSPORTES TESTE LTDA" },
            states: new Dictionary<string, string> { [CardCode] = "RS" });
        var config = TestConfiguration.Erp(Erp);

        return new ShipmentBillingCreateSalesInvoiceService(
            billingDb ?? db,
            new SalesInvoicesCreateService(
                db, partners,
                new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
                new FakeDocNumberSequenceService(),
                new SalesInvoicesUsageGuardService(usages),
                new SalesInvoicesCfopResolveService(db, usages, partners),
                TaxTestServices.InactiveApply(db),
                TaxTestServices.FiscalComplement(db, Erp), NullLogger<SalesInvoicesCreateService>.Instance),
            new ShipmentBillingTransactionGuardService(db.Context),
            new SalesShipmentReleaseMovementGuardService(db.Context),
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBillingGuardService(db.Context, config),
            new ShipmentLoadsRecalculateInvoicedService(db, new ShipmentLoadsChangeLogService(db.Context)),
            new ShipmentLoadsMovementLogService(db.Context),
            NullLogger<ShipmentBillingCreateSalesInvoiceService>.Instance,
            configuration: config,
            erpDraft: erpDraft,
            liveCheck: liveCheck);
    }

    /// <summary>Documento de saída da carga como a tela manda: liberação planejada, transportadora da carga.</summary>
    public SalesInvoice Invoice(decimal quantity, Guid? releaseKey = null)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = CardCode, BranchCode = "01", ShipmentLoadKey = Load.Key,
            TruckingCompanyCode = Carrier, TruckCode = Truck, InvoiceDate = new DateTime(2026, 12, 16),
            GrossWeight = quantity, NetWeight = quantity, InvoiceStatus = InvoiceStatus.Pending,
            InvoiceType = SalesInvoiceType.Normal, TaxDocumentKind = TaxDocumentKind.Nfe,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = quantity, UnitPrice = Price,
            SalesContractKey = Contract.Key, SalesShipmentReleaseKey = releaseKey ?? Release.Key,
        });
        return invoice;
    }

    /// <summary>Fatura <paramref name="quantity"/> pela carga, num contexto novo.</summary>
    public async Task<SalesInvoice> BillAsync(decimal quantity, Guid? releaseKey = null)
    {
        var invoice = Invoice(quantity, releaseKey);
        await Billing(NewDb()).ExecuteAsync(invoice, "tester");
        return invoice;
    }

    /// <summary>Muda a carga (ou a configuração) direto na base, num contexto novo.</summary>
    public async Task ChangeAsync(Action<AppDbContext, ShipmentLoad> change)
    {
        var db = NewDb();
        var load = await db.Context.ShipmentLoads.SingleAsync(l => l.Key == Load.Key);
        change(db.Context, load);
        await db.SaveChangesAsync();
    }

    /// <summary>Romaneio de embarque Confirmado vinculado à carga, com o total da carga acompanhando.</summary>
    public async Task ShipAsync(decimal grossWeight)
    {
        var db = NewDb();
        db.Context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R" + Guid.NewGuid().ToString("N")[..6], CardCode = CardCode, ItemCode = "SOJA",
            UnitOfMeasureCode = "KG", WarehouseCode = "ARM01", BranchCode = "01", TruckCode = Truck,
            GrossWeight = grossWeight, NetWeight = grossWeight, TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Confirmed, ShipmentLoadKey = Load.Key,
        });
        var load = await db.Context.ShipmentLoads.SingleAsync(l => l.Key == Load.Key);
        load.TotalQuantity += grossWeight;
        await db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
    }

    public async Task<ShipmentLoad> LoadAsync()
    {
        await using var context = Read();
        return await context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == Load.Key);
    }
}
