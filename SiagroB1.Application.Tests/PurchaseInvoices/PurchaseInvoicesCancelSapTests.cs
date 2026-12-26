using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.PurchaseInvoices.PurchaseInvoicesReverseSapTests;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Cancelar o Documento de Entrada acompanhado em SAPB1 (GAC-1226 fatia 3, Task 8, spec §6.4): Confirmado → o mesmo passo
/// do estorno no SAP, por último, e depois o cancelamento como hoje; Pendente → o SAP não é tocado.
/// </summary>
public class PurchaseInvoicesCancelSapTests
{
    [Fact]
    public async Task Confirmed_tracked_document_cancels_the_note_and_is_cancelled()
    {
        var s = await ConfirmedAsync();
        var reference = (await s.RequestsAsync()).First(r => r.Operation == SapRequestOperation.CreateDraft).Reference;

        await s.CancelAsync();

        Assert.Equal([DocEntry], s.Sap.CancelledPurchaseInvoices);
        await AssertBackToPendingWithoutSapFieldsAsync(s, InvoiceStatus.Cancelled);
        var saved = await s.LoadAsync();
        Assert.Equal("tester", saved.CanceledBy);
        var cancel = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CancelInvoice);
        Assert.Equal((SapRequestStatus.Succeeded, reference), (cancel.Status, cancel.Reference));
        Assert.Equal((2, 2, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Sap_refusal_keeps_the_document_confirmed()
    {
        var s = await ConfirmedAsync();
        await SeedOtherPurchaseTitleAsync(s);
        const string sapMessage = "Não é possível cancelar: o título já foi pago.";
        s.Sap.FailCancelPurchaseInvoiceWith = new DefaultException(sapMessage);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(sapMessage, e.Message);
        await AssertStillConfirmedAsync(s);
        s.Db.Context.ChangeTracker.Clear();
        Assert.All(s.Db.Context.FinancialDocuments.Where(d => d.OriginKey == s.Key).ToList(),
            d => Assert.Equal(FinancialDocumentStatus.Open, d.Status));
        Assert.Equal(sapMessage, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    [Fact]
    public async Task Siagro_rule_refusal_never_calls_sap()
    {
        var s = await ConfirmedAsync();
        await SeedCounterNoteAsync(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Contains("contra-nota", e.Message);
        await AssertNoSapCancelAsync(s);
    }

    [Fact]
    public async Task Unknown_cancel_result_with_note_still_alive_refuses()
    {
        var s = await ConfirmedAsync();
        s.Sap.FailCancelPurchaseInvoiceWith = new SapResultUnknownException("O SAP não respondeu a tempo.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(SapPurchaseInvoicePostService.CancelUnconfirmedMessage, e.Message);
        await AssertStillConfirmedAsync(s);
    }

    [Fact]
    public async Task Pending_tracked_document_is_cancelled_without_touching_sap()
    {
        var s = await CreateAsync();

        await s.CancelAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal(0, s.Counting.Begins);
        Assert.Equal((1, 0), (s.Lock.LockAttempts, s.Lock.LocksHeld));
    }

    // ---------- nota adotada do fiscal (GAC-1226 A2) ----------

    private const string AdoptedMessage =
        "Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha.";

    [Fact]
    public async Task Cancel_refuses_adopted_document_and_calls_nothing()
    {
        var s = await AdoptedAsync();
        await SeedOtherPurchaseTitleAsync(s);
        var accounting = new QueueingAccounting(s.Db.Context);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync(accounting: accounting));

        Assert.Equal(AdoptedMessage, e.Message);
        await AssertSapUntouchedAsync(s);
        await AssertStillConfirmedAsync(s);
        var saved = await s.LoadAsync();
        Assert.True(saved.SapAdopted);
        Assert.True(string.IsNullOrEmpty(saved.CanceledBy));
        Assert.Equal((0, 0), (accounting.Reversals, s.Counting.Begins));
        Assert.Equal(FinancialDocumentStatus.Open, s.Db.Context.FinancialDocuments.Single(d => d.OriginKey == s.Key).Status);
    }

    [Fact]
    public async Task EnsureCanCancel_refuses_adopted()
    {
        var s = await AdoptedAsync();
        var service = new PurchaseInvoicesCancelService(s.Db,
            FinancialDocumentTestServices.OtherPurchase(s.Db, null, "SAPB1", new FakeBusinessPartnerService()), erp: s.Service());

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.EnsureCanCancelAsync(s.Key));

        Assert.Equal(AdoptedMessage, e.Message);
        await AssertSapUntouchedAsync(s);
    }

    // ---------- G1: Pendente com tentativa anterior no SAP ----------

    private const string PreviousReference = "A1B2C3D4E5F6";

    /// <summary>Tentativa anterior de confirmar: o esboço <see cref="DraftEntry"/> criado (pedido Succeeded) e aberto no SAP.</summary>
    private static async Task<PurchaseInvoiceSapScenario> PendingWithPreviousAttemptAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, PreviousReference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
        return s;
    }

    [Fact]
    public async Task Pending_with_a_live_note_of_a_previous_attempt_refuses_and_nothing_changes()
    {
        var s = await PendingWithPreviousAttemptAsync();
        s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.LiveNoteOnCancelMessage, DocNum), e.Message);
        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.True(string.IsNullOrEmpty(saved.CanceledBy));
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Pending_with_a_leftover_open_draft_deletes_it_and_cancels()
    {
        var s = await PendingWithPreviousAttemptAsync();

        await s.CancelAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        var delete = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal((SapRequestStatus.Succeeded, PreviousReference), (delete.Status, delete.Reference));
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task Pending_whose_previous_attempt_cannot_be_read_refuses_with_the_read_message()
    {
        var s = await PendingWithPreviousAttemptAsync();
        s.Sap.FailDraftStateWith = new TimeoutException("Service Layer lenta");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    // ---------- rodada de acabamento (P1): textos do Cancelar ----------

    /// <summary>P1: o SAP RECUSA apagar o esboço que sobrou → o motivo dele e "apague no SAP e cancele de novo".</summary>
    [Fact]
    public async Task P1_sap_refusing_the_leftover_draft_delete_says_why_and_to_cancel_again()
    {
        var s = await PendingWithPreviousAttemptAsync();
        s.Sap.FailDeleteWith = new DefaultException("O SAP recusou: Documento bloqueado por outro usuário.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.LeftoverDraftDeleteRefusedMessage, DraftEntry,
            "O SAP recusou: Documento bloqueado por outro usuário", "cancele"), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    /// <summary>P1: o DELETE falhou sem recusa do SAP (sem resposta) → nunca "tente excluir" no Cancelar; texto neutro.</summary>
    [Fact]
    public async Task P1_leftover_draft_delete_without_answer_never_says_delete_on_cancel()
    {
        var s = await PendingWithPreviousAttemptAsync();
        s.Sap.FailDeleteEntries.Add(DraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.DoesNotContain("excluir", e.Message);
        Assert.StartsWith("O esboço da nota de entrada deixado no SAP", e.Message);
        Assert.EndsWith("aguarde alguns minutos e tente de novo.", e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    /// <summary>P1: efetivação incerta e recente → texto neutro (antes: "confirme de novo"), nada apagado.</summary>
    [Fact]
    public async Task P1_recent_uncertain_conversion_says_wait_and_try_again()
    {
        var s = await PendingWithPreviousAttemptAsync();
        var convert = await s.Log.OpenAsync(s.Key, SapRequestOperation.ConvertDraft, PreviousReference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(convert, SapRequestStatus.Unknown, draftEntry: DraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(SapPurchaseInvoicePostService.LeftoverUnconfirmedMessage, e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Pending_without_an_open_cycle_reads_nothing_in_sap()
    {
        var s = await CreateAsync();

        await s.CancelAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((0, 0, 0), (s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups, s.Sap.PurchaseInvoiceReferencesLookedUp.Count));
        Assert.Empty(await s.RequestsAsync());
    }

    [Fact]
    public async Task Standalone_port_cancels_a_pending_document_with_a_previous_attempt_as_today()
    {
        var s = await PendingWithPreviousAttemptAsync();
        s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        await s.CancelAsync(erp: new SiagroB1.Application.Services.PurchaseInvoices.NullPurchaseInvoiceErpDocument());

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal(0, s.Sap.DraftStateLookups);
    }

    [Fact]
    public async Task Confirmed_before_tracking_is_cancelled_without_touching_sap()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.InvoiceStatus = InvoiceStatus.Confirmed);

        await s.CancelAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(0, s.Counting.Begins);
    }
}
