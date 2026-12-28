using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.Nfe;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>
/// GAC-1226 A2: a adoção da nota de entrada que o fiscal já lançou no SAP. O documento do Siagro nasce Confirmado, com as
/// linhas da nota, sem nenhuma chamada à Service Layer; recusa ou falha não deixa documento Pendente.
/// </summary>
public class ReceivedDfeAdoptServiceTests
{
    private const long AddonId = 500;
    private const int DocEntry = 700;
    private const int DocNum = 4001;
    private const int RowId = 88;
    private const string TaxId = PurchaseInvoiceSapScenario.SupplierTaxId;
    private const string Supplier = PurchaseNfeTestSeed.Supplier;

    private static readonly string AccessKey = SapPurchaseInvoiceTestData.Key(TaxId, PurchaseInvoiceSapScenario.Series,
        PurchaseInvoiceSapScenario.Number);

    private readonly FakeSapReceivedDocumentSource _source = new();
    private readonly FakeNfeNumberReservationService _locks = new() { NonReentrant = true };
    private PurchaseInvoiceSapScenario _s = null!;
    private FakeBusinessPartnerService _partners = PurchaseNfeTestSeed.Partners();
    private IAccountingPostingService? _accounting;
    private Func<SapAdoptableNote, SapAdoptableNote?> _reread = note => note;
    private readonly TestLogger<ReceivedDfeAdoptService> _logger = new();
    private int _id;
    private int _referenceReads;

    // ---------- montagem ----------

    /// <summary>Linha da caixa confirmada; o add-on tem o XML completo (vNF 1.500,00).</summary>
    private async Task SeedAsync(bool purchaseKey = true, string xmlTotal = "1500.00")
    {
        _s = await PurchaseInvoiceSapScenario.CreateAsync();
        // O documento do cenário é outro: sem a chave desta NF-e.
        await _s.UpdateAsync(d => d.ChaveNFe = null);
        var context = _s.Db.Context;

        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == 1);
        if (settings is null)
            context.SapIntegrationSettings.Add(settings = new SapIntegrationSettings { Key = 1 });
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = purchaseKey;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);

        var dfe = new ReceivedDfe
        {
            BranchCode = "01", AccessKey = AccessKey, Source = ReceivedDfeSource.SapAddon, AddonDocumentId = AddonId,
            ManifestationStatus = DfeManifestationStatus.Confirmed, Number = 992115, Series = "7", IssuerTaxId = TaxId,
            IssuerName = "EMITENTE DO RESUMO", IssueDate = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(-3)),
            TotalValue = 1500m, CreatedAt = DateTimeOffset.Now, CoverageSituation = ReceivedDfeCoverageSituation.Partial,
        };
        context.ReceivedDfes.Add(dfe);
        await _s.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
        _id = dfe.Id;

        _source.Xmls[AddonId] = Encoding.UTF8.GetBytes(Xml(AccessKey, xmlTotal));

        // O InMemory não gera o RowId, que é o que a caixa guarda do documento.
        context.SavingChanges += (_, _) =>
        {
            foreach (var entry in context.ChangeTracker.Entries<PurchaseInvoice>().Where(e => e.State == EntityState.Added && e.Entity.RowId == 0))
                entry.Entity.RowId = RowId;
        };
    }

    private static string Xml(string key, string total) =>
        "<nfeProc xmlns=\"http://www.portalfiscal.inf.br/nfe\"><NFe>" +
        $"<infNFe Id=\"NFe{key}\"><ide><serie>7</serie><nNF>992115</nNF><dhEmi>2026-11-28T23:30:00-03:00</dhEmi></ide>" +
        $"<emit><CPF>{TaxId}</CPF><xNome>PRODUTOR DO XML</xNome></emit>" +
        "<det nItem=\"1\"><prod><cProd>X9</cProd><xProd>TRIGO DO FORNECEDOR</xProd></prod></det>" +
        $"<total><ICMSTot><vNF>{total}</vNF></ICMSTot></total></infNFe></NFe></nfeProc>";

    /// <summary>Nota viva da NF-e na filial 1, com uma linha de TRIGO 1.000 KG × 1,50.</summary>
    private async Task NoteAsync(Action<Domain.Entities.SAP.SapPurchaseInvoice>? change = null, bool line = true,
        string? unit = "KG", string? accessKey = null)
    {
        _s.AddNote(DocEntry, DocNum, bplId: 1, accessKey: accessKey ?? AccessKey);
        change?.Invoke(_s.SapDb.SapPurchaseInvoices.Local.Single(n => n.DocEntry == DocEntry));
        if (line)
            _s.AddLine(DocEntry, 0, "TRIGO", 1500m, usage: _s.PurchaseUsage, price: 1.5m, unit: unit, itemName: "TRIGO DO SAP");
        await _s.SapDb.SaveChangesAsync();
    }

    private ReceivedDfeAdoptService Service()
    {
        // Como em produção: a falha do add-on chega traduzida.
        var source = new SapAddonFailureTranslatingSource(_source, NullLogger<SapAddonFailureTranslatingSource>.Instance);
        var db = _s.Db;
        var configuration = TestConfiguration.Erp("SAPB1");
        var reader = new RereadingReader(_s, note => _reread(note), () => _referenceReads++);
        // A porta SAP de verdade, com a mesma trava não reentrante: qualquer passo que a peça de novo recusa.
        var erp = new SapPurchaseInvoicePostService(db, TaxTestServices.IssuanceGate(db, "SAPB1"), _s.Sap, _s.Log, _s.Options,
            reader, _partners, _locks, _s.Clock, NullLogger<SapPurchaseInvoicePostService>.Instance,
            new SapInvoiceDraftKeyLookup(_s.SapDb));
        var rural = new SapRuralProducerNoteRule(db, TaxTestServices.IssuanceGate(db, "SAPB1"), reader,
            NullLogger<SapRuralProducerNoteRule>.Instance);
        var futureDelivery = new PurchaseFutureDeliveryRules(db, configuration, _partners, rural, _locks);
        var preview = new ReceivedDfeEntryPreviewService(db, configuration, reader, _partners, rural,
            NullLogger<ReceivedDfeEntryPreviewService>.Instance, source);
        return new ReceivedDfeAdoptService(db, preview, reader,
            new ReceivedDfeXmlService(new ReceivedDfeManifestService(db, null!, null!,
                NullLogger<ReceivedDfeManifestService>.Instance), db, configuration, source),
            new PurchaseInvoicesCreateService(db, _partners, new FakeItemService(),
                TaxTestServices.PurchaseApply(db, _partners, "SAPB1"), new FakeDocNumberSequenceService(),
                futureDelivery: futureDelivery),
            TaxTestServices.PurchaseConfirm(db, "SAPB1", _partners, accounting: _accounting, erpDocument: erp,
                futureDelivery: futureDelivery),
            new PurchaseInvoicesDeleteService(db, erp), futureDelivery, _locks, _s.Clock, _logger);
    }

    private Task<Guid> AdoptAsync() => Service().ExecuteAsync(_id, "ana");

    private async Task<PurchaseInvoice> LoadAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.PurchaseInvoices.AsNoTracking().Include(x => x.Items).SingleAsync(x => x.Key == key);
    }

    private async Task<ReceivedDfe> RowAsync()
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.ReceivedDfes.AsNoTracking().SingleAsync(x => x.Id == _id);
    }

    /// <summary>Recusa com o texto, sem documento novo, sem vínculo na caixa, sem trava presa e sem falar com o SAP.</summary>
    private async Task AssertRefusesAsync(string message)
    {
        var refusal = await Assert.ThrowsAsync<DefaultException>(AdoptAsync);
        Assert.Equal(message, refusal.Message);
        await AssertNothingLeftAsync();
    }

    private async Task AssertNothingLeftAsync()
    {
        Assert.Null((await RowAsync()).PurchaseInvoiceDocEntry);
        Assert.False(await _s.Db.Context.PurchaseInvoices.AnyAsync(x => x.ChaveNFe == AccessKey || x.SapDocEntry == DocEntry
                                                                         && x.InvoiceNumber != "DE000123"));
        Assert.False(await _s.Db.Context.PurchaseInvoicesItems.AnyAsync(x => x.ItemName == "TRIGO DO SAP"));
        Assert.Equal(0, _locks.LocksHeld);
        AssertSapUntouched();
    }

    private void AssertSapUntouched()
    {
        Assert.Equal((0, 0, 0), (_s.Sap.CreateAttempts, _s.Sap.PurchaseInvoiceLookups, _s.Sap.DraftStateLookups));
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CancelledPurchaseInvoices);
        Assert.False(_s.Db.Context.SapDocumentRequests.Any());
    }

    [Fact]
    public async Task Adopt_refuses_producer_note_with_counter_note_in_sap()
    {
        await SeedAsync();
        var context = _s.Db.Context;
        var branch = await context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesProducerCounterNote = true;
        branch.SapNfSequenceCode = 3; // sem a sequência a filial não emite a contra-nota
        (await context.SapIntegrationSettings.SingleAsync(x => x.Key == 1)).RuralProducerGroupCodes = "100";
        await _s.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
        _s.SapDb.BusinessPartners.Add(new Domain.Entities.SAP.BusinessPartner
            { CardCode = Supplier, CardName = "PRODUTOR", GroupCode = 100 });
        await NoteAsync();

        await AssertRefusesAsync("A contra-nota desta NF-e já está lançada no SAP. "
                                 + "A adoção de contra-nota lançada no SAP não está disponível.");
    }

    // ---------- adota ----------

    [Fact]
    public async Task Adopts_live_note_creating_confirmed_document_with_sap_lines_and_no_service_layer_call()
    {
        await SeedAsync();
        await NoteAsync(n => n.DocDate = new DateTime(2026, 12, 2));

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Normal, TaxDocumentKind.Nfe),
            (saved.InvoiceStatus, saved.IssuerType, saved.InvoiceType, saved.TaxDocumentKind));
        Assert.Equal(((int?)DocEntry, (int?)DocNum, true, (int?)null),
            (saved.SapDocEntry, saved.SapDocNum, saved.SapAdopted, saved.SapDraftEntry));
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(("ana", "ana"), (saved.CreatedBy, saved.ApprovedBy));
        Assert.NotNull(saved.ApprovedAt);
        Assert.Equal(("01", Supplier, "PRODUTOR DO XML"), (saved.BranchCode, saved.CardCode, saved.CardName));
        Assert.Equal((AccessKey, "992115", "7"), (saved.ChaveNFe, saved.TaxDocumentNumber, saved.TaxDocumentSeries));
        // Emissão na hora do emitente; entrada na data em que o fiscal lançou.
        Assert.Equal((new DateTime(2026, 11, 28, 23, 30, 0), new DateTime(2026, 12, 2)), (saved.IssueDate, saved.PostingDate));
        Assert.Equal(1500m, saved.TotalDocumentValue);

        var line = Assert.Single(saved.Items);
        Assert.Equal(("TRIGO", "TRIGO DO SAP", 1000m, 1.5m, "KG", (int?)_s.PurchaseUsage),
            (line.ItemCode, line.ItemName, line.Quantity, line.UnitPrice, line.UnitOfMeasureCode, line.UsageCode));
        // O imposto que o lançamento normal lê de volta.
        Assert.Equal(("1102", "1102-F01", "00"), (line.Cfop, line.SapTaxCode, line.CstIcms));
        Assert.Equal((1500m, 12m, 180m), (line.IcmsBase, line.IcmsRate, line.IcmsValue));

        AssertSapUntouched();
        Assert.Equal(0, _locks.LocksHeld);
        Assert.Equal(0, _locks.ReentrantRefusals);
    }

    [Fact]
    public async Task Adopted_document_links_the_inbox_row_and_stores_xml()
    {
        await SeedAsync();
        await NoteAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal(Xml(AccessKey, "1500.00"), Encoding.UTF8.GetString(saved.XmlData!));
        Assert.Equal($"{AccessKey}-procNFe.xml", saved.XmlFileName);
        var row = await RowAsync();
        Assert.Equal(RowId, row.PurchaseInvoiceDocEntry);
        Assert.NotNull(row.Xml);
        Assert.Equal(ReceivedDfeCoverageSituation.None, row.CoverageSituation); // recalculada: nada vinculado ainda
    }

    [Fact]
    public async Task Adopts_without_xml_when_addon_has_only_the_summary()
    {
        await SeedAsync();
        await NoteAsync();
        _source.Xmls[AddonId] = "<resNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"/>"u8.ToArray();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.XmlData);
        Assert.Null(saved.XmlFileName);
        Assert.Equal((AccessKey, "992115", "7", 1500m, "EMITENTE DO RESUMO"),
            (saved.ChaveNFe, saved.TaxDocumentNumber, saved.TaxDocumentSeries, saved.TotalDocumentValue, saved.CardName));
        Assert.Equal(new DateTime(2026, 11, 27), saved.IssueDate);
    }

    [Fact]
    public async Task Supplier_is_the_partner_of_the_note_among_those_with_the_tax_id()
    {
        await SeedAsync();
        _partners = new FakeBusinessPartnerService(
            names: new() { ["C-CLIENTE"] = "CLIENTE", [Supplier] = "FORNECEDOR" },
            taxIds: new() { ["C-CLIENTE"] = "529.982.247-25", [Supplier] = TaxId });
        await NoteAsync();

        Assert.Equal(Supplier, (await LoadAsync(await AdoptAsync())).CardCode);
    }

    [Fact]
    public async Task Note_without_branch_passes()
    {
        await SeedAsync();
        await NoteAsync(n => n.BPLId = null);

        Assert.Equal(InvoiceStatus.Confirmed, (await LoadAsync(await AdoptAsync())).InvoiceStatus);
    }

    [Theory]
    [InlineData(1500.01, true)] // tolerância de 1.000 kg: 0,011
    [InlineData(1499.99, true)]
    [InlineData(1500.02, false)]
    public async Task Total_within_tolerance_passes(double sapTotal, bool adopts)
    {
        await SeedAsync();
        await NoteAsync(n => n.DocTotal = (decimal)sapTotal);

        if (adopts)
            Assert.Equal(1500m, (await LoadAsync(await AdoptAsync())).TotalDocumentValue);
        else
            await AssertRefusesAsync(
                "A nota 4001 do SAP não confere com a NF-e: total no SAP R$ 1.500,02, total da NF-e R$ 1.500,00.");
    }

    [Fact]
    public async Task Withheld_amount_returns_to_the_sap_total()
    {
        await SeedAsync();
        await NoteAsync(n => (n.DocTotal, n.WithheldTotal) = (1475.55m, 24.45m));

        Assert.Equal(InvoiceStatus.Confirmed, (await LoadAsync(await AdoptAsync())).InvoiceStatus);
    }

    [Fact]
    public async Task Free_of_charge_lines_count_in_the_sap_total()
    {
        await SeedAsync();
        await NoteAsync(n => n.DocTotal = 0m, line: false);
        // A natureza sem cobrança do SAP também precisa existir no cadastro do modo.
        _s.Db.Context.Usages.Add(new Usage { Code = PurchaseInvoiceSapScenario.FreeOfChargeUsage, Name = "REMESSA" });
        await _s.Db.SaveChangesAsync();
        _s.AddLine(DocEntry, 0, "TRIGO", 1500m, usage: PurchaseInvoiceSapScenario.FreeOfChargeUsage, price: 1.5m, unit: "KG");
        await _s.SapDb.SaveChangesAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await LoadAsync(await AdoptAsync())).InvoiceStatus);
    }

    [Theory]
    [InlineData("QUILOGRAMA", "KG")]
    [InlineData(null, "KG")]
    [InlineData(" SC ", "SC")]
    public async Task Unit_falls_back_to_inventory_uom_when_sap_unit_is_long(string? sapUnit, string expected)
    {
        await SeedAsync();
        await NoteAsync(unit: sapUnit);

        Assert.Equal(expected, Assert.Single((await LoadAsync(await AdoptAsync())).Items).UnitOfMeasureCode);
    }

    [Fact]
    public async Task Lines_without_item_are_skipped_and_taxes_follow_each_line()
    {
        await SeedAsync(xmlTotal: "1000.00");
        await NoteAsync(n => n.DocTotal = 1000m, line: false);
        // Mesmo produto em três linhas, com totais diferentes: o imposto não pode ser trocado entre elas.
        foreach (var (lineNum, quantity) in new[] { (0, 100m), (1, 300m), (2, 500m) })
            _s.AddLine(DocEntry, lineNum, "TRIGO", quantity, quantity, _s.PurchaseUsage, 1m, "KG");
        _s.AddLine(DocEntry, 3, null!, 100m, 0m);
        await _s.SapDb.SaveChangesAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal(3, saved.Items.Count);
        Assert.All(saved.Items, l => Assert.Equal(l.Total, l.IcmsBase));
        Assert.Null(saved.SapPendingReason);
    }

    [Fact]
    public async Task Tax_that_does_not_fit_confirms_with_the_usual_warning()
    {
        await SeedAsync();
        _s.AdjustSapLine = l => l.TaxCode = "CODIGO-GRANDE";
        await NoteAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, SapPurchaseInvoicePostService.TaxReadFailedMessage),
            (saved.InvoiceStatus, saved.SapPendingReason));
    }

    [Fact]
    public async Task Another_live_note_of_the_same_nfe_confirms_with_the_usual_warning()
    {
        await SeedAsync();
        await NoteAsync();
        _s.AddNote(799, 4999);
        await _s.SapDb.SaveChangesAsync();
        // Com o add-on apontando a 700 a prévia não procura outras.
        _source.Documents.Add(new SapReceivedDocumentRow(AddonId, AccessKey, 7, 1, new DateTime(2026, 12, 10),
            new DateTime(2026, 12, 9), TaxId, "PRODUTOR", Supplier, 1500m, "5102", "VENDA", 18, DocEntry, false, null, null,
            SapAddonReceivedCodes.XmlTypeNfe));

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, "992115", "7", DocNum, 4999),
            saved.SapPendingReason);
    }

    // ---------- entrega futura (GAC-1226 parte B, spec §6.1 e §10.2) ----------

    /// <summary>Nota comum: nada de entrega futura no documento nem na caixa.</summary>
    [Fact]
    public async Task Ordinary_note_is_adopted_without_role_mother_or_warning()
    {
        await SeedAsync();
        await NoteAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, PurchaseFutureDeliveryRole.None, (Guid?)null, (string?)null),
            (saved.InvoiceStatus, saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
        Assert.Null(Assert.Single(saved.Items).PurchaseInvoiceItemOriginKey);
        Assert.Equal((RowId, PurchaseFutureDeliveryRole.None), ((await RowAsync()).PurchaseInvoiceDocEntry, (await RowAsync()).FutureDeliveryRole));
    }

    private const int MotherRowId = 90;
    private const int MotherDocEntry = 600;
    private const string MotherAccessKey = "35261152998224725000100550070009921001000003361";
    private const string MissingMother = "Remessa sem NF mãe no Siagro. Dê entrada na NF mãe e vincule.";

    /// <summary>NF mãe de TRIGO 1.000 KG no Siagro, com a linha dela na caixa.</summary>
    private async Task<PurchaseInvoice> MotherAsync(Action<PurchaseInvoice>? change = null, int rowId = MotherRowId,
        int sapDocEntry = MotherDocEntry)
    {
        var mother = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), RowId = rowId, BranchCode = "01", CardCode = Supplier, IssuerType = DocumentIssuerType.ThirdParty,
            InvoiceType = PurchaseInvoiceType.Normal, TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Confirmed,
            FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother, SapDocEntry = sapDocEntry, TaxDocumentNumber = "992100",
        };
        mother.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", ItemName = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1000m, UnitPrice = 1.5m,
        });
        change?.Invoke(mother);
        _s.Db.Context.PurchaseInvoices.Add(mother);
        _s.Db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = rowId.ToString().PadLeft(44, '2'), Source = ReceivedDfeSource.SapAddon,
            PurchaseInvoiceDocEntry = rowId, FutureDeliveryRole = mother.FutureDeliveryRole,
        });
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        return mother;
    }

    /// <summary>A remessa como o fiscal a lança: CFOP 1117 e as referências dadas (PCH21).</summary>
    private async Task RemittanceNoteAsync(params Domain.Entities.SAP.SapPurchaseInvoiceReference[] references)
    {
        _s.AdjustSapLine = l => l.CfopCode = "1117";
        _s.SapDb.SapPurchaseInvoiceReferences.AddRange(references);
        await NoteAsync(n => n.IsReserve = "N");
    }

    private static Domain.Entities.SAP.SapPurchaseInvoiceReference Reference(int? docEntry = MotherDocEntry, int lineNum = 0,
        string type = "18", string? referencedKey = null, string? accessKey = null) => new()
    {
        DocEntry = DocEntry, LineNum = lineNum, RefType = "A", RefDocEntr = docEntry, RefObjType = type,
        RefAccKey = referencedKey, AccessKey = accessKey,
    };

    private async Task<PurchaseInvoice> AssertAdoptedWithoutMotherAsync()
    {
        var saved = await LoadAsync(await AdoptAsync());
        Assert.Equal((InvoiceStatus.Confirmed, PurchaseFutureDeliveryRole.Remittance, (Guid?)null, MissingMother),
            (saved.InvoiceStatus, saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
        Assert.NotNull(saved.SapPendingAt);
        Assert.All(saved.Items, l => Assert.Null(l.PurchaseInvoiceItemOriginKey));
        Assert.Equal(0, _locks.LocksHeld);
        return saved;
    }

    [Fact]
    public async Task Reserve_note_is_adopted_as_mother()
    {
        await SeedAsync();
        _s.AdjustSapLine = l => l.CfopCode = "1922";
        await NoteAsync(n => n.IsReserve = "Y");

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, PurchaseFutureDeliveryRole.Mother, (Guid?)null, (string?)null),
            (saved.InvoiceStatus, saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
        Assert.Equal(PurchaseFutureDeliveryRole.Mother, (await RowAsync()).FutureDeliveryRole);
        Assert.Equal(0, _referenceReads);
        AssertSapUntouched();
    }

    /// <summary>O DocEntry é único no banco do SAP: a mãe pode ser de outra filial.</summary>
    [Theory]
    [InlineData("01")]
    [InlineData("02")]
    public async Task Remittance_finds_its_mother_by_the_referenced_note_and_consumes_it(string motherBranch)
    {
        await SeedAsync();
        var mother = await MotherAsync(m => m.BranchCode = motherBranch);
        await RemittanceNoteAsync(Reference());

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((InvoiceStatus.Confirmed, PurchaseFutureDeliveryRole.Remittance, (Guid?)mother.Key, (string?)null),
            (saved.InvoiceStatus, saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
        Assert.Equal(mother.Items.Single().Key, Assert.Single(saved.Items).PurchaseInvoiceItemOriginKey);
        Assert.Equal(PurchaseFutureDeliveryRole.Remittance, (await RowAsync()).FutureDeliveryRole);
        // Os 1.000 kg da mãe foram consumidos: a linha dela na caixa fecha.
        Assert.Equal(ReceivedDfeCoverageSituation.Complete,
            (await _s.Db.Context.ReceivedDfes.AsNoTracking().SingleAsync(x => x.PurchaseInvoiceDocEntry == MotherRowId)).CoverageSituation);
        Assert.Equal(1, _referenceReads);
        Assert.Contains(mother.Key, _locks.LockedKeys);
        Assert.Equal((0, 0), (_locks.LocksHeld, _locks.ReentrantRefusals));
        AssertSapUntouched();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Remittance_finds_its_mother_by_the_access_key_of_the_reference(bool referencedKey)
    {
        await SeedAsync();
        var mother = await MotherAsync(m => m.ChaveNFe = MotherAccessKey);
        await RemittanceNoteAsync(Reference(docEntry: referencedKey ? 999 : null, referencedKey: referencedKey ? MotherAccessKey : null,
            accessKey: referencedKey ? null : $" {MotherAccessKey} "));

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal(((Guid?)mother.Key, (string?)null), (saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
    }

    /// <summary>A chave digitada em grupos de quatro, como no DANFE.</summary>
    [Fact]
    public async Task Remittance_finds_its_mother_by_an_access_key_typed_in_groups()
    {
        await SeedAsync();
        var mother = await MotherAsync(m => m.ChaveNFe = MotherAccessKey);
        await RemittanceNoteAsync(Reference(null,
            referencedKey: string.Join(' ', MotherAccessKey.Chunk(4).Select(group => new string(group)))));

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal(((Guid?)mother.Key, (string?)null), (saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
    }

    /// <summary>A mãe de outro código de parceiro pede o CNPJ ao SAP; sem resposta, não se decide às cegas que ela não vale.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sap_failure_while_checking_the_mother_refuses_and_creates_nothing(bool timeout)
    {
        await SeedAsync();
        await MotherAsync(m => m.CardCode = "F-OUTRO");
        await RemittanceNoteAsync(Reference());
        _partners.FailGetByIdWith = timeout ? new TimeoutException() : SqlExceptions.Create(-2);

        await AssertRefusesAsync("Não foi possível consultar as notas fiscais no SAP. Tente novamente em instantes.");
    }

    [Theory]
    [InlineData("no reference")]
    [InlineData("other type")]
    [InlineData("unknown")]
    [InlineData("cancelled")]
    [InlineData("common")]
    [InlineData("key of another branch")]
    [InlineData("other supplier")]
    [InlineData("pending")]
    [InlineData("other product")]
    public async Task Remittance_without_a_valid_mother_is_adopted_with_the_warning(string reason)
    {
        await SeedAsync();
        await MotherAsync(m =>
        {
            switch (reason)
            {
                case "cancelled": m.InvoiceStatus = InvoiceStatus.Cancelled; break;
                case "common": m.FutureDeliveryRole = PurchaseFutureDeliveryRole.None; break;
                case "key of another branch": (m.BranchCode, m.ChaveNFe) = ("02", MotherAccessKey); break;
                case "other supplier": m.CardCode = "F-OUTRO"; break;
                case "pending": m.InvoiceStatus = InvoiceStatus.Pending; break;
                case "other product": m.Items.Single().ItemCode = "MILHO"; break;
            }
        });
        await RemittanceNoteAsync(reason switch
        {
            "no reference" => [],
            "other type" => [Reference(type: "13")],
            "unknown" => [Reference(999)],
            "key of another branch" => [Reference(null, referencedKey: MotherAccessKey)],
            _ => [Reference()],
        });

        await AssertAdoptedWithoutMotherAsync();
    }

    [Fact]
    public async Task First_reference_that_resolves_wins_in_line_order()
    {
        await SeedAsync();
        await MotherAsync(m => m.CardCode = "F-OUTRO", 91, 601);
        var valid = await MotherAsync(rowId: 92, sapDocEntry: 602);
        await MotherAsync(rowId: 93, sapDocEntry: 603);
        await RemittanceNoteAsync(Reference(603, 3), Reference(602, 2), Reference(601, 1), Reference(999, 0));

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((valid.Key, (string?)null), (saved.PurchaseInvoiceOriginKey!.Value, saved.SapPendingReason));
        Assert.Equal(1, _referenceReads);
        Assert.Equal(0, _locks.LocksHeld);
    }

    [Fact]
    public async Task Mixed_cfops_are_adopted_as_an_ordinary_note()
    {
        await SeedAsync(xmlTotal: "1000.00");
        await NoteAsync(n => n.DocTotal = 1000m, line: false);
        _s.SapDb.SapPurchaseInvoiceReferences.Add(Reference());
        foreach (var (lineNum, cfop) in new[] { (0, "1117"), (1, "1102") })
        {
            _s.AdjustSapLine = l => l.CfopCode = cfop;
            _s.AddLine(DocEntry, lineNum, "TRIGO", 500m, 500m, _s.PurchaseUsage, 1m, "KG");
        }

        await _s.SapDb.SaveChangesAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((PurchaseFutureDeliveryRole.None, (string?)null), (saved.FutureDeliveryRole, saved.SapPendingReason));
        Assert.Equal(0, _referenceReads);
    }

    /// <summary>A linha sem produto (frete, texto) não vai para o documento nem decide o papel.</summary>
    [Fact]
    public async Task Line_without_item_does_not_decide_the_role()
    {
        await SeedAsync();
        await RemittanceNoteAsync();
        _s.AdjustSapLine = l => l.CfopCode = null;
        _s.AddLine(DocEntry, 1, null!, 0m, 0m);
        await _s.SapDb.SaveChangesAsync();

        await AssertAdoptedWithoutMotherAsync();
    }

    /// <summary>Só há um aviso por documento: o do imposto fica, porque a sincronização depende dele para reler.</summary>
    [Fact]
    public async Task Tax_warning_is_not_covered_by_the_missing_mother()
    {
        await SeedAsync();
        await RemittanceNoteAsync();
        _s.SapDb.SapPurchaseInvoiceLines.Single(l => l.DocEntry == DocEntry).TaxCode = "CODIGO-GRANDE";
        await _s.SapDb.SaveChangesAsync();

        var saved = await LoadAsync(await AdoptAsync());

        Assert.Equal((PurchaseFutureDeliveryRole.Remittance, SapPurchaseInvoicePostService.TaxReadFailedMessage),
            (saved.FutureDeliveryRole, saved.SapPendingReason));
    }

    /// <summary>A mãe em uso (um cancelamento, por exemplo) pede nova tentativa; nada é criado.</summary>
    [Fact]
    public async Task Busy_mother_refuses_before_creating_the_document()
    {
        await SeedAsync();
        var mother = await MotherAsync();
        await RemittanceNoteAsync(Reference());
        _locks.BusyKeys.Add(mother.Key);

        await AssertRefusesAsync("Outra operação está em andamento neste documento. Tente novamente em instantes.");
    }

    [Fact]
    public async Task Failed_adoption_of_a_remittance_frees_the_mother_and_returns_the_row_to_its_cfop()
    {
        await SeedAsync();
        await MotherAsync();
        await RemittanceNoteAsync(Reference());
        (await _s.Db.Context.ReceivedDfes.SingleAsync(x => x.Id == _id)).Cfop = "5922";
        await _s.Db.SaveChangesAsync();
        _accounting = new FailingAccounting();

        await AssertRefusesAsync("LP 650 com erro.");

        Assert.Equal(PurchaseFutureDeliveryRole.Mother, (await RowAsync()).FutureDeliveryRole);
    }

    // ---------- recusa ----------

    [Fact]
    public async Task Refuses_cancelled_note()
    {
        await SeedAsync();
        await NoteAsync();
        _reread = n => n with { Canceled = "Y" }; // cancelada entre a prévia e a leitura

        await AssertRefusesAsync("A nota 4001 do SAP está cancelada.");
    }

    [Fact]
    public async Task Refuses_other_supplier()
    {
        await SeedAsync();
        await NoteAsync();
        _reread = n => n with { CardCode = "F-OUTRO" };

        await AssertRefusesAsync("A nota 4001 do SAP é de outro fornecedor (F-OUTRO).");
    }

    [Fact]
    public async Task Refuses_when_the_note_is_no_longer_the_one_of_the_nfe()
    {
        await SeedAsync();
        await NoteAsync();

        _reread = n => n with { AccessKey = new string('1', 44) };
        await AssertRefusesAsync(ReceivedDfeEntryPreviewService.PostedNoteNotFoundMessage);

        _reread = _ => null;
        await AssertRefusesAsync(ReceivedDfeEntryPreviewService.PostedNoteNotFoundMessage);
    }

    [Fact]
    public async Task Refuses_other_branch()
    {
        await SeedAsync();
        await NoteAsync(n => n.BPLId = 2);

        await AssertRefusesAsync("A nota 4001 do SAP é de outra filial.");
    }

    [Fact]
    public async Task Refuses_total_mismatch()
    {
        await SeedAsync(xmlTotal: "1600.50");
        await NoteAsync();

        await AssertRefusesAsync(
            "A nota 4001 do SAP não confere com a NF-e: total no SAP R$ 1.500,00, total da NF-e R$ 1.600,50.");
    }

    [Fact]
    public async Task Refuses_note_without_item_lines()
    {
        await SeedAsync();
        await NoteAsync(line: false);
        _s.AddLine(DocEntry, 0, null!, 1500m, 0m);
        await _s.SapDb.SaveChangesAsync();

        await AssertRefusesAsync("A nota 4001 do SAP não tem linhas com produto.");
    }

    [Fact]
    public async Task Refuses_note_already_linked_to_another_document()
    {
        await SeedAsync();
        await NoteAsync();
        await _s.UpdateAsync(d => d.SapDocEntry = DocEntry);

        await AssertRefusesAsync("A nota de entrada 4001 do SAP já está vinculada ao documento DE000123 do Siagro: "
                                 + "confira no SAP antes de confirmar este.");
    }

    [Fact]
    public async Task Refuses_when_there_is_no_note_to_adopt()
    {
        await SeedAsync();

        await AssertRefusesAsync("Nenhuma nota de entrada ativa no SAP para adotar nesta NF-e.");
    }

    [Fact]
    public async Task Refuses_with_key_off()
    {
        await SeedAsync(purchaseKey: false);
        await NoteAsync();

        await AssertRefusesAsync("A cobertura fiscal não está ligada.");
    }

    [Theory]
    [InlineData("<nfeProc", "O XML guardado no add-on fiscal está corrompido.")]
    [InlineData(null, "O add-on fiscal não tem o XML desta NF-e.")]
    [InlineData("outra", "O XML guardado no add-on fiscal é de outra NF-e.")]
    public async Task Xml_failure_other_than_summary_refuses(string? xml, string message)
    {
        await SeedAsync();
        await NoteAsync();
        if (xml is null) _source.Xmls.Clear();
        else _source.Xmls[AddonId] = Encoding.UTF8.GetBytes(xml == "outra" ? Xml(new string('1', 44), "1500.00") : xml);

        await AssertRefusesAsync(message);
    }

    /// <summary>A prévia segue com a cópia; quem precisa do XML recusa com a mensagem do add-on.</summary>
    [Fact]
    public async Task Addon_out_of_reach_refuses_with_a_readable_message()
    {
        await SeedAsync();
        await NoteAsync();
        _source.Failure = SqlExceptions.Create(4060, "Cannot open database");

        var refusal = await Assert.ThrowsAnyAsync<DefaultException>(AdoptAsync);

        Assert.Equal("Não foi possível consultar o banco do add-on fiscal. Tente novamente em instantes.", refusal.Message);
        await AssertNothingLeftAsync();
    }

    [Fact]
    public async Task Second_adoption_of_same_row_refuses()
    {
        await SeedAsync();
        await NoteAsync();
        await AdoptAsync();
        _s.Db.Context.ChangeTracker.Clear();

        var refusal = await Assert.ThrowsAsync<DefaultException>(AdoptAsync);

        Assert.Equal("Esta NF-e já tem documento de entrada.", refusal.Message);
        Assert.Equal(1, await _s.Db.Context.PurchaseInvoices.CountAsync(x => x.ChaveNFe == AccessKey));
    }

    [Fact]
    public async Task Concurrent_adoption_of_the_same_row_is_refused_by_the_row_lock()
    {
        await SeedAsync();
        await NoteAsync();
        _locks.BusyKeys.Add(ReceivedDfeAdoptService.RowLockKey(_id));

        await AssertRefusesAsync("Outra operação está em andamento neste documento. Tente novamente em instantes.");
        Assert.NotEqual(ReceivedDfeAdoptService.RowLockKey(_id), ReceivedDfeAdoptService.RowLockKey(_id + 1));
    }

    // ---------- falha depois de criar ----------

    [Fact]
    public async Task Failure_after_create_leaves_no_pending_document()
    {
        await SeedAsync();
        await NoteAsync();
        _accounting = new FailingAccounting();

        await AssertRefusesAsync("LP 650 com erro.");

        // A linha continua podendo ser adotada.
        _accounting = null;
        Assert.Equal(InvoiceStatus.Confirmed, (await LoadAsync(await AdoptAsync())).InvoiceStatus);
    }

    [Fact]
    public async Task Failure_while_linking_the_inbox_row_leaves_no_pending_document()
    {
        await SeedAsync();
        await NoteAsync();
        var failed = false;
        _s.Db.Context.SavingChanges += (_, _) =>
        {
            // A segunda gravação da criação: o documento já está no banco e o vínculo da caixa falha.
            if (failed || !_s.Db.Context.ChangeTracker.Entries<ReceivedDfe>().Any(e => e.Entity.PurchaseInvoiceDocEntry == RowId))
                return;
            failed = true;
            throw new InvalidOperationException("queda ao vincular");
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(AdoptAsync);

        Assert.Equal("queda ao vincular", failure.Message);
        await AssertNothingLeftAsync();
    }

    [Fact]
    public async Task Failing_cleanup_still_surfaces_the_original_failure()
    {
        await SeedAsync();
        await NoteAsync();
        _accounting = new FailingAccounting();
        _s.Db.Context.SavingChanges += (_, _) =>
        {
            if (_s.Db.Context.ChangeTracker.Entries<PurchaseInvoice>().Any(e => e.State == EntityState.Deleted))
                throw new InvalidOperationException("queda ao apagar");
        };

        Assert.Equal("LP 650 com erro.", (await Assert.ThrowsAsync<DefaultException>(AdoptAsync)).Message);

        // O que sobra é o documento Pendente vinculado à caixa, sem a nota do SAP, e o log diz qual é.
        _s.Db.Context.ChangeTracker.Clear();
        var left = await _s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(x => x.ChaveNFe == AccessKey);
        Assert.Equal((InvoiceStatus.Pending, (int?)null, false), (left.InvoiceStatus, left.SapDocEntry, left.SapAdopted));
        Assert.Equal(RowId, (await RowAsync()).PurchaseInvoiceDocEntry);
        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal($"O documento de entrada {left.Key} de uma adoção que falhou não pôde ser apagado.", error.Message);
        Assert.Equal("queda ao apagar", _logger.Exceptions[_logger.Entries.IndexOf(error)]?.Message);
        Assert.Equal(0, _locks.LocksHeld);
    }

    // ---------- controller ----------

    private ReceivedDfesActionsController Controller(string erp = "SAPB1", params string[] permissions)
    {
        var configuration = TestConfiguration.Erp(erp);
        var services = new ServiceCollection()
            .AddSingleton(Service())
            .AddSingleton(new FiscalCoverageSummaryService(_s.Db.Context, null!, configuration,
                new FakeUserPermissions(permissions)));
        return new ReceivedDfesActionsController(null!, null!, null!, null!, configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
                    RequestServices = services.BuildServiceProvider(),
                },
            },
        };
    }

    [Fact]
    public async Task Controller_adopts_only_with_the_permission_and_only_in_sap()
    {
        await SeedAsync();
        await NoteAsync();
        var parameters = new ODataActionParameters { ["Id"] = _id };

        Assert.IsType<NotFoundResult>(await Controller("STANDALONE").AdoptAsync(parameters, default));

        var forbidden = Assert.IsType<ObjectResult>(await Controller().AdoptAsync(parameters, default));
        Assert.Equal((403, "Você não tem permissão para alterar a cobertura fiscal."), (forbidden.StatusCode, forbidden.Value));

        var controller = Controller(permissions: "FISCAL_COVERAGE_MANAGE");
        Assert.IsType<BadRequestODataResult>(await controller.AdoptAsync(null, default));
        Assert.IsType<NotFoundODataResult>(
            await controller.AdoptAsync(new ODataActionParameters { ["Id"] = _id + 999 }, default));

        var key = Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(await controller.AdoptAsync(parameters, default)).Value);
        Assert.Equal("ana", (await LoadAsync(key)).ApprovedBy);

        var again = Assert.IsType<BadRequestODataResult>(await controller.AdoptAsync(parameters, default));
        Assert.Equal("Esta NF-e já tem documento de entrada.", again.Error.Message);
    }

    // ---------- dublês ----------

    /// <summary>A releitura da nota depois da prévia (que aqui a acha pela chave) pode trazer outra coisa.</summary>
    private sealed class RereadingReader(PurchaseInvoiceSapScenario s, Func<SapAdoptableNote, SapAdoptableNote?> change,
        Action referencesRead)
        : SapPurchaseInvoiceReader(s.SapDb)
    {
        public override async Task<SapAdoptableNote?> FindAdoptableAsync(int docEntry, CancellationToken ct = default) =>
            await base.FindAdoptableAsync(docEntry, ct) is { } note ? change(note) : null;

        public override Task<IReadOnlyList<SapNoteReference>> ReadNoteReferencesAsync(int docEntry, CancellationToken ct = default)
        {
            referencesRead();
            return base.ReadNoteReferencesAsync(docEntry, ct);
        }
    }

    private sealed class FailingAccounting : IAccountingPostingService
    {
        public Task<JournalEntry?> PostAsync(string code, PostingContext context, string user, CancellationToken ct = default) =>
            throw new DefaultException($"LP {code} com erro.");

        public Task<JournalEntry?> PostReversalAsync(string code, PostingContext context, string originalEvent, string user,
            CancellationToken ct = default) => Task.FromResult<JournalEntry?>(null);
    }
}
