using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Rodada residual da revisão final da nota de entrada (GAC-1226 fatia 3): RR1–RR4, RR6–RR8 (RR5 e RR9 nos testes da
/// sincronização e dos controladores).
/// </summary>
public class SapPurchaseInvoiceResidualTests
{
    private const string Reference = "A1B2C3D4E5F6";

    private static PurchaseInvoicesUpdateService Update(PurchaseInvoiceSapScenario s, IPurchaseInvoiceErpDocument? erp = null) =>
        new(s.Db, PurchaseNfeTestSeed.Partners(), new FakeItemService(new Dictionary<string, string> { ["TRIGO"] = "TRIGO EM GRAOS" }),
            TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), "SAPB1"), erp: erp ?? s.Service());

    private static async Task<PurchaseInvoice> DocumentAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == s.Key);
    }

    private static async Task<SapDocumentRequest> AddRequestAsync(PurchaseInvoiceSapScenario s, SapRequestOperation operation,
        SapRequestStatus status, int? draftEntry = DraftEntry, int? docEntry = null, string? error = null, TimeSpan? age = null)
    {
        var at = DateTime.Now - (age ?? TimeSpan.FromMinutes(20));
        var request = new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key, Operation = operation, Reference = Reference,
            Status = status, SapDraftEntry = draftEntry, SapDocEntry = docEntry, LastError = error, CreatedBy = "tester",
            CreatedAt = at, UpdatedAt = at,
        };
        s.Db.Context.SapDocumentRequests.Add(request);
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return request;
    }

    private static async Task<Exception?> ChangeIssuerAsync(PurchaseInvoiceSapScenario s, IPurchaseInvoiceErpDocument? erp = null)
    {
        var document = await DocumentAsync(s);
        document.InvoiceType = PurchaseInvoiceType.ValueComplement;
        return await Record.ExceptionAsync(() => Update(s, erp).ExecuteAsync(s.Key, document, "tester"));
    }

    private static bool IsOpenCycleRefusal(Exception? e) =>
        e is DefaultException { Message: PurchaseInvoicesUpdateService.OpenSapCycleMessage };

    // ---------- RR1 ----------

    /// <summary>RR1: ciclo que nada fecha (criação antiga, esboço que não existe mais, nenhuma nota): não trava a edição.</summary>
    [Fact]
    public async Task RR1_stale_cycle_with_nothing_left_in_sap_does_not_block_the_edit()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);

        Assert.False(IsOpenCycleRefusal(await ChangeIssuerAsync(s)));
    }

    [Fact]
    public async Task RR1_stale_uncertain_creation_without_a_draft_does_not_block_the_edit()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Unknown, draftEntry: null);

        Assert.False(IsOpenCycleRefusal(await ChangeIssuerAsync(s)));
    }

    [Fact]
    public async Task RR1_open_draft_blocks_the_edit()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);

        Assert.True(IsOpenCycleRefusal(await ChangeIssuerAsync(s)));
    }

    [Fact]
    public async Task RR1_live_note_of_the_cycle_blocks_the_edit()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        Assert.True(IsOpenCycleRefusal(await ChangeIssuerAsync(s)));
    }

    [Fact]
    public async Task RR1_recent_uncertain_creation_blocks_the_edit()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Unknown, draftEntry: null,
            age: TimeSpan.FromMinutes(1));

        Assert.True(IsOpenCycleRefusal(await ChangeIssuerAsync(s)));
    }

    /// <summary>RR1: no STANDALONE (porta do ERP nula) nada é consultado — nem o registro de pedidos, nem o SAP.</summary>
    [Fact]
    public async Task RR1_standalone_never_consults_anything()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);

        Assert.False(IsOpenCycleRefusal(await ChangeIssuerAsync(s, new NullPurchaseInvoiceErpDocument())));
        Assert.Equal((0, 0), (s.Sap.DraftStateLookups, s.Sap.PurchaseInvoiceLookups));
    }

    // ---------- RR2 ----------

    [Fact]
    public async Task RR2_resolved_cleanup_text_never_reaches_the_strip_of_the_purchase_document()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Failed,
            error: $"{SapDraftOrphanCleaner.ResolvedPrefix} nenhum esboço aberto nem nota com esta referência no SAP; nada a apagar.");

        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task RR2_cleanup_text_that_asks_for_a_check_still_shows()
    {
        var s = await CreateAsync();
        var text = $"{SapDraftOrphanCleaner.ResolvedPrefix} o esboço 1 virou a nota 2 (DocEntry 3) no SAP. Precisa de análise.";
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Unknown, error: text);

        Assert.Equal(text, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    // ---------- RR3, RR4: limpeza de órfãos ----------

    private static SapDraftOrphanCleaner Cleaner(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return new SapDraftOrphanCleaner(s.Db.Context, s.Sap, s.Log, TimeProvider.System,
            NullLogger<SapDraftOrphanCleaner>.Instance, s.Options, new SapInvoiceDraftKeyLookup(s.SapDb), s.Lock);
    }

    [Fact]
    public async Task RR3_delete_failure_without_a_sap_refusal_records_a_business_text()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.PurchaseInvoiceDraftByReference = new SapDocumentResult(DraftEntry, null, 1500m, null, null, []);
        s.Sap.FailDeleteWith = new InvalidOperationException("socket fechado pelo servidor remoto");

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var deletion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapDraftOrphanCleaner.PurchaseDeleteFailedError, deletion.LastError);
        Assert.DoesNotContain("socket", await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task RR3_check_failure_after_the_delete_records_a_business_text()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.PurchaseInvoiceDraftByReference = new SapDocumentResult(DraftEntry, null, 1500m, null, null, []);
        s.Sap.AfterDelete = () => s.Sap.FailFindPurchaseInvoiceWith = new TimeoutException("The operation has timed out.");

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var deletion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Unknown, deletion.Status);
        Assert.DoesNotContain("timed out", deletion.LastError);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, deletion.LastError);
    }

    /// <summary>
    /// RR4: o esboço do ciclo continua ABERTO pelo DocEntry, mas a busca pela referência não o acha (fornecedor trocado no
    /// Pendente ou Comments editado no SAP): nunca é dado como resolvido — é apagado pela exclusão guardada.
    /// </summary>
    [Fact]
    public async Task RR4_open_draft_not_found_by_reference_is_deleted_never_declared_gone()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        var rows = await s.RequestsAsync();
        Assert.Equal(SapRequestStatus.Succeeded, rows.Single(r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    // ---------- RR6: nome da natureza ----------

    private sealed class CountingUsages(IUsage inner, Exception? failWith = null) : IUsage
    {
        public int Reads { get; private set; }
        public Task<IEnumerable<UsageModel>> GetAllAsync() { Reads++; return failWith is null ? inner.GetAllAsync() : throw failWith; }
        public Task<UsageModel?> GetByIdAsync(int key) { Reads++; return failWith is null ? inner.GetByIdAsync(key) : throw failWith; }
        public Task<UsageModel> CreateAsync(UsageModel model) => inner.CreateAsync(model);
        public Task<UsageModel?> UpdateAsync(int key, UsageModel model) => inner.UpdateAsync(key, model);
        public Task<bool> DeleteAsync(int key) => inner.DeleteAsync(key);
        public IQueryable<UsageModel> QueryAll() => inner.QueryAll();
    }

    private static PurchaseInvoicesTaxApplyService Apply(PurchaseInvoiceSapScenario s, IUsage usages) =>
        new(s.Db, TaxTestServices.Gate(s.Db, "SAPB1"), usages, PurchaseNfeTestSeed.Partners(), new IbsCbsRatesService(s.Db),
            new RuralContributionRatesService(s.Db));

    [Fact]
    public async Task RR6_usage_names_are_read_once_per_request()
    {
        var s = await CreateAsync();
        var usages = new CountingUsages(new SiagroB1.Application.Services.UsageService(s.Db, NullLogger<SiagroB1.Application.Services.UsageService>.Instance));
        var apply = Apply(s, usages);

        foreach (var _ in Enumerable.Range(0, 3))
            await apply.ResolveUsageNameAsync(new PurchaseInvoiceItem { UsageCode = s.PurchaseUsage }, codeChanged: true);

        Assert.Equal(1, usages.Reads);
    }

    [Fact]
    public async Task RR6_unreadable_usages_refuse_in_portuguese()
    {
        var s = await CreateAsync();
        var apply = Apply(s, new CountingUsages(null!, new DefaultException("Error fetching entity")));

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            apply.ResolveUsageNameAsync(new PurchaseInvoiceItem { UsageCode = 47 }, codeChanged: true));

        Assert.Equal(PurchaseInvoicesTaxApplyService.UsageReadFailedMessage, e.Message);
    }

    /// <summary>RR6: linha legada com código sumido do OUSG e sem nome: o PATCH que não mexe na natureza grava.</summary>
    [Fact]
    public async Task RR6_legacy_line_with_a_vanished_usage_still_saves_when_the_usage_is_not_touched()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => (d.Items.Single().UsageCode, d.Items.Single().UsageName) = (987654, null));
        s.Db.Context.ChangeTracker.Clear();
        var line = await s.Db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(l => l.PurchaseInvoiceKey == s.Key);
        line.Quantity = 900m;

        await new PurchaseInvoicesItemsUpdateService(s.Db, new FakeItemService(new Dictionary<string, string> { ["TRIGO"] = "TRIGO" }),
            TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), "SAPB1")).ExecuteAsync(line.Key!.Value, line, "tester");

        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(900m, (await s.Db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(l => l.Key == line.Key)).Quantity);
    }

    // ---------- RR7 ----------

    [Theory]
    [InlineData("rate")]
    [InlineData("base")]
    [InlineData("value")]
    public async Task RR7_tax_number_outside_the_column_leaves_it_zero_and_confirms_with_the_tax_warning(string field)
    {
        var s = await CreateAsync();
        var inner = s.Sap.BeforeConvert!;
        s.Sap.BeforeConvert = draft =>
        {
            inner(draft);
            var icms = s.SapDb.SapPurchaseInvoiceLineTaxes.Single(t => t.DocEntry == DocEntry && t.StaType == 1);
            switch (field)
            {
                case "rate": icms.TaxRate = 1500m; break;
                case "base": icms.BaseSum = 1e17m; break;
                default: icms.TaxSum = -1e17m; break;
            }
            s.SapDb.SaveChanges();
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        var line = saved.Items.Single();
        Assert.Equal(0m, field switch { "rate" => line.IcmsRate, "base" => line.IcmsBase, _ => line.IcmsValue });
        await SapPurchaseInvoiceReadBackColumnsTests.AssertEverythingFitsTheColumnsAsync(s);
    }

    // ---------- RR8: o falso efetiva de novo como o SAP ----------

    [Fact]
    public async Task RR8_converting_an_already_converted_purchase_draft_creates_a_second_live_note_in_the_fake()
    {
        var s = await CreateAsync();
        await s.ConfirmAsync();

        await s.Sap.ConvertDraftAsync(DraftEntry);

        var live = await s.SapDb.SapPurchaseInvoices.AsNoTracking()
            .Where(n => n.DraftKey == DraftEntry && (n.Canceled == null || n.Canceled == "N")).ToListAsync();
        Assert.Equal(2, live.Count);
        Assert.Single(live.Select(n => (n.Serial, n.SeriesStr)).Distinct());
        Assert.Equal(2, live.Select(n => n.DocEntry).Distinct().Count());
    }

    // ---------- ajuste final: N1, N2, N4 ----------

    private static SapDraftOrphanCleaner CleanerWithoutDraftKeyLookup(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return new SapDraftOrphanCleaner(s.Db.Context, s.Sap, s.Log, TimeProvider.System,
            NullLogger<SapDraftOrphanCleaner>.Instance, s.Options, null, s.Lock);
    }

    /// <summary>
    /// N1: a limpeza apagou o esboço e a conferência de depois achou a nota — o pedido de exclusão (o mais recente) pede
    /// conferência e aparece na faixa do documento de entrada.
    /// </summary>
    [Fact]
    public async Task N1_note_found_after_the_cleanup_delete_shows_on_the_strip_asking_for_a_check()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.PurchaseInvoiceDraftByReference = new SapDocumentResult(DraftEntry, null, 1500m, null, null, []);
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(139400, 5300, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var deletion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Unknown, deletion.Status);
        var strip = await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice);
        Assert.Equal(deletion.LastError, strip);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, strip);
        Assert.Contains("nota 5300", strip);
        Assert.EndsWith("Precisa de conferência.", strip);
    }

    /// <summary>
    /// N2: esboço aberto pelo DocEntry que a busca pela referência não acha — sem a leitura por draftKey não há como
    /// conferir a nota antes/depois: nada é apagado e o ciclo fica aberto (como P5).
    /// </summary>
    [Fact]
    public async Task N2_open_draft_missed_by_reference_is_not_deleted_without_the_draft_key_lookup()
    {
        var s = await CreateAsync();
        await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);

        await CleanerWithoutDraftKeyLookup(s).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.DoesNotContain(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>
    /// N4 (por que N2 exige o draftKey): depois da exclusão da RR4 a nota só é achável pelo draftKey (outro fornecedor ou
    /// Comments editado). Nada é dado como resolvido: o ciclo fica aberto para a adoção e o pedido de criação recebe a nota.
    /// </summary>
    [Fact]
    public async Task N4_note_found_only_by_draft_key_after_the_rr4_delete_keeps_the_cycle_open()
    {
        var s = await CreateAsync();
        var create = await AddRequestAsync(s, SapRequestOperation.CreateDraft, SapRequestStatus.Succeeded);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(139400, 5300, draftKey: DraftEntry, cardCode: "F-OUTRO");
            s.SapDb.SaveChanges();
        };

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        var rows = await s.RequestsAsync();
        Assert.Equal(SapRequestStatus.Unknown, rows.Single(r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        var created = rows.Single(r => r.Key == create.Key);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)139400), (created.Status, created.SapDocEntry));
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }
}
