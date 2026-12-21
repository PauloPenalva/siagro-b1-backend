using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// Cenário compartilhado da cobertura fiscal (GAC-1226, tarefas 3 a 12): SAPB1 com a cobertura ligada desde
/// 01/12/2026, contratos de venda fixos <c>CV000045</c> (R$ 2,00/kg) e <c>CV000046</c> (R$ 2,10/kg), carga com
/// transportadora e produto <see cref="Product"/> em KG. O contexto já leva o
/// <see cref="FiscalCoverageSyncInterceptor"/>: toda gravação passa por ele, como no container.
/// Para conferir o que foi gravado, use <see cref="LinksAsync"/> (contexto novo, sem change tracker).
/// </summary>
public sealed class FiscalCoverageSeed
{
    public const string Product = "100001";
    public const string Customer = "C0001";
    public const string Carrier = "T-001";
    public const string BagUnit = "SC60";
    public static readonly DateTime StartDate = new(2026, 12, 1);
    public static readonly DateTime InvoiceDate = new(2026, 12, 10);

    private int _number;

    private FiscalCoverageSeed(UnitOfWork db, string databaseName, bool isStandalone)
    {
        Db = db;
        DatabaseName = databaseName;
        IsStandalone = isStandalone;
    }

    public UnitOfWork Db { get; }
    public string DatabaseName { get; }
    public bool IsStandalone { get; }
    public SalesContract Contract45 { get; private set; } = null!;
    public SalesContract Contract46 { get; private set; } = null!;
    public ShipmentLoad Load { get; private set; } = null!;

    /// <param name="coverageEnabled">"Cobertura fiscal ligada" na configuração SAP.</param>
    /// <param name="isStandalone">Modo do ERP passado ao interceptor (STANDALONE nunca gera vínculo).</param>
    public static async Task<FiscalCoverageSeed> CreateAsync(bool coverageEnabled = true, bool isStandalone = false)
    {
        var name = Guid.NewGuid().ToString();
        var seed = new FiscalCoverageSeed(TestDb.CreateUnitOfWork(name, new FiscalCoverageSyncInterceptor(isStandalone)), name, isStandalone);
        var context = seed.Db.Context;

        context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            FiscalCoverageEnabled = coverageEnabled,
            FiscalCoverageStartDate = StartDate,
        });

        seed.Contract45 = Contract("CV000045", 2.00m);
        seed.Contract46 = Contract("CV000046", 2.10m);
        context.SalesContracts.AddRange(seed.Contract45, seed.Contract46);

        seed.Load = new ShipmentLoad
        {
            Key = Guid.NewGuid(), Code = "CG000001", BranchCode = "01", ItemCode = Product, ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG", TruckCode = "ABC-1D23", CarrierCardCode = Carrier,
            CarrierName = "TRANSPORTADORA TESTE LTDA", TotalQuantity = 100_000m, Status = ShipmentLoadStatus.Open,
        };
        context.ShipmentLoads.Add(seed.Load);

        await seed.Db.SaveChangesAsync();
        return seed;
    }

    /// <summary>Contexto novo sobre a mesma base, com o interceptor: change tracker limpo, sem fixup de navegação.</summary>
    public UnitOfWork NewDb() => TestDb.CreateUnitOfWork(DatabaseName, new FiscalCoverageSyncInterceptor(IsStandalone));

    /// <summary>Vínculos gravados, lidos num contexto novo.</summary>
    public async Task<List<FiscalCoverageLink>> LinksAsync()
    {
        var db = NewDb();
        return await db.Context.FiscalCoverageLinks.AsNoTracking().OrderBy(l => l.CreatedAt).ThenBy(l => l.Quantity).ToListAsync();
    }

    /// <summary>Estorno da confirmação pelo serviço real, em contexto novo.</summary>
    public Task ReverseConfirmationAsync(Guid invoiceKey, string userName)
    {
        var db = NewDb();
        return new Services.SalesInvoices.SalesInvoicesReverseConfirmService(db,
            new Services.SalesContracts.SalesContractsAllocationDeleteForInvoiceService(db),
            new Services.ShipmentReleases.ShipmentReleasesRecalculateShippedService(db.Context),
            new Services.ShipmentLoads.ShipmentLoadsBalanceHookService(db.Context, new Services.ShipmentLoads.ShipmentLoadsMovementLogService(db.Context)),
            new Services.ShipmentLoads.ShipmentLoadsClosureHookService(db.Context, new Services.ShipmentLoads.ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Commons.Resources.Resource>()).ExecuteAsync(invoiceKey, userName);
    }

    /// <summary>Confirmação pelo serviço real, em contexto novo.</summary>
    public Task ConfirmAsync(Guid invoiceKey, string userName) =>
        NfeLoadRefusalTestSeed.ConfirmService(NewDb()).ExecuteAsync(invoiceKey, userName);

    /// <summary>Cancelamento comum pelo serviço real, em contexto novo.</summary>
    public Task CancelAsync(Guid invoiceKey, string userName) =>
        SalesInvoices.SalesInvoicesCancelServiceTests.Service(NewDb()).ExecuteAsync(invoiceKey, userName);

    /// <summary>Fator do saco de 60 kg no complemento do produto.</summary>
    public async Task AddBagFactorAsync()
    {
        Db.Context.ItemComplements.Add(new ItemComplement
        {
            ItemCode = Product, CommercialUnitOfMeasureCode = BagUnit, CommercialFactor = 60m,
        });
        await Db.SaveChangesAsync();
    }

    /// <summary>
    /// Documento de saída Normal da carga, já Confirmado, com uma linha de <paramref name="kg"/> kg ao preço do contrato
    /// e a alocação de faturamento no contrato, gravados juntos (como a confirmação faz). <paramref name="configure"/>
    /// ajusta documento e linha antes da gravação (unidade, data, tipo de nota...).
    /// </summary>
    public async Task<SalesInvoice> InvoiceAsync(decimal kg, SalesContract contract, NfeStatus nfeStatus = NfeStatus.None,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var invoice = NewInvoice(SalesInvoiceType.Normal, kg, nfeStatus);
        invoice.ShipmentLoadKey = Load.Key;
        var item = NewLine(kg, contract.Price, contract);
        invoice.AddItem(item);
        configure?.Invoke(invoice, item);

        Db.Context.SalesInvoices.Add(invoice);
        Db.Context.SalesContractsAllocations.Add(NewAllocation(item, contract, item.Quantity, SalesContractAllocationOrigin.Billing));
        await Db.SaveChangesAsync();
        return invoice;
    }

    /// <summary>
    /// Devolução (recusa) de <paramref name="kg"/> kg da linha única de <paramref name="origin"/>, Confirmada, marcada
    /// para nota e ainda sem ela, com a alocação negativa no contrato da origem, gravadas juntas.
    /// </summary>
    public async Task<SalesInvoice> ReturnAsync(SalesInvoice origin, decimal kg, Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var originItem = origin.Items.Single();
        var contract = originItem.SalesContractKey == Contract46.Key ? Contract46 : Contract45;

        var invoice = NewInvoice(SalesInvoiceType.Return, kg, NfeStatus.None);
        invoice.SalesInvoiceOriginKey = origin.Key;
        invoice.IsNfeReturn = true;
        var item = NewLine(kg, originItem.UnitPrice, contract);
        item.SalesInvoiceItemOriginKey = originItem.Key;
        invoice.AddItem(item);
        configure?.Invoke(invoice, item);

        Db.Context.SalesInvoices.Add(invoice);
        Db.Context.SalesContractsAllocations.Add(NewAllocation(item, contract, -item.Quantity, SalesContractAllocationOrigin.Return));
        await Db.SaveChangesAsync();
        return invoice;
    }

    private static SalesContract Contract(string code, decimal price) => new()
    {
        Key = Guid.NewGuid(), Code = code, BranchCode = "01", CardCode = Customer, ItemCode = Product,
        UnitOfMeasureCode = "KG", HarvestSeasonCode = "26/27", Volume = 500_000m, TotalVolume = 500_000m, Price = price,
        Type = ContractType.Fixed, Status = ContractStatus.Approved,
        DeliveryStartDate = new DateTime(2026, 12, 1), DeliveryEndDate = new DateTime(2027, 3, 31),
    };

    /// <summary>Documento Confirmado de NF-e, sem linhas, na data padrão; número sequencial do cenário.</summary>
    public SalesInvoice NewInvoice(SalesInvoiceType type, decimal kg, NfeStatus nfeStatus = NfeStatus.None) => new()
    {
        Key = Guid.NewGuid(), BranchCode = "01", CardCode = Customer, CardName = "CLIENTE TESTE LTDA",
        InvoiceType = type, InvoiceStatus = InvoiceStatus.Confirmed, InvoiceNumber = $"{++_number:D9}",
        InvoiceDate = InvoiceDate, GrossWeight = kg, NetWeight = kg, TruckingCompanyCode = Carrier,
        TruckCode = "ABC-1D23", TaxDocumentKind = TaxDocumentKind.Nfe, NfeStatus = nfeStatus,
    };

    /// <summary>Linha do produto em KG no contrato.</summary>
    public static SalesInvoiceItem NewLine(decimal quantity, decimal unitPrice, SalesContract contract) => new()
    {
        Key = Guid.NewGuid(), ItemCode = Product, ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG",
        Quantity = quantity, UnitPrice = unitPrice, SalesContractKey = contract.Key,
    };

    /// <summary>Alocação do item no contrato, dona da diferença de entrega.</summary>
    public static SalesContractAllocation NewAllocation(SalesInvoiceItem item, SalesContract contract, decimal volume,
        SalesContractAllocationOrigin origin) => new()
    {
        Key = Guid.NewGuid(), SalesContractKey = contract.Key, SalesInvoiceItemKey = item.Key!.Value, Volume = volume,
        InvoiceUnitPrice = item.UnitPrice, ContractPrice = contract.Price, Origin = origin, OwnsDeliveryDifference = true,
    };
}
