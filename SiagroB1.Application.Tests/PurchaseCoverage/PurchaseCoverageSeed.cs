using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.PurchaseFiscalReconciliations;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// Cenário da cobertura fiscal de compra (GAC-1226 A1) sobre <see cref="FiscalReconciliationSeed"/>: SAPB1, cobertura de
/// venda e de compra ligadas (início 01/12/2026), fornecedor F0001, produto SOJA e os contratos aprovados PC-1 e PC-2.
/// A NF padrão tem uma linha de 30.000 kg a R$ 2,00 = R$ 60.000,00.
/// </summary>
internal sealed class PurchaseCoverageSeed
{
    public const string Supplier = FiscalReconciliationSeed.Supplier;
    public const string Product = FiscalReconciliationSeed.Product;
    public static readonly DateTime StartDate = new(2026, 12, 1);

    private readonly FiscalReconciliationSeed _base;
    private readonly string _databaseName;

    public UnitOfWork Db => _base.Db;
    public PurchaseContract Contract1 { get; private set; } = null!;
    public PurchaseContract Contract2 { get; private set; } = null!;
    public PurchaseCoverageSettings Settings => PurchaseCoverageSettings.TryRead(Db.Context, isSapB1: true)!;

    private PurchaseCoverageSeed(FiscalReconciliationSeed seed, string databaseName)
    {
        _base = seed;
        _databaseName = databaseName;
    }

    public static async Task<PurchaseCoverageSeed> CreateAsync(bool requireSameItem = true)
    {
        var name = Guid.NewGuid().ToString();
        var seed = new PurchaseCoverageSeed(await FiscalReconciliationSeed.CreateAsync(TestDb.CreateUnitOfWork(name)), name);
        seed.Db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = true, PurchaseCoverageStartDate = StartDate,
            CoverageRequireSameItem = requireSameItem,
        });
        await seed.Db.SaveChangesAsync();
        seed.Contract1 = await seed._base.AddContractAsync("PC-1");
        seed.Contract2 = await seed._base.AddContractAsync("PC-2");
        return seed;
    }

    /// <summary>Contexto novo sobre o mesmo banco (change tracker limpo, como outro escopo de DI). Quem pede descarta.</summary>
    public AppDbContext FreshContext() => new(TestDb.Options(_databaseName));

    /// <summary>
    /// Unidade de trabalho nova sobre o mesmo banco com o <see cref="PurchaseFiscalReconciliationCleanupInterceptor"/>
    /// plugado (SAPB1 por padrão): a mutação feita nela passa pelo interceptor sem o fixup do contexto da semeadura.
    /// </summary>
    public UnitOfWork NewDb(bool isStandalone = false) =>
        TestDb.CreateUnitOfWork(_databaseName, new PurchaseFiscalReconciliationCleanupInterceptor(isStandalone));

    /// <summary>NF de terceiro com uma linha. Padrão: confirmada, 30.000 kg.</summary>
    public Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> AddThirdPartyInvoiceAsync(
        decimal quantity = 30_000m, string unit = "KG", InvoiceStatus status = InvoiceStatus.Confirmed,
        PurchaseInvoiceType type = PurchaseInvoiceType.Normal, string itemCode = Product, string cardCode = Supplier) =>
        _base.AddInvoiceAsync(quantity, unit, type, cardCode, status: status, itemCode: itemCode);

    /// <summary>NF comum de terceiro: só a regra do produtor falsada no resolvedor a faz valer como NF de produtor.</summary>
    public Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> AddProducerInvoiceAsync(decimal quantity = 30_000m) =>
        _base.AddInvoiceAsync(quantity);

    /// <summary>Contranota própria da NF do produtor, com a linha apontando para a linha dela.</summary>
    public async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> AddCounterNoteAsync(
        PurchaseInvoice producer, PurchaseInvoiceItem producerLine, InvoiceStatus status = InvoiceStatus.Confirmed,
        NfeStatus nfeStatus = NfeStatus.None)
    {
        var (note, line) = await _base.AddInvoiceAsync(producerLine.Quantity, producerLine.UnitOfMeasureCode ?? "KG",
            status: status, producerInvoiceKey: producer.Key, issuerType: DocumentIssuerType.Own);
        note.NfeStatus = nfeStatus;
        line.ProducerInvoiceItemKey = producerLine.Key;
        await Db.SaveChangesAsync();
        return (note, line);
    }

    /// <summary>Romaneio alocado no contrato (a alocação tem o volume líquido inteiro); sem contrato, nasce sem alocação.</summary>
    public Task<StorageTransaction> AddTransactionAsync(PurchaseContract? contract, decimal net = 30_000m,
        StorageTransactionType type = StorageTransactionType.Purchase) =>
        _base.AddTransactionAsync(net, type, contract);

    /// <summary>Vínculo de compra gravado direto (sem serviço): Active por padrão.</summary>
    public async Task<FiscalCoverageLink> AddLinkAsync(PurchaseInvoiceItem line, PurchaseContract contract, decimal quantity,
        decimal amount, StorageTransaction? transaction = null, FiscalCoverageStatus status = FiscalCoverageStatus.Active,
        FiscalCoverageKind kind = FiscalCoverageKind.Invoice)
    {
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key,
            PurchaseContractKey = contract.Key, StorageTransactionKey = transaction?.Key, Quantity = quantity, Amount = amount,
            Kind = kind, Status = status, CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        Db.Context.FiscalCoverageLinks.Add(link);
        await Db.SaveChangesAsync();
        return link;
    }

    /// <summary>
    /// NF mãe de entrega futura (GAC-1226 parte B) de <paramref name="quantity"/> kg a R$ 2,00, vinculada inteira ao contrato
    /// (só de contrato, <c>FutureDeliveryInvoice</c>).
    /// </summary>
    public async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line, FiscalCoverageLink Link)> AddLinkedMotherAsync(
        PurchaseContract contract, decimal quantity, FiscalCoverageStatus status = FiscalCoverageStatus.Active)
    {
        var (invoice, line) = await AddThirdPartyInvoiceAsync(quantity);
        invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        return (invoice, line, await AddLinkAsync(line, contract, quantity, quantity * 2m, status: status,
            kind: FiscalCoverageKind.FutureDeliveryInvoice));
    }

    /// <summary>Remessa da NF mãe, de <paramref name="quantity"/> kg a R$ 2,00, ainda sem vínculo.</summary>
    public async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> AddRemittanceAsync(PurchaseInvoice mother, decimal quantity)
    {
        var (invoice, line) = await AddThirdPartyInvoiceAsync(quantity);
        invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
        invoice.PurchaseInvoiceOriginKey = mother.Key;
        await Db.SaveChangesAsync();
        return (invoice, line);
    }

    /// <summary>Vínculo da conciliação ANTIGA (PURCHASE_FISCAL_RECONCILIATIONS), gravado direto.</summary>
    public Task<PurchaseFiscalReconciliation> AddReconciliationAsync(
        PurchaseInvoiceItem line, StorageTransaction transaction, decimal quantity) =>
        _base.LinkAsync(line, transaction, quantity);

    public async Task<PurchaseCoveragePlan> AddPlanAsync(PurchaseInvoiceItem line, PurchaseContract contract, decimal quantity, decimal amount)
    {
        var plan = new PurchaseCoveragePlan
        {
            Key = Guid.NewGuid(), PurchaseInvoiceItemKey = line.Key!.Value, PurchaseContractKey = contract.Key,
            Quantity = quantity, Amount = amount, CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        Db.Context.PurchaseCoveragePlans.Add(plan);
        await Db.SaveChangesAsync();
        return plan;
    }

    /// <summary>Os vínculos de compra gravados (inclusive estornados), lidos de um contexto novo.</summary>
    public async Task<List<FiscalCoverageLink>> ReadLinksAsync()
    {
        await using var fresh = FreshContext();
        return await fresh.FiscalCoverageLinks.AsNoTracking().Where(l => l.Side == FiscalCoverageSide.Purchase).ToListAsync();
    }
}
