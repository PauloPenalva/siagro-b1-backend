using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.Nfe;
using SapPartner = SiagroB1.Domain.Entities.SAP.BusinessPartner;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>
/// GAC-1226 A2: a prévia do "Dar entrada" — adotar a nota do SAP, lançar pelo Siagro, produtor rural ou bloqueado.
/// </summary>
public class ReceivedDfeEntryPreviewServiceTests
{
    private const long AddonId = 500;
    private const string Supplier = PurchaseNfeTestSeed.Supplier;
    private const string TaxId = PurchaseInvoiceSapScenario.SupplierTaxId;
    private const int Number = 992115;

    private static readonly string AccessKey = SapPurchaseInvoiceTestData.Key(TaxId,
        PurchaseInvoiceSapScenario.Series, PurchaseInvoiceSapScenario.Number);

    private const string NotFoundInSap =
        "O add-on fiscal indica que esta NF-e já foi lançada no SAP, mas a nota não foi localizada. Confira o lançamento no SAP.";
    private const string DuplicateInSap =
        "Há mais de uma nota de entrada ativa no SAP para esta NF-e (nº {0}). Cancele no SAP a duplicada antes de dar entrada.";

    private static readonly string OtherKey = SapPurchaseInvoiceTestData.Key(TaxId,
        PurchaseInvoiceSapScenario.Series, "000005");

    private readonly FakeSapReceivedDocumentSource _source = new();
    /// <summary>A fonte como a produção a registra: falha do add-on já traduzida.</summary>
    private bool _translated;
    private PurchaseInvoiceSapScenario _scenario = null!;
    private FakeBusinessPartnerService _partners = PurchaseNfeTestSeed.Partners();
    private int _id;

    // ---------- montagem ----------

    private async Task SeedAsync(Action<ReceivedDfe>? row = null, bool purchaseKey = true)
    {
        _scenario = await PurchaseInvoiceSapScenario.CreateAsync();
        var context = _scenario.Db.Context;

        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync(s => s.Key == 1);
        if (settings is null)
            context.SapIntegrationSettings.Add(settings = new SapIntegrationSettings { Key = 1 });
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = purchaseKey;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
        settings.RuralProducerGroupCodes = "100";

        var dfe = new ReceivedDfe
        {
            BranchCode = "01", AccessKey = AccessKey, Source = ReceivedDfeSource.SapAddon, AddonDocumentId = AddonId,
            ManifestationStatus = DfeManifestationStatus.Confirmed, Number = Number, Series = "7", IssuerTaxId = TaxId,
            CardCode = Supplier, CreatedAt = DateTimeOffset.Now,
        };
        row?.Invoke(dfe);
        context.ReceivedDfes.Add(dfe);
        await _scenario.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
        _id = dfe.Id;
    }

    private void Addon(int? docEntry = null, bool draft = false, int? status = 1, int xmlType = SapAddonReceivedCodes.XmlTypeNfe) =>
        _source.Documents.Add(new SapReceivedDocumentRow(AddonId, AccessKey, 7, status, new DateTime(2026, 12, 10),
            new DateTime(2026, 12, 9), TaxId, "PRODUTOR RURAL TESTE", Supplier, 1500m, "5102", "VENDA", 18, docEntry, draft,
            null, null, xmlType));

    /// <summary>Por padrão a nota do mesmo fornecedor, número e série, viva e sem chave.</summary>
    private async Task NoteAsync(int docEntry, int docNum, string? canceled = "N", string? cardCode = null,
        int number = Number, string series = "007", string? accessKey = null)
    {
        _scenario.AddNote(docEntry, docNum, canceled, cardCode: cardCode, number: number, series: series,
            accessKey: accessKey);
        await _scenario.SapDb.SaveChangesAsync();
    }

    /// <summary>
    /// Outra nota viva da mesma NF-e. Com ela só o caminho do <c>DocEntry</c> do add-on adota: a procura acharia duas.
    /// </summary>
    private Task DecoyAsync() => NoteAsync(799, 4999);

    private ReceivedDfeEntryPreviewService Service()
    {
        var reader = new SapPurchaseInvoiceReader(_scenario.SapDb);
        var gate = TaxTestServices.IssuanceGate(_scenario.Db, "SAPB1");
        return new ReceivedDfeEntryPreviewService(_scenario.Db, TestConfiguration.Erp("SAPB1"), reader, _partners,
            new SapRuralProducerNoteRule(_scenario.Db, gate, reader, NullLogger<SapRuralProducerNoteRule>.Instance),
            NullLogger<ReceivedDfeEntryPreviewService>.Instance, _translated
                ? new SapAddonFailureTranslatingSource(_source, NullLogger<SapAddonFailureTranslatingSource>.Instance)
                : _source);
    }

    private Task<ReceivedDfeEntryPreviewDto> PreviewAsync() => Service().ExecuteAsync(_id);

    private async Task<ReceivedDfe> RowAsync()
    {
        _scenario.Db.Context.ChangeTracker.Clear();
        return await _scenario.Db.Context.ReceivedDfes.AsNoTracking().SingleAsync(x => x.Id == _id);
    }

    private async Task ProducerBranchAsync()
    {
        var branch = await _scenario.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesProducerCounterNote = true;
        branch.SapNfSequenceCode = 3; // sem a sequência a filial não emite a contra-nota
        await _scenario.Db.SaveChangesAsync();
        _scenario.Db.Context.ChangeTracker.Clear();
        _scenario.SapDb.BusinessPartners.Add(new SapPartner { CardCode = Supplier, CardName = "PRODUTOR", GroupCode = 100 });
        await _scenario.SapDb.SaveChangesAsync();
    }

    private void AssertBlocked(ReceivedDfeEntryPreviewDto preview, string message)
    {
        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Blocked", null, null, message, null), preview);
    }

    // ---------- adotar ----------

    [Fact]
    public async Task Adopt_when_addon_has_effective_doc_entry()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, accessKey: AccessKey);
        await DecoyAsync();

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 700, 4001, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Adopt_when_only_sap_has_the_live_note()
    {
        await SeedAsync();
        Addon();
        await NoteAsync(701, 4002); // série "007" no SAP, "7" na cópia

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 701, 4002, null, null), await PreviewAsync());
    }

    [Theory]
    [InlineData("Y")]
    [InlineData("C")]
    public async Task Dead_note_at_addon_doc_entry_falls_to_post(string canceled)
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, canceled);

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Post", null, null, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Addon_doc_entry_of_another_suppliers_note_is_not_adopted()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, cardCode: "F-OUTRO", accessKey: AccessKey);

        AssertBlocked(await PreviewAsync(), NotFoundInSap);
    }

    [Fact]
    public async Task Addon_doc_entry_with_different_access_key_is_not_adopted()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, accessKey: OtherKey);
        await NoteAsync(701, 4002, number: 5, accessKey: AccessKey);

        // Aceita a identidade da 700, a prévia a adotaria; a de outra chave também não conta como segunda nota viva.
        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 701, 4002, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Note_with_same_number_but_other_access_key_is_not_adopted()
    {
        await SeedAsync();
        Addon();
        await NoteAsync(701, 4002, accessKey: OtherKey);

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Post", null, null, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Note_with_other_access_key_does_not_count_as_a_second_live_note()
    {
        await SeedAsync();
        Addon();
        await NoteAsync(701, 4002, accessKey: OtherKey);
        await NoteAsync(702, 4003, accessKey: AccessKey);

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 702, 4003, null, null), await PreviewAsync());
    }

    [Theory]
    [InlineData(Number, "007", true)]
    [InlineData(5, "007", false)]
    [InlineData(Number, "8", false)]
    public async Task Addon_doc_entry_without_key_adopts_only_with_same_number_and_series(int number, string series,
        bool adopts)
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, number: number, series: series);
        if (adopts) await DecoyAsync();

        var preview = await PreviewAsync();

        if (adopts)
            Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 700, 4001, null, null), preview);
        else
            AssertBlocked(preview, NotFoundInSap);
    }

    [Fact]
    public async Task Blocked_when_addon_says_posted_but_note_is_not_found()
    {
        await SeedAsync();
        Addon(docEntry: 700);

        AssertBlocked(await PreviewAsync(), NotFoundInSap);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(700)]
    public async Task Adopt_by_access_key_when_number_differs(int? addonDocEntry)
    {
        await SeedAsync();
        Addon(docEntry: addonDocEntry); // 700 não existe em OPCH: a nota de verdade é achada pela chave
        await NoteAsync(701, 4002, number: 5, accessKey: AccessKey);

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 701, 4002, null, null), await PreviewAsync());
    }

    [Theory]
    [InlineData("F-SP", null, "007", true)]
    [InlineData(" f-sp ", null, "7", true)]
    [InlineData("F-SP", "mesma", "8", true)]
    [InlineData("F-SP", "outra", "007", false)]
    [InlineData("F-OUTRO", "mesma", "007", false)]
    [InlineData("F-SP", null, "8", false)]
    public void Identity_is_the_supplier_plus_the_key_or_number_and_series(string cardCode, string? key, string series,
        bool expected)
    {
        var row = new ReceivedDfe { BranchCode = "01", AccessKey = AccessKey, Number = Number, Series = "7" };
        var note = new SapAdoptableNote(700, 4001, "N", cardCode, 1, Number, series, 1500m, null,
            key switch { "mesma" => AccessKey, "outra" => OtherKey, _ => null });

        Assert.Equal(expected, ReceivedDfeEntryPreviewService.MatchesIdentity(row, note, [Supplier]));
    }

    [Fact]
    public void Note_without_key_and_number_does_not_match_a_row_without_number()
    {
        var row = new ReceivedDfe { BranchCode = "01", AccessKey = AccessKey };
        var note = new SapAdoptableNote(700, 4001, "N", Supplier, 1, null, null, 1500m, null, null);

        Assert.False(ReceivedDfeEntryPreviewService.MatchesIdentity(row, note, [Supplier]));
    }

    [Fact]
    public async Task Adopt_finds_the_note_under_another_partner_with_the_same_tax_id()
    {
        await SeedAsync();
        Addon();
        _partners = new FakeBusinessPartnerService(
            names: new() { ["C-CLIENTE"] = "CLIENTE", [Supplier] = "FORNECEDOR" },
            taxIds: new() { ["C-CLIENTE"] = "529.982.247-25", [Supplier] = TaxId });
        await NoteAsync(701, 4002);

        Assert.Equal(701, (await PreviewAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Preview_rereads_the_addon_row_before_deciding()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001);
        await DecoyAsync();

        var preview = await PreviewAsync();

        Assert.Equal("Adopt", preview.Mode);
        Assert.Equal(700, (await RowAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Preview_goes_on_with_the_copy_when_the_addon_fails()
    {
        await SeedAsync(x => x.SapDocEntry = 700);
        _source.Failure = new InvalidOperationException("add-on fora do ar");
        await NoteAsync(700, 4001);
        await DecoyAsync();

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 700, 4001, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Preview_goes_on_with_the_copy_when_the_addon_failure_comes_translated()
    {
        await SeedAsync(x => x.SapDocEntry = 700);
        _source.Failure = SqlExceptions.Create(4060, "Cannot open database");
        _translated = true;
        await NoteAsync(700, 4001);
        await DecoyAsync();

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Adopt", 700, 4001, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Summary_already_posted_in_sap_is_still_adopted()
    {
        await SeedAsync();
        Addon(docEntry: 700, xmlType: SapAddonReceivedCodes.XmlTypeNfeSummary);
        await NoteAsync(700, 4001);
        await DecoyAsync();

        Assert.Equal(700, (await PreviewAsync()).SapDocEntry);
    }

    // ---------- lançar ----------

    [Fact]
    public async Task Post_when_nothing_in_sap()
    {
        await SeedAsync();
        Addon();

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Post", null, null, null, null), await PreviewAsync());
    }

    [Fact]
    public async Task Post_with_draft_warning()
    {
        await SeedAsync();
        Addon(docEntry: 900, draft: true);
        // O DocEntry do rascunho é de outra sequência: em OPCH o mesmo número é uma nota qualquer.
        await NoteAsync(900, 4001, cardCode: "F-OUTRO");

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Post", null, null, null,
                "Existe um rascunho desta nota no SAP (nº 900). Combine com o fiscal antes de lançar pelo Siagro."),
            await PreviewAsync());
    }

    [Fact]
    public async Task Producer_when_note_stays_in_siagro()
    {
        await SeedAsync();
        Addon();
        await ProducerBranchAsync();

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Producer", null, null, null, null), await PreviewAsync());
    }

    /// <summary>A contra-nota digitada pelo fiscal no SAP leva a chave do produtor: não é nota de terceiro para adotar.</summary>
    [Theory]
    [InlineData(700, 1)] // apontada pelo add-on
    [InlineData(null, 1)] // achada pela chave
    [InlineData(null, 2)]
    public async Task Producer_with_live_note_in_sap_is_blocked_not_adopted(int? addonDocEntry, int notes)
    {
        await SeedAsync();
        Addon(docEntry: addonDocEntry);
        await ProducerBranchAsync();
        // Número da contra-nota, não o da NF do produtor: só a chave a identifica.
        for (var i = 0; i < notes; i++) await NoteAsync(700 + i, 4001 + i, number: 5 + i, accessKey: AccessKey);

        AssertBlocked(await PreviewAsync(), "A contra-nota desta NF-e já está lançada no SAP. "
                                            + "A adoção de contra-nota lançada no SAP não está disponível.");
    }

    [Fact]
    public async Task Producer_with_only_a_cancelled_note_in_sap_is_still_producer()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await ProducerBranchAsync();
        await NoteAsync(700, 4001, "Y", accessKey: AccessKey);

        Assert.Equal(new ReceivedDfeEntryPreviewDto(_id, "Producer", null, null, null, null), await PreviewAsync());
    }

    // ---------- bloqueado ----------

    [Fact]
    public async Task Blocked_cancelled()
    {
        await SeedAsync(x => x.Situation = DfeInvoiceSituation.Cancelled);

        AssertBlocked(await PreviewAsync(), "Esta NF-e foi cancelada na SEFAZ.");
    }

    [Fact]
    public async Task Blocked_when_the_reread_shows_the_cancellation()
    {
        await SeedAsync();
        Addon(status: SapAddonReceivedCodes.StatusCancelledAtSefaz);

        AssertBlocked(await PreviewAsync(), "Esta NF-e foi cancelada na SEFAZ.");
        Assert.Equal(DfeInvoiceSituation.Cancelled, (await RowAsync()).Situation);
    }

    [Fact]
    public async Task Blocked_already_entered()
    {
        await SeedAsync(x => x.PurchaseInvoiceDocEntry = 1);
        Addon(docEntry: 700);

        AssertBlocked(await PreviewAsync(), "Esta NF-e já tem documento de entrada.");
    }

    [Fact]
    public async Task Blocked_two_live_notes()
    {
        await SeedAsync();
        Addon();
        await NoteAsync(701, 4003);
        await NoteAsync(702, 4002);

        AssertBlocked(await PreviewAsync(), "Há mais de uma nota de entrada ativa no SAP para esta NF-e (nº 4002, 4003). "
                                            + "Cancele no SAP a duplicada antes de dar entrada.");
    }

    [Fact]
    public async Task Blocked_two_live_notes_with_the_same_access_key()
    {
        await SeedAsync();
        Addon();
        await NoteAsync(701, 4002, number: 5, accessKey: AccessKey);
        await NoteAsync(702, 4003, number: 6, accessKey: AccessKey);

        AssertBlocked(await PreviewAsync(), string.Format(DuplicateInSap, "4002, 4003"));
    }

    [Fact]
    public async Task Blocked_unknown_issuer()
    {
        await SeedAsync();
        Addon(docEntry: 700);
        await NoteAsync(700, 4001, accessKey: AccessKey);
        _partners = new FakeBusinessPartnerService();

        AssertBlocked(await PreviewAsync(), "Nenhum parceiro cadastrado com o CNPJ/CPF 52998224725 do emitente.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Blocked_when_the_issuer_has_no_tax_id(string? taxId)
    {
        await SeedAsync(x => x.IssuerTaxId = taxId);

        AssertBlocked(await PreviewAsync(), "Esta NF-e não tem o CNPJ/CPF do emitente.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocked_when_only_summary_and_not_in_sap(bool producer)
    {
        await SeedAsync();
        Addon(xmlType: SapAddonReceivedCodes.XmlTypeNfeSummary);
        if (producer) await ProducerBranchAsync();

        AssertBlocked(await PreviewAsync(), "O add-on fiscal ainda não tem o XML completo desta NF-e (só o resumo).");
    }

    [Theory]
    [InlineData(700)]
    [InlineData(null)]
    public async Task Blocked_when_sap_note_belongs_to_another_document(int? addonDocEntry)
    {
        await SeedAsync();
        Addon(docEntry: addonDocEntry);
        await NoteAsync(700, 4001);
        if (addonDocEntry is not null) await DecoyAsync();
        await _scenario.UpdateAsync(x => x.SapDocEntry = 700);

        AssertBlocked(await PreviewAsync(),
            "A nota de entrada 4001 do SAP já está vinculada ao documento DE000123 do Siagro: confira no SAP antes de confirmar este.");
    }

    // ---------- recusas ----------

    [Fact]
    public async Task Refuses_with_key_off()
    {
        await SeedAsync(purchaseKey: false);

        var refusal = await Assert.ThrowsAsync<DefaultException>(PreviewAsync);

        Assert.Equal("A cobertura fiscal não está ligada.", refusal.Message);
    }

    [Theory]
    [InlineData(ReceivedDfeSource.Sefaz, DfeManifestationStatus.Confirmed)]
    [InlineData(ReceivedDfeSource.SapAddon, DfeManifestationStatus.None)]
    public async Task Row_outside_the_inbox_is_not_found(ReceivedDfeSource origin, DfeManifestationStatus manifestation)
    {
        await SeedAsync(x =>
        {
            x.Source = origin;
            x.ManifestationStatus = manifestation;
        });

        var refusal = await Assert.ThrowsAsync<NotFoundException>(PreviewAsync);

        Assert.Equal("NF-e recebida não encontrada.", refusal.Message);
    }

    // ---------- controller ----------

    private ReceivedDfesActionsController Controller(string erp = "SAPB1", params string[] permissions)
    {
        var configuration = TestConfiguration.Erp(erp);
        var services = new ServiceCollection()
            .AddSingleton(Service())
            .AddSingleton(new FiscalCoverageSummaryService(_scenario.Db.Context, null!, configuration,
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
    public async Task Controller_refuses_without_the_permission()
    {
        await SeedAsync();

        var result = Assert.IsType<ObjectResult>(await Controller().EntryPreviewAsync(_id, default));

        Assert.Equal(403, result.StatusCode);
        Assert.Equal("Você não tem permissão para alterar a cobertura fiscal.", result.Value);
    }

    [Fact]
    public async Task Controller_answers_the_preview_and_maps_the_errors()
    {
        await SeedAsync();
        Addon();
        var controller = Controller(permissions: "FISCAL_COVERAGE_MANAGE");

        var ok = Assert.IsType<OkObjectResult>(await controller.EntryPreviewAsync(_id, default));
        Assert.Equal("Post", Assert.IsType<ReceivedDfeEntryPreviewDto>(ok.Value).Mode);
        Assert.IsType<NotFoundODataResult>(await controller.EntryPreviewAsync(_id + 999, default));

        (await _scenario.Db.Context.SapIntegrationSettings.SingleAsync(s => s.Key == 1)).PurchaseCoverageEnabled = false;
        await _scenario.Db.SaveChangesAsync();
        var bad = Assert.IsType<BadRequestODataResult>(await controller.EntryPreviewAsync(_id, default));
        Assert.Equal("A cobertura fiscal não está ligada.", bad.Error.Message);
    }

    [Fact]
    public async Task Controller_is_not_found_outside_sap()
    {
        await SeedAsync();

        Assert.IsType<NotFoundResult>(await Controller("STANDALONE").EntryPreviewAsync(_id, default));
    }
}
