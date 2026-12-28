using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Revisão final da nota de entrada (GAC-1226 fatia 3): ciclo fechado depois da recusa da efetivação (BE-M1), edição
/// dos campos que tiram o documento do acompanhamento com o ciclo aberto (BE-M4) e o número do SAP nas mensagens (BR-M3).
/// </summary>
public class SapPurchaseInvoiceFinalReviewTests
{
    private const string Refusal = "Data de lançamento fora do período permitido [OPCH.DocDate]";

    private static (int Lookups, int DraftStates, int Deletes) SapReads(PurchaseInvoiceSapScenario s) =>
        (s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups, s.Sap.DeletedDrafts.Count);

    private static async Task<PurchaseInvoiceSapScenario> RefusedConversionAsync()
    {
        var s = await CreateAsync();
        s.Sap.FailConvertWith = new DefaultException(Refusal);
        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        Assert.Equal(Refusal, e.Message);
        s.Sap.FailConvertWith = null;
        s.Db.Context.ChangeTracker.Clear();
        return s;
    }

    // ---------- BE-M1 ----------

    [Fact]
    public async Task BE_M1_refused_conversion_closes_its_own_cycle_and_the_strip_still_shows_the_refusal()
    {
        var s = await RefusedConversionAsync();

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        var requests = await s.RequestsAsync();
        // Sem linha nova: o CreateDraft do ciclo fecha Failed; a efetivação recusada continua a mais recente.
        Assert.Equal(new[] { SapRequestOperation.CreateDraft, SapRequestOperation.ConvertDraft }, requests.Select(r => r.Operation));
        Assert.All(requests, r => Assert.Equal(SapRequestStatus.Failed, r.Status));
        Assert.Equal(Refusal, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task BE_M1_cancel_after_a_refused_conversion_never_reads_sap()
    {
        var s = await RefusedConversionAsync();
        var before = SapReads(s);

        await s.CancelAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal(before, SapReads(s));
    }

    [Fact]
    public async Task BE_M1_delete_after_a_refused_conversion_never_reads_sap()
    {
        var s = await RefusedConversionAsync();
        var before = SapReads(s);

        await s.DeleteAsync();

        s.Db.Context.ChangeTracker.Clear();
        Assert.False(await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.Key == s.Key));
        Assert.Equal(before, SapReads(s));
    }

    [Fact]
    public async Task BE_M1_confirm_again_after_a_refused_conversion_starts_a_new_cycle_without_probing()
    {
        var s = await RefusedConversionAsync();
        s.ProgramNextPosting(131431, 139121, 5002);

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)139121), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal([131431], s.Sap.ConvertedDrafts);
    }

    /// <summary>BE-M1 na limpeza de órfãos: nada no SAP (nem esboço, nem nota, nem pelo draftKey) → o ciclo fecha.</summary>
    [Fact]
    public async Task BE_M1_orphan_cleaner_closes_the_cycle_when_nothing_is_left_in_sap()
    {
        var s = await CreateAsync();
        var create = new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key, Operation = SapRequestOperation.CreateDraft,
            Reference = "A1B2C3D4E5F6", Status = SapRequestStatus.Succeeded, SapDraftEntry = DraftEntry, CreatedBy = "tester",
            CreatedAt = DateTime.Now.AddMinutes(-20),
        };
        s.Db.Context.SapDocumentRequests.Add(create);
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await new SapDraftOrphanCleaner(s.Db.Context, s.Sap, s.Log, TimeProvider.System,
            NullLogger<SapDraftOrphanCleaner>.Instance, s.Options, new SapInvoiceDraftKeyLookup(s.SapDb), s.Lock)
            .ExecuteAsync(CancellationToken.None);

        var row = Assert.Single(await s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Failed, row.Status);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    // ---------- BE-M4 ----------

    private static PurchaseInvoicesUpdateService Update(PurchaseInvoiceSapScenario s) =>
        new(s.Db, PurchaseNfeTestSeed.Partners(), new FakeItemService(new Dictionary<string, string> { ["TRIGO"] = "TRIGO EM GRAOS" }),
            TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), "SAPB1"), erp: s.Service());

    private static async Task<PurchaseInvoice> DocumentAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == s.Key);
    }

    private static async Task OpenCycleAsync(PurchaseInvoiceSapScenario s)
    {
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "A1B2C3D4E5F6", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        // RR1: só trava com algo pendente no SAP — aqui, o esboço do ciclo ainda aberto.
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("type")]
    [InlineData("kind")]
    [InlineData("branch")]
    public async Task BE_M4_fields_that_take_the_document_out_of_tracking_are_refused_while_a_cycle_is_open(string field)
    {
        var s = await CreateAsync();
        await OpenCycleAsync(s);
        var document = await DocumentAsync(s);
        switch (field)
        {
            case "issuer": document.IssuerType = DocumentIssuerType.Own; break;
            case "type": document.InvoiceType = PurchaseInvoiceType.ValueComplement; break;
            case "kind": document.TaxDocumentKind = TaxDocumentKind.Other; break;
            case "branch": document.BranchCode = "02"; break;
        }

        var e = await Assert.ThrowsAsync<DefaultException>(() => Update(s).ExecuteAsync(s.Key, document, "tester"));

        Assert.Equal(PurchaseInvoicesUpdateService.OpenSapCycleMessage, e.Message);
        var saved = await s.LoadAsync();
        Assert.Equal((DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Normal, TaxDocumentKind.Nfe, "01"),
            (saved.IssuerType, saved.InvoiceType, saved.TaxDocumentKind, saved.BranchCode));
    }

    [Fact]
    public async Task BE_M4_other_fields_still_save_with_a_cycle_open()
    {
        var s = await CreateAsync();
        await OpenCycleAsync(s);
        var document = await DocumentAsync(s);
        document.Comments = "observação nova";

        await Update(s).ExecuteAsync(s.Key, document, "tester");

        Assert.Equal("observação nova", (await s.LoadAsync()).Comments);
    }

    [Fact]
    public async Task BE_M4_without_a_cycle_the_issuer_type_can_change_as_before()
    {
        var s = await CreateAsync();
        var document = await DocumentAsync(s);
        document.InvoiceType = PurchaseInvoiceType.ValueComplement;

        var e = await Record.ExceptionAsync(() => Update(s).ExecuteAsync(s.Key, document, "tester"));

        Assert.False(e is DefaultException { Message: PurchaseInvoicesUpdateService.OpenSapCycleMessage });
    }

    // ---------- BR-M3 ----------

    /// <summary>BR-M3: o pedido que registra o esboço virado nota cita o número da nota no SAP (DocNum), não o DocEntry.</summary>
    [Fact]
    public async Task BR_M3_draft_that_became_a_note_is_recorded_with_the_sap_doc_num()
    {
        var s = await CreateAsync();
        s.ProgramPosting(docTotal: 1400m);
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(139400, 5300, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };

        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Contains("nota 5300", conversion.LastError);
        Assert.DoesNotContain("139400", conversion.LastError);
    }

    /// <summary>BR-M3: a recusa por duplicidade cita o DocNum de OPCH (diferente do DocEntry).</summary>
    [Fact]
    public async Task BR_M3_duplicate_refusal_cites_the_doc_num()
    {
        var s = await CreateAsync();
        s.AddNote(139300, 7777);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal("A nota 992115/7 deste fornecedor já está lançada no SAP (nota de entrada 7777).", e.Message);
    }

    // ---------- BE-T1: commit do Confirmar que falha depois do SaveChanges ----------

    /// <summary>Rollback do SQL Server de verdade (o InMemory não desfaz) com o commit que falha.</summary>
    private sealed class CommitFailsUnitOfWork(SiagroB1.Infra.UnitOfWork inner) : SiagroB1.Infra.IUnitOfWork
    {
        private readonly SnapshotRollbackUnitOfWork _snapshot = new(inner);
        public SiagroB1.Infra.Context.AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => _snapshot.BeginTransactionAsync();
        public Task CommitAsync() => throw new InvalidOperationException("commit recusado pelo SQL Server");
        public Task RollbackAsync() => _snapshot.RollbackAsync();
        public Task SaveChangesAsync() => _snapshot.SaveChangesAsync();
    }

    private static Task ConfirmWithAsync(PurchaseInvoiceSapScenario s, SiagroB1.Infra.IUnitOfWork unit) =>
        TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(),
            confirmDb: unit).ExecuteAsync(s.Key, "tester");

    [Fact]
    public async Task BE_T1_commit_failure_with_real_rollback_leaves_pending_and_the_next_confirm_adopts()
    {
        var s = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithAsync(s, new CommitFailsUnitOfWork(s.Db)));

        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage, e.Message);
        var pending = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, (int?)null, (int?)null),
            (pending.InvoiceStatus, pending.SapDocEntry, pending.SapDocNum, pending.SapDraftEntry));
        Assert.Null(pending.Items.Single().SapTaxCode);
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));

        s.Db.Context.ChangeTracker.Clear();
        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Single(s.Sap.ConvertedDrafts);
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>
    /// BE-T1(b): commit ambíguo — o banco gravou e o cliente recebeu erro. O documento está certo (Confirmado com a nota):
    /// a faixa vermelha não pode continuar dizendo que o Siagro não gravou.
    /// </summary>
    [Fact]
    public async Task BE_T1_ambiguous_commit_never_leaves_the_save_failed_strip_on_the_confirmed_document()
    {
        var s = await CreateAsync();

        await Assert.ThrowsAsync<DefaultException>(() =>
            ConfirmWithAsync(s, new SiagroB1.Application.Tests.PurchaseInvoices.PurchaseInvoicesReverseSapTests.AmbiguousCommitUnitOfWork(s.Db)));

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    // ---------- BE-T3: a original cancelada achada pela referência ----------

    /// <summary>
    /// Reconfirmar depois do estorno com a busca pela referência devolvendo a ORIGINAL CANCELADA (o SAP real faz isso) e o
    /// ciclo dela ainda aberto (o registro do cancelamento se perdeu): a sonda roda e a cancelada nunca é adotada.
    /// </summary>
    [Fact]
    public async Task BE_T3_cancelled_original_found_by_reference_is_never_adopted_even_when_the_probe_runs()
    {
        var s = await CreateAsync();
        await s.ConfirmAsync();
        s.Db.Context.ChangeTracker.Clear();
        await s.ReverseAsync();
        // O pedido de cancelamento some (o registro falhou): o ciclo da nota cancelada continua aberto para a sonda.
        s.Db.Context.SapDocumentRequests.RemoveRange(
            s.Db.Context.SapDocumentRequests.Where(r => r.Operation == SapRequestOperation.CancelInvoice));
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        var original = s.Sap.PurchaseInvoiceByReference;
        Assert.Equal(DocEntry, original?.DocEntry);

        s.ProgramNextPosting(131431, 139121, 5002);
        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)139121), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal([DraftEntry, 131431], s.Sap.ConvertedDrafts);
        // A busca pela referência da tentativa anterior devolveu a original (cancelada); ela foi ignorada.
        Assert.Contains((await s.RequestsAsync()).First(r => r.Operation == SapRequestOperation.CreateDraft).Reference,
            s.Sap.PurchaseInvoiceReferencesLookedUp);
    }

    [Fact]
    public async Task BE_T3_hardened_fake_refuses_to_cancel_a_reversal_row_or_a_missing_note()
    {
        var s = await CreateAsync();
        s.AddNote(139300, 5300, canceled: "C");
        await s.SapDb.SaveChangesAsync();

        await Assert.ThrowsAsync<DefaultException>(() =>
            s.Sap.CancelDocumentAsync(SiagroB1.Domain.Dtos.Sap.SapMarketingDocument.PurchaseInvoice, 139300));
        await Assert.ThrowsAsync<DefaultException>(() =>
            s.Sap.CancelDocumentAsync(SiagroB1.Domain.Dtos.Sap.SapMarketingDocument.PurchaseInvoice, 424242));
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
    }

    [Fact]
    public async Task BE_T3_hardened_fake_refuses_to_convert_a_deleted_purchase_draft_and_matches_references_strictly()
    {
        var s = await CreateAsync();
        var draft = SiagroB1.Application.Services.SAP.SapPurchaseInvoiceDraftBuilder.Build(
            (await s.LoadAsync()), (await s.LoadAsync()).Items.ToList(),
            await s.Db.Context.Branchs.AsNoTracking().SingleAsync(b => b.Code == "01"), "ABCDEF123456", null,
            SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole.None, null);
        var created = await s.Sap.CreateDraftAsync(draft);
        await s.Sap.ConvertDraftAsync(created.DocEntry);

        Assert.NotNull(await s.Sap.FindDocumentByReferenceAsync(SiagroB1.Domain.Dtos.Sap.SapMarketingDocument.PurchaseInvoice,
            "ABCDEF123456", Supplier()));
        Assert.Null(await s.Sap.FindDocumentByReferenceAsync(SiagroB1.Domain.Dtos.Sap.SapMarketingDocument.PurchaseInvoice,
            "000000000000", Supplier()));

        await s.Sap.DeleteDraftAsync(created.DocEntry);
        await Assert.ThrowsAsync<DefaultException>(() => s.Sap.ConvertDraftAsync(created.DocEntry));
    }

    private static string Supplier() => PurchaseNfeTestSeed.Supplier;

    // ---------- BE-T4: -5002 com a nota viva ----------

    [Fact]
    public async Task BE_T4_sap_refusal_of_a_live_note_shows_the_sap_message_on_reverse_and_cancel()
    {
        var s = await CreateAsync();
        await s.ConfirmAsync();
        const string sapRefusal = "Documento já fechado [OPCH.DocStatus] (-5002)";
        s.Sap.FailCancelPurchaseInvoiceWith = new DefaultException(sapRefusal);

        s.Db.Context.ChangeTracker.Clear();
        var reverse = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());
        s.Db.Context.ChangeTracker.Clear();
        var cancel = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal((sapRefusal, sapRefusal), (reverse.Message, cancel.Message));
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(sapRefusal, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
    }

    // ---------- BE-T6: nota mista ----------

    /// <summary>
    /// BE-T6: Confirmar de ponta a ponta com nota MISTA — linha sem cobrança (remessa, utilização 56) e linha de compra.
    /// O total do SAP só conta a linha com cobrança; o imposto de cada linha é gravado.
    /// </summary>
    [Fact]
    public async Task BE_T6_mixed_note_with_a_free_of_charge_line_confirms_and_stores_the_tax_of_each_line()
    {
        var s = await CreateAsync();
        s.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = s.Key, ItemCode = "MILHO", ItemName = "MILHO EM GRAOS",
            UnitOfMeasureCode = "KG", Quantity = 1000m, UnitPrice = 0.8m, UsageCode = FreeOfChargeUsage,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        // Esboço na ordem do builder (MILHO, TRIGO): DocTotal só da compra (1.500), LineTotal cheio nas duas.
        s.Sap.NextDraft = new SiagroB1.Domain.Dtos.Sap.SapDocumentResult(DraftEntry, null, 1500m, null, null,
            [new("1910-F01", "1910", 800m), new("1102-F01", "1102", 1500m)]);
        s.Sap.PurchaseInvoiceAfterConvert = new SiagroB1.Domain.Dtos.Sap.SapDocumentResult(DocEntry, DocNum, 1500m, 992115, Series, []);
        s.Sap.BeforeConvert = draft =>
        {
            s.AddNote(DocEntry, DocNum, draftKey: draft);
            s.AdjustSapLine = l => { if (l.ItemCode == "MILHO") (l.TaxCode, l.CfopCode, l.CstCode) = ("1910-F01", "1910", "0.41"); };
            s.AddLine(DocEntry, 0, "MILHO", 800m);
            s.AdjustSapLine = null;
            s.AddLine(DocEntry, 1, "TRIGO", 1500m);
            s.SapDb.SaveChanges();
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry, (string?)null),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.SapPendingReason));
        var milho = saved.Items.Single(l => l.ItemCode == "MILHO");
        var trigo = saved.Items.Single(l => l.ItemCode == "TRIGO");
        Assert.Equal(("1910-F01", "1910", "41", 96m), (milho.SapTaxCode, milho.Cfop, milho.CstIcms, milho.IcmsValue));
        Assert.Equal(("1102-F01", "1102", "00", 180m), (trigo.SapTaxCode, trigo.Cfop, trigo.CstIcms, trigo.IcmsValue));
        Assert.Single(s.Sap.ConvertedDrafts);
    }

    // ---------- BE-M1 (testes): textos literais dos caminhos principais ----------

    [Fact]
    public async Task Literal_text_of_the_unit_refusal()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.Items.Single().UnitOfMeasureCode = "TON");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal("Linha 1 (TRIGO): a unidade TON é diferente da unidade de estoque do item no SAP (KG). Ajuste a quantidade e o preço para KG.",
            e.Message);
    }

    [Fact]
    public async Task Literal_text_of_the_line_charges_refusal()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.Items.Single().FreightValue = 10m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal("Este documento tem frete, seguro, desconto ou outras despesas na linha: lance esta nota no SAP.", e.Message);
    }

    [Fact]
    public async Task Literal_text_of_the_adopt_only_refusal()
    {
        var s = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(),
                confirmDb: s.Counting).ExecuteAsync(s.Key, "sync", adoptOnly: true));

        Assert.Equal("Nenhuma nota de entrada viva de uma tentativa anterior deste documento foi achada no SAP para adotar: nada foi lançado.",
            e.Message);
    }
}
