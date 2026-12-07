using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// A porta do "Emitir NF-e" do Documento de Entrada em SAPB1 (GAC-1226 fatia 5, Task 9): a devolução de compra acompanhada
/// vai ao serviço da devolução; a contra-nota ao da contra-nota; os demais Próprios são recusados com o texto novo.
/// </summary>
public class SapPurchaseInvoiceNfeIssuerDispatcherTests
{
    private static SapPurchaseInvoiceNfeIssuerDispatcher Dispatcher(PurchaseReturnIssueHarness h)
    {
        var b = h.B;
        var counterNote = new SapCounterNoteIssueService(b.Counting, TaxTestServices.IssuanceGate(h.S.Db, "SAPB1"), b.Sap,
            b.Log, b.Options, new SapPurchaseInvoiceReader(h.S.SapDb), b.Lock, b.Clock,
            NullLogger<SapCounterNoteIssueService>.Instance, new SapInvoiceDraftKeyLookup(h.S.SapDb));
        return new SapPurchaseInvoiceNfeIssuerDispatcher(counterNote, h.Service());
    }

    [Fact]
    public async Task Tracked_purchase_return_goes_to_the_return_issuer()
    {
        var h = await PurchaseReturnIssueHarness.CreateAsync();

        await Dispatcher(h).IssueAsync(h.ReturnKey, "tester", null);

        Assert.Single(h.Sap.CreatedPurchaseCreditNoteDrafts);
        Assert.Empty(h.Sap.CreatedPurchaseInvoiceDrafts);
        Assert.Equal((int?)PurchaseReturnIssueHarness.DocEntry, (await h.ReturnAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Counter_note_goes_to_the_counter_note_issuer()
    {
        var c = await CounterNoteIssueHarness.CreateAsync();
        var b = c.B;
        var reader = new SapPurchaseInvoiceReader(c.S.SapDb);
        var purchaseReturn = new SapPurchaseReturnIssueService(b.Counting, TaxTestServices.IssuanceGate(c.S.Db, "SAPB1"),
            b.Sap, b.Log, b.Options, reader, b.Lock, b.Clock, NullLogger<SapPurchaseReturnIssueService>.Instance,
            new SapPurchaseReturnBalance(c.S.Db, reader, NullLogger<SapPurchaseReturnBalance>.Instance));

        await new SapPurchaseInvoiceNfeIssuerDispatcher(c.Service(), purchaseReturn).IssueAsync(c.NoteKey, "tester", null);

        Assert.Single(c.Sap.CreatedPurchaseInvoiceDrafts);
        Assert.Empty(c.Sap.CreatedPurchaseCreditNoteDrafts);
        Assert.Equal((int?)CounterNoteIssueHarness.DocEntry, (await c.NoteAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Other_documents_are_refused_with_the_new_text()
    {
        var h = await PurchaseReturnIssueHarness.CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Dispatcher(h).IssueAsync(h.S.ThirdPartyKey, "tester", null));

        Assert.Equal("Em SAPB1 o Siagro emite só a contra-nota do produtor e a devolução de compra.", e.Message);
        Assert.Equal(SapCounterNoteIssueService.OnlyCounterNoteMessage, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    [Fact]
    public void Requires_no_series()
    {
        Assert.False(new SapPurchaseInvoiceNfeIssuerDispatcher(null!, null!).RequiresSeries);
    }
}
