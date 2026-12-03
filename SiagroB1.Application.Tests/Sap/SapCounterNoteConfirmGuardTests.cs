using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 4 (Task 8): em SAPB1, a contra-nota do produtor da filial ligada só confirma pela emissão da NF-e.
/// Outros documentos (contra-nota de filial desligada, Próprio sem nota do produtor) confirmam como sempre.
/// </summary>
public class SapCounterNoteConfirmGuardTests
{
    private static async Task<(CounterNoteSapScenario Scenario, Guid NoteKey)> CreateNoteAsync(Action<CounterNoteSapScenario>? tweak = null)
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var note = await s.Service().ExecuteAsync(s.ProducerKey, "tester");
        return (s, note.Key);
    }

    private static Task ConfirmAsync(CounterNoteSapScenario s, Guid key, bool afterNfe = false)
    {
        var confirm = TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(),
            issuanceGate: TaxTestServices.IssuanceGate(s.Db, "SAPB1"));
        return afterNfe ? confirm.ConfirmAfterNfeAsync(key, "tester") : confirm.ExecuteAsync(key, "tester");
    }

    private static async Task SetAsync(CounterNoteSapScenario s, Guid key, Action<SiagroB1.Domain.Entities.PurchaseInvoice> change)
    {
        var note = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == key);
        change(note);
        await s.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Counter_note_without_authorized_nfe_is_refused()
    {
        var (s, key) = await CreateNoteAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmAsync(s, key));

        Assert.Equal(PurchaseInvoicesConfirmService.SapCounterNoteIssueFirstMessage, e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Counter_note_with_authorized_nfe_confirms()
    {
        var (s, key) = await CreateNoteAsync();
        await SetAsync(s, key, n => n.NfeStatus = NfeStatus.Authorized);

        await ConfirmAsync(s, key);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Confirm_after_nfe_confirms_the_authorized_counter_note()
    {
        var (s, key) = await CreateNoteAsync();
        await SetAsync(s, key, n => n.NfeStatus = NfeStatus.Authorized);

        await ConfirmAsync(s, key, afterNfe: true);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Counter_note_of_a_branch_without_the_rule_confirms_as_before()
    {
        var (s, key) = await CreateNoteAsync();
        await SetAsync(s, key, n => { });
        var branch = await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesNfe = false;
        await s.Db.SaveChangesAsync();

        await ConfirmAsync(s, key);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Own_note_without_producer_invoice_confirms_as_before()
    {
        var (s, key) = await CreateNoteAsync();
        await SetAsync(s, key, n => n.ProducerInvoiceKey = null);

        await ConfirmAsync(s, key);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }
}
