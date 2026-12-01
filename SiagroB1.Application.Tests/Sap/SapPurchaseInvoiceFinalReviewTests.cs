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
            TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), "SAPB1"));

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
}
