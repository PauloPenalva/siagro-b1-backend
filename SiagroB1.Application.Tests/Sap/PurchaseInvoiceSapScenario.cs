using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using SapItem = SiagroB1.Domain.Entities.SAP.Item;
using SapUsage = SiagroB1.Domain.Entities.SAP.Usage;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Documento de Entrada acompanhado em SAPB1 (GAC-1226 fatia 3) pronto para confirmar: fornecedor F-SP (CPF da chave),
/// filial 01 ligada (emite NF-e, depósito 02), nota 992115 série 7, TRIGO 1.000 KG × R$ 1,50 na utilização de compra.
/// O SAP é o falso da Service Layer mais o banco do SAP em memória (OPCH/PCH1/PCH4/OUSG/OITM), com os fatos do SAP de
/// teste: esboço com DocTotal e TaxCode/CFOP/LineTotal por linha; efetivação 204 sem corpo, a nota achada pela
/// referência; imposto lido por SQL depois.
/// </summary>
internal sealed class PurchaseInvoiceSapScenario
{
    public const int DraftEntry = 131430;
    public const int DocEntry = 139120;
    public const int DocNum = 5001;
    public const string Number = "992115";
    public const string Series = "7";
    public const string SupplierTaxId = "52998224725";
    public const int FreeOfChargeUsage = 56;

    private const int IcmsType = 1;
    private const int PisType = 2;
    private const int CofinsType = 3;

    public required UnitOfWork Db { get; init; }
    public required CountingUnitOfWork Counting { get; init; }
    public required SapDocumentRequestLog Log { get; init; }
    public required int PurchaseUsage { get; init; }
    public required Guid Key { get; init; }

    public FakeSapServiceLayerClient Sap { get; } = new();
    public SapLookupTestContext SapDb { get; } = SapLookupTestContext.Create();
    public FakeNfeNumberReservationService Lock { get; } = new();

    /// <summary>Relógio do serviço; trocável para alinhar com a hora real dos pedidos (gravados com <c>DateTime.Now</c>).</summary>
    public ManualTimeProvider Clock { get; set; } = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    public SapServiceLayerOptions Options { get; set; } =
        new("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false, "SBO_X");

    public string Erp { get; set; } = "SAPB1";

    public static async Task<PurchaseInvoiceSapScenario> CreateAsync()
    {
        var seed = await PurchaseNfeTestSeed.SeedAsync();
        var context = seed.Db.Context;

        var branch = await context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesNfe = true;
        branch.SapWarehouseCode = "02";

        var purchaseUsage = await PurchaseNfeTestSeed.PurchaseUsageCodeAsync(seed.Db);
        var document = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000123", IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Pending, TaxDocumentNumber = Number,
            TaxDocumentSeries = Series, ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number),
            IssueDate = new DateTime(2026, 11, 28), PostingDate = new DateTime(2026, 11, 30), FreightTerms = FreightTerms.Fob,
            GrossWeight = 1000m, NetWeight = 1000m,
        };
        document.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", ItemName = "TRIGO EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 1000m,
            UnitPrice = 1.5m, UsageCode = purchaseUsage,
        });
        context.PurchaseInvoices.Add(document);
        await seed.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(seed.DatabaseName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        var provider = services.BuildServiceProvider();

        var scenario = new PurchaseInvoiceSapScenario
        {
            Db = seed.Db,
            Counting = new CountingUnitOfWork(seed.Db),
            Log = new SapDocumentRequestLog(provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext()),
            PurchaseUsage = purchaseUsage,
            Key = document.Key,
        };

        scenario.SapDb.Items.AddRange(
            new SapItem { ItemCode = "TRIGO", ItemName = "TRIGO EM GRAOS", InventoryUom = "KG" },
            new SapItem { ItemCode = "MILHO", ItemName = "MILHO EM GRAOS", InventoryUom = "KG" });
        scenario.SapDb.Usages.AddRange(
            new SapUsage { Code = purchaseUsage, Name = "COMPRA", FreeOfChargeBP = "N" },
            new SapUsage { Code = FreeOfChargeUsage, Name = "REMESSA", FreeOfChargeBP = "Y" });
        scenario.SapDb.SapSalesTaxTypes.AddRange(
            new SapSalesTaxType { AbsId = IcmsType, Name = "ICMS" },
            new SapSalesTaxType { AbsId = PisType, Name = "PIS" },
            new SapSalesTaxType { AbsId = CofinsType, Name = "COFINS" });
        await scenario.SapDb.SaveChangesAsync();

        scenario.ProgramPosting();
        return scenario;
    }

    /// <summary>O serviço do lançamento, com o leitor do banco do SAP (ou um de teste).</summary>
    public SapPurchaseInvoicePostService Service(SapPurchaseInvoiceReader? reader = null,
        SiagroB1.Domain.Interfaces.IBusinessPartnerService? partners = null) =>
        new(Counting, TaxTestServices.IssuanceGate(Db, Erp), Sap, Log, Options, reader ?? new SapPurchaseInvoiceReader(SapDb),
            partners ?? PurchaseNfeTestSeed.Partners(), Lock, Clock, NullLogger<SapPurchaseInvoicePostService>.Instance,
            new SapInvoiceDraftKeyLookup(SapDb));

    /// <summary>Confirmar pelo serviço de sempre, com a porta do ERP e a unidade de trabalho que conta as transações.</summary>
    public Task ConfirmAsync(IPurchaseInvoiceErpDocument? erp = null) =>
        TaxTestServices.PurchaseConfirm(Db, Erp, PurchaseNfeTestSeed.Partners(), erpDocument: erp ?? Service(),
            confirmDb: Counting).ExecuteAsync(Key, "tester");

    public async Task<PurchaseInvoice> LoadAsync()
    {
        Db.Context.ChangeTracker.Clear();
        return await Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == Key);
    }

    /// <summary>Muda o documento semeado (e as linhas) antes de confirmar.</summary>
    public async Task UpdateAsync(Action<PurchaseInvoice> change)
    {
        var document = await Db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == Key);
        change(document);
        await Db.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();
    }

    public async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        Db.Context.ChangeTracker.Clear();
        return await Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == Key).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    /// <summary>
    /// Programa o SAP: o esboço devolve <paramref name="docTotal"/> e uma linha por linha do documento (LineTotal
    /// cheio); a efetivação grava a nota <see cref="DocEntry"/> em OPCH/PCH1/PCH4 (ICMS 12%, PIS 1,65%, COFINS 7,6%) e
    /// passa a ser achada pela referência.
    /// </summary>
    public void ProgramPosting(decimal? docTotal = null, int lines = 1, decimal lineTotal = 1500m)
    {
        Sap.NextDraft = new SapDocumentResult(DraftEntry, null, docTotal ?? lineTotal * lines, null, null,
            Enumerable.Range(0, lines).Select(_ => new SapDocumentLineResult("1102-F01", "1102", lineTotal)).ToList());
        Sap.PurchaseInvoiceAfterConvert = new SapDocumentResult(DocEntry, DocNum, docTotal ?? lineTotal * lines,
            int.Parse(Number), Series, []);
        Sap.BeforeConvert = draft =>
        {
            AddNote(DocEntry, DocNum, draftKey: draft);
            for (var line = 0; line < lines; line++)
                AddLine(DocEntry, line, line == 0 ? "TRIGO" : "MILHO", lineTotal);
            SapDb.SaveChanges();
        };
    }

    /// <summary>Nota de entrada em OPCH (por padrão, a do mesmo fornecedor, número e série; viva).</summary>
    public void AddNote(int docEntry, int docNum, string? canceled = "N", int? draftKey = null, string? cardCode = null,
        int number = 992115, string series = "007")
    {
        SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry, DocNum = docNum, DocDate = new DateTime(2026, 11, 30), CardCode = cardCode ?? PurchaseNfeTestSeed.Supplier,
            Canceled = canceled, Serial = number, SeriesStr = series, Model = SapPurchaseInvoiceReader.NfeModel,
            DraftKey = draftKey, DocTotal = 1500m,
        });
    }

    public void AddLine(int docEntry, int lineNum, string itemCode, decimal lineTotal)
    {
        SapDb.SapPurchaseInvoiceLines.Add(new SapPurchaseInvoiceLine
        {
            DocEntry = docEntry, LineNum = lineNum, ItemCode = itemCode, Quantity = 1000m, LineTotal = lineTotal,
            TaxCode = "1102-F01", CfopCode = "1102", CstCode = "000", CstPis = "50", CstCofins = "50",
        });
        SapDb.SapPurchaseInvoiceLineTaxes.AddRange(
            Tax(docEntry, lineNum, IcmsType, 12m, lineTotal),
            Tax(docEntry, lineNum, PisType, 1.65m, lineTotal),
            Tax(docEntry, lineNum, CofinsType, 7.6m, lineTotal));
    }

    private static SapPurchaseInvoiceLineTax Tax(int docEntry, int lineNum, int type, decimal rate, decimal baseSum) => new()
    {
        DocEntry = docEntry, LineNum = lineNum, StaType = type, StaCode = type.ToString(), TaxRate = rate, BaseSum = baseSum,
        TaxSum = decimal.Round(baseSum * rate / 100m, 2),
    };

    /// <summary>Nenhum título nem lançamento contábil do documento gravado.</summary>
    public async Task AssertNothingPostedInSiagroAsync()
    {
        Db.Context.ChangeTracker.Clear();
        Assert.False(await Db.Context.FinancialDocuments.AnyAsync(f => f.PurchaseInvoiceKey == Key));
        Assert.False(await Db.Context.JournalEntries.AnyAsync());
        Assert.Equal(InvoiceStatus.Pending, (await LoadAsync()).InvoiceStatus);
    }
}
