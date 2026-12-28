using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>
/// Entrega futura na compra (GAC-1226 parte B) sobre <see cref="PurchaseCoverageSeed"/>: fornecedor F0001 (CNPJ
/// alfanumérico), F0002 com o mesmo CNPJ mascarado, F0003 de outro CNPJ que só difere numa LETRA, e os serviços do Documento
/// de Entrada com as regras ligadas.
/// </summary>
internal sealed class PurchaseFutureDeliverySeed
{
    public const string Supplier = PurchaseCoverageSeed.Supplier;
    public const string SameTaxIdSupplier = "F0002";
    public const string OtherSupplier = "F0003";
    public const string NoTaxIdSupplier = "F0004";
    public const string Product = PurchaseCoverageSeed.Product;

    /// <summary>Regra do produtor sem SAP: decide pelo valor dado.</summary>
    internal sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private readonly PurchaseCoverageSeed _seed;

    public UnitOfWork Db => _seed.Db;
    public PurchaseCoverageSeed Coverage => _seed;
    public string Erp { get; set; } = "SAPB1";
    public bool Producer { get; set; }
    public FakeNfeNumberReservationService Locks { get; } = new() { NonReentrant = true };

    public FakeBusinessPartnerService Partners { get; } = new(
        names: new() { [Supplier] = "F1", [SameTaxIdSupplier] = "F2", [OtherSupplier] = "F3", [NoTaxIdSupplier] = "F4" },
        taxIds: new() { [Supplier] = "12ABC34501DE35", [SameTaxIdSupplier] = "12.abc.345/01DE-35", [OtherSupplier] = "12XYZ34501DE35" });

    private PurchaseFutureDeliverySeed(PurchaseCoverageSeed seed) => _seed = seed;

    public static async Task<PurchaseFutureDeliverySeed> CreateAsync() => new(await PurchaseCoverageSeed.CreateAsync());

    public async Task TurnOffAsync()
    {
        (await Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await Db.SaveChangesAsync();
    }

    public PurchaseFutureDeliveryRules Rules() =>
        new(Db, TestConfiguration.Erp(Erp), Partners, new FakeRuralProducerRule(Producer), Locks);

    // --- documentos gravados direto ---

    public async Task<PurchaseInvoice> AddAsync(PurchaseFutureDeliveryRole role, InvoiceStatus status = InvoiceStatus.Confirmed,
        string cardCode = Supplier, string itemCode = Product, Guid? mother = null,
        PurchaseInvoiceType type = PurchaseInvoiceType.Normal, Action<PurchaseInvoice>? change = null)
    {
        var (invoice, _) = await _seed.AddThirdPartyInvoiceAsync(status: status, type: type, itemCode: itemCode, cardCode: cardCode);
        invoice.FutureDeliveryRole = role;
        invoice.PurchaseInvoiceOriginKey = mother;
        change?.Invoke(invoice);
        await Db.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();
        return invoice;
    }

    public Task<PurchaseInvoice> AddMotherAsync(InvoiceStatus status = InvoiceStatus.Confirmed, string cardCode = Supplier,
        Action<PurchaseInvoice>? change = null) =>
        AddAsync(PurchaseFutureDeliveryRole.Mother, status, cardCode, change: change);

    public Task<PurchaseInvoice> AddRemittanceAsync(Guid? mother, InvoiceStatus status = InvoiceStatus.Pending) =>
        AddAsync(PurchaseFutureDeliveryRole.Remittance, status, mother: mother);

    // --- corpos da API ---

    public static PurchaseInvoice Body(PurchaseFutureDeliveryRole role = PurchaseFutureDeliveryRole.None, Guid? origin = null,
        PurchaseInvoiceType type = PurchaseInvoiceType.Normal, string cardCode = Supplier, params string[] items)
    {
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = cardCode, InvoiceType = type, FutureDeliveryRole = role,
            PurchaseInvoiceOriginKey = origin,
        };
        foreach (var item in items.Length == 0 ? [Product] : items)
            invoice.AddItem(new PurchaseInvoiceItem
            {
                Key = Guid.NewGuid(), ItemCode = item, UnitOfMeasureCode = "KG", Quantity = 1000m, UnitPrice = 2m,
            });
        return invoice;
    }

    /// <summary>O que o controller do PATCH entrega: o documento gravado, solto, com o corpo aplicado por cima.</summary>
    public async Task<PurchaseInvoice> PatchBodyAsync(Guid key, Action<PurchaseInvoice> change)
    {
        var body = await LoadAsync(key);
        change(body);
        return body;
    }

    public async Task<PurchaseInvoice> LoadAsync(Guid key)
    {
        Db.Context.ChangeTracker.Clear();
        return await Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
    }

    // --- serviços ---

    public async Task<PurchaseInvoice> CreateAsync(PurchaseInvoice body, bool nfeReturn = false)
    {
        await new PurchaseInvoicesCreateService(Db, Partners, new FakeItemService(), TaxTestServices.InactivePurchaseApply(Db),
            new FakeDocNumberSequenceService(), futureDelivery: Rules()).ExecuteAsync(body, "tester", nfeReturn);
        return await LoadAsync(body.Key);
    }

    public async Task<PurchaseInvoice> UpdateAsync(Guid key, PurchaseInvoice body)
    {
        await new PurchaseInvoicesUpdateService(Db, Partners, new FakeItemService(), TaxTestServices.InactivePurchaseApply(Db),
            futureDelivery: Rules()).ExecuteAsync(key, body, "tester");
        return await LoadAsync(key);
    }

    public async Task<PurchaseInvoice> PatchAsync(Guid key, Action<PurchaseInvoice> change) =>
        await UpdateAsync(key, await PatchBodyAsync(key, change));

    public PurchaseInvoicesConfirmService Confirm() =>
        TaxTestServices.PurchaseConfirm(Db, Erp, Partners, futureDelivery: Rules());

    public PurchaseInvoicesReverseConfirmService Reverse() => new(Db,
        FinancialDocumentTestServices.OtherPurchase(Db, null, Erp, Partners), futureDelivery: Rules());

    public PurchaseInvoicesCancelService Cancel() => new(Db,
        FinancialDocumentTestServices.OtherPurchase(Db, null, Erp, Partners), futureDelivery: Rules());
}
