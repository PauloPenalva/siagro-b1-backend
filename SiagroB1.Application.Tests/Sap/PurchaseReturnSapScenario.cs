using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SapItem = SiagroB1.Domain.Entities.SAP.Item;
using SapUsage = SiagroB1.Domain.Entities.SAP.Usage;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Devolução de compra emitida pelo SAP (GAC-1226 fatia 5), cenário das Tasks 6 a 11: o da contra-nota
/// (<see cref="CounterNoteSapScenario"/>) mais a filial 03 ligada (sequência 44, depósito "02", emite contra-nota) com:
/// o Terceiro do cerealista F008055 Confirmado e lançado no SAP (OPCH 139151; PCH1 linha 0 P000803 100 × R$ 1,25 na
/// utilização 47; PCH5 E009), a nota do produtor F-SP NF 78 de 13/11/2026 (Terceiro Confirmado, sem nota no SAP) e a
/// contra-nota dela, Confirmada e autorizada, lançada no SAP (OPCH 138876, mesma linha). OUSG 47 e 56 (56 sem cobrança).
/// </summary>
internal sealed class PurchaseReturnSapScenario
{
    public const string Branch = "03";
    public const string Cerealist = "F008055";
    public const string Item = "P000803";
    public const int Usage = 47;
    public const int ThirdPartyDocEntry = 139151;
    public const int CounterNoteDocEntry = 138876;

    public required CounterNoteSapScenario CounterNote { get; init; }
    public required Guid ThirdPartyKey { get; init; }
    public required Guid ProducerNoteKey { get; init; }
    public required Guid CounterNoteKey { get; init; }

    public SapLookupTestContext SapDb => CounterNote.SapDb;
    public UnitOfWork Db => CounterNote.Db;
    public string Erp { get; set; } = "SAPB1";

    public static async Task<PurchaseReturnSapScenario> CreateAsync()
    {
        var counter = await CounterNoteSapScenario.CreateAsync();
        var context = counter.Db.Context;

        var model = await context.Branchs.AsNoTracking().SingleAsync(b => b.Code == "01");
        var branch = (Branch)context.Entry(model).CurrentValues.ToObject();
        branch.Code = Branch;
        branch.IssuesNfe = true;
        branch.SapNfSequenceCode = CounterNoteSapScenario.SequenceCode;
        branch.SapWarehouseCode = "02";
        branch.IssuesProducerCounterNote = true;
        context.Branchs.Add(branch);

        var thirdParty = Document(Cerealist, "CEREALISTA TESTE", DocumentIssuerType.ThirdParty, "198255",
            new DateTime(2026, 12, 2), ThirdPartyDocEntry);
        thirdParty.ChaveNFe = SapPurchaseInvoiceTestData.Key("12345678000195", "1", "198255");
        var producer = Document(PurchaseNfeTestSeed.Supplier, "PRODUTOR RURAL TESTE", DocumentIssuerType.ThirdParty,
            "000000078", new DateTime(2026, 11, 13), null);
        producer.ChaveNFe = SapPurchaseInvoiceTestData.Key(PurchaseInvoiceSapScenario.SupplierTaxId, "1", "78");
        var note = Document(PurchaseNfeTestSeed.Supplier, "PRODUTOR RURAL TESTE", DocumentIssuerType.Own, "000025",
            new DateTime(2026, 11, 14), CounterNoteDocEntry);
        note.ProducerInvoiceKey = producer.Key;
        note.NfeStatus = NfeStatus.Authorized;
        note.ChaveNFe = SapPurchaseInvoiceTestData.Key("12345678000195", "1", "25");
        note.Items.Single().ProducerInvoiceItemKey = producer.Items.Single().Key;
        context.PurchaseInvoices.AddRange(thirdParty, producer, note);
        await counter.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var sap = counter.SapDb;
        sap.Items.Add(new SapItem { ItemCode = Item, ItemName = "SOJA EM GRAOS", InventoryUom = "KG" });
        sap.Usages.Add(new SapUsage { Code = Usage, Name = "COMPRA PARA COMERCIALIZACAO", FreeOfChargeBP = "N" });
        sap.BusinessPartners.Add(new SiagroB1.Domain.Entities.SAP.BusinessPartner
            { CardCode = Cerealist, CardName = "CEREALISTA TESTE", GroupCode = 100 });
        AddOpch(sap, ThirdPartyDocEntry, Cerealist);
        AddOpch(sap, CounterNoteDocEntry, PurchaseNfeTestSeed.Supplier);
        sap.SapPurchaseInvoiceWithholdings.Add(new SapPurchaseInvoiceWithholding
            { AbsEntry = ThirdPartyDocEntry, LineNum = 0, WTCode = "E009", WTAmnt = 0.14m });
        await sap.SaveChangesAsync();

        return new PurchaseReturnSapScenario
        {
            CounterNote = counter, ThirdPartyKey = thirdParty.Key, ProducerNoteKey = producer.Key, CounterNoteKey = note.Key,
        };
    }

    private static PurchaseInvoice Document(string cardCode, string cardName, DocumentIssuerType issuer, string number,
        DateTime date, int? docEntry)
    {
        var document = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = Branch, CardCode = cardCode, CardName = cardName,
            InvoiceNumber = $"DE{Random.Shared.Next(100000, 999999)}", IssuerType = issuer,
            InvoiceType = PurchaseInvoiceType.Normal, TaxDocumentKind = TaxDocumentKind.Nfe,
            InvoiceStatus = InvoiceStatus.Confirmed, TaxDocumentNumber = number, TaxDocumentSeries = "1",
            IssueDate = date, PostingDate = date, FreightTerms = FreightTerms.Fob, GrossWeight = 100m, NetWeight = 100m,
            SapDocEntry = docEntry, SapDocNum = docEntry,
        };
        document.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = Item, ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 100m,
            UnitPrice = 1.25m, UsageCode = Usage,
        });
        return document;
    }

    private static void AddOpch(SapLookupTestContext sap, int docEntry, string cardCode)
    {
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, DocDate = new DateTime(2026, 12, 2), CardCode = cardCode, Canceled = "N",
            Model = SapPurchaseInvoiceReader.NfeModel, DocTotal = 125m,
        });
        sap.SapPurchaseInvoiceLines.Add(new SapPurchaseInvoiceLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = Item, Quantity = 100m, LineTotal = 125m, Usage = Usage,
            TaxCode = "1102-F01", CfopCode = "1102",
        });
    }

    /// <summary>ORPC baseada na OPCH (BaseType 18), linha 0.</summary>
    public async Task AddSapReturnAsync(int docEntry, decimal quantity, int baseEntry = ThirdPartyDocEntry, string canceled = "N")
    {
        SapDb.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote
        {
            DocEntry = docEntry, DocNum = docEntry, DocDate = new DateTime(2026, 12, 3), CardCode = Cerealist, Canceled = canceled,
        });
        SapDb.SapPurchaseCreditNoteLines.Add(new SapPurchaseCreditNoteLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = Item, Quantity = quantity, BaseType = 18, BaseEntry = baseEntry,
            BaseLine = 0,
        });
        await SapDb.SaveChangesAsync();
    }

    public async Task UpdateAsync(Guid key, Action<PurchaseInvoice> change)
    {
        var document = await Db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == key);
        change(document);
        await Db.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();
    }

    public Task<PurchaseInvoice> LoadAsync(Guid key) => CounterNote.LoadAsync(key);

    /// <summary>"Devolver" com a criação de SAPB1 (natureza pelo OUSG, sem cálculo de imposto do Siagro).</summary>
    public PurchaseInvoicesNfeReturnCreateService Service(SapPurchaseInvoiceReader? reader = null,
        bool withRuralProducers = true)
    {
        var partners = PurchaseNfeTestSeed.Partners();
        var realReader = reader ?? new SapPurchaseInvoiceReader(SapDb);
        var taxApply = new PurchaseInvoicesTaxApplyService(Db, new TaxCalculationGate(Db, NfeTestSeed.Config(Erp)),
            new SiagroB1.Application.Services.SAP.UsageService(SapDb, Db,
                NullLogger<SiagroB1.Application.Services.SAP.UsageService>.Instance),
            partners, new IbsCbsRatesService(Db), new RuralContributionRatesService(Db));
        var create = new PurchaseInvoicesCreateService(Db, partners, new FakeItemService(), taxApply,
            new FakeDocNumberSequenceService());
        var issuance = TaxTestServices.IssuanceGate(Db, Erp);
        return new PurchaseInvoicesNfeReturnCreateService(Db, new TaxCalculationGate(Db, NfeTestSeed.Config(Erp)), create,
            NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone, issuance,
            withRuralProducers
                ? new SapRuralProducerNoteRule(Db, issuance, realReader, NullLogger<SapRuralProducerNoteRule>.Instance)
                : null,
            new SapPurchaseReturnBalance(Db, realReader, NullLogger<SapPurchaseReturnBalance>.Instance));
    }

    public static PurchaseInvoiceNfeReturnRequest Request(PurchaseInvoice origin, decimal quantity,
        string reason = "Produto fora do padrão.") =>
        new(origin.Key, [new PurchaseInvoiceNfeReturnItem(origin.Items.Single().Key!.Value, quantity)], reason);
}
