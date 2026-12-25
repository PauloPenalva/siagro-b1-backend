using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using Microsoft.Extensions.Logging.Abstractions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Contra-nota do produtor em SAPB1 (GAC-1226 fatia 4), cenário das Tasks 6 a 12: o do Documento de Entrada acompanhado
/// (<see cref="PurchaseInvoiceSapScenario"/>) com a filial 01 emitindo contra-nota (sequência 44, grupos de produtor
/// "112,113,114", parceiro F-SP no grupo 112) e a nota do produtor (Terceiro) Confirmada, sem nota no SAP: chave de 44
/// dígitos, NF 336 de 30/11/2026, TRIGO 500 KG × R$ 125,00 na utilização 146. SAP em memória: OITM "KG", OUSG 146 e 56
/// (56 sem cobrança), OWHT E008/E009/E010.
/// </summary>
internal sealed class CounterNoteSapScenario
{
    public const int ProducerUsage = 146;
    public const int SequenceCode = 44;

    public required PurchaseInvoiceSapScenario Base { get; init; }

    public Guid ProducerKey => Base.Key;
    public SapLookupTestContext SapDb => Base.SapDb;
    public UnitOfWork Db => Base.Db;

    public static async Task<CounterNoteSapScenario> CreateAsync()
    {
        var sap = await PurchaseInvoiceSapScenario.CreateAsync();
        var scenario = new CounterNoteSapScenario { Base = sap };
        var context = sap.Db.Context;

        var branch = await context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesNfe = true;
        branch.SapWarehouseCode = "02";
        branch.SapNfSequenceCode = SequenceCode;
        branch.IssuesProducerCounterNote = true;
        context.SapIntegrationSettings.Add(new SapIntegrationSettings { Key = 1, RuralProducerGroupCodes = "112,113,114" });

        var producer = await context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == sap.Key);
        producer.InvoiceStatus = InvoiceStatus.Confirmed;
        producer.TaxDocumentNumber = "336";
        producer.TaxDocumentSeries = "1";
        producer.ChaveNFe = SapPurchaseInvoiceTestData.Key(PurchaseInvoiceSapScenario.SupplierTaxId, "1", "336");
        producer.IssueDate = new DateTime(2026, 11, 30);
        producer.PostingDate = new DateTime(2026, 11, 30);
        var line = producer.Items.Single();
        line.ItemCode = "TRIGO";
        line.UnitOfMeasureCode = "KG";
        line.Quantity = 500m;
        line.UnitPrice = 125m;
        line.UsageCode = ProducerUsage;
        await sap.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();

        sap.SapDb.BusinessPartners.Add(new SiagroB1.Domain.Entities.SAP.BusinessPartner
            { CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE", GroupCode = 112 });
        sap.SapDb.Usages.AddRange(
            new SiagroB1.Domain.Entities.SAP.Usage { Code = ProducerUsage, Name = "COMPRA PRODUTOR", FreeOfChargeBP = "N" });
        sap.SapDb.SapWithholdingTaxCodes.AddRange(
            new SapWithholdingTaxCode { WTCode = "E008", WTName = "FUNRURAL INSS", Rate = 1.32m, Inactive = "N" },
            new SapWithholdingTaxCode { WTCode = "E009", WTName = "FUNRURAL RAT", Rate = 0.11m, Inactive = "N" },
            new SapWithholdingTaxCode { WTCode = "E010", WTName = "FUNRURAL SENAR", Rate = 0.20m, Inactive = "N" });
        await sap.SapDb.SaveChangesAsync();
        return scenario;
    }

    /// <summary>OPCH anterior do produtor na sequência (viva) com as retenções da PCH5.</summary>
    public async Task AddPreviousCounterNoteAsync(int docEntry, params string[] withholdingCodes)
    {
        SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, CardCode = PurchaseNfeTestSeed.Supplier, SequenceCode = SequenceCode,
            DocDate = new DateTime(2026, 11, 20), Canceled = "N",
        });
        for (var i = 0; i < withholdingCodes.Length; i++)
            SapDb.SapPurchaseInvoiceWithholdings.Add(new SapPurchaseInvoiceWithholding
                { AbsEntry = docEntry, LineNum = i, WTCode = withholdingCodes[i], WTAmnt = 1m });
        await SapDb.SaveChangesAsync();
    }

    public async Task UpdateProducerAsync(Action<PurchaseInvoice> change) => await Base.UpdateAsync(change);

    public PurchaseInvoicesCounterNoteCreateService Service(SapPurchaseInvoiceReader? reader = null,
        SapCounterNoteWithholdingSuggestion? suggestion = null, string erp = "SAPB1", SiagroB1.Infra.IUnitOfWork? unit = null,
        SiagroB1.Application.Services.Nfe.NfeNumberReservationService? reservation = null, bool withoutReservation = false)
    {
        var work = unit ?? Db;
        var partners = PurchaseNfeTestSeed.Partners();
        var realReader = reader ?? new SapPurchaseInvoiceReader(SapDb);
        // Em SAPB1 a natureza vem do OUSG (UsageService do SAP), como em produção; no STANDALONE, a do Siagro.
        var taxApply = erp == "SAPB1"
            ? new PurchaseInvoicesTaxApplyService(Db, new TaxCalculationGate(Db, NfeTestSeed.Config(erp)),
                new SiagroB1.Application.Services.SAP.UsageService(SapDb, Db,
                    NullLogger<SiagroB1.Application.Services.SAP.UsageService>.Instance),
                partners, new IbsCbsRatesService(Db), new RuralContributionRatesService(Db))
            : TaxTestServices.PurchaseApply(Db, partners, erp);
        var create = new PurchaseInvoicesCreateService(work, partners, new FakeItemService(), taxApply,
            new FakeDocNumberSequenceService());
        return new PurchaseInvoicesCounterNoteCreateService(work, new TaxCalculationGate(Db, NfeTestSeed.Config(erp)), create,
            NfeTestSeed.Clock, SiagroB1.Application.Services.Nfe.NfeIssueInputAssembler.BrasiliaZone,
            TaxTestServices.IssuanceGate(Db, erp), realReader,
            suggestion ?? new SapCounterNoteWithholdingSuggestion(Db, realReader,
                NullLogger<SapCounterNoteWithholdingSuggestion>.Instance),
            withoutReservation ? null : reservation ?? new FakeNfeNumberReservationService(), NfeTestSeed.Config(erp));
    }

    public async Task<PurchaseInvoice> LoadAsync(Guid key)
    {
        Db.Context.ChangeTracker.Clear();
        return await Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
    }
}
