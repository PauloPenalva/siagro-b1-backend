using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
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
