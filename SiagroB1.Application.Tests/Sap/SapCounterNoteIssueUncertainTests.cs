using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.CounterNoteIssueHarness;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da contra-nota depois de resultado incerto (GAC-1226 fatia 4, Task 9, Review Focus 2): a regra da
/// tentativa anterior da fatia 3 — nota viva conferida → adotada; esboço que sobrou → trocado; pedido incerto recente →
/// espera. Anti-objetivo de todo teste, com contagens EXATAS (P9): nunca duas contra-notas para o documento.
/// </summary>
public class SapCounterNoteIssueUncertainTests
{
    /// <summary>Mais velho que o tempo mínimo da venda (<c>HasSettled</c>).</summary>
    private static readonly TimeSpan Settled = SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1);

    private static SapResultUnknownException Timeout() => new("O SAP não respondeu a tempo.");

    private static async Task AssertIssuedWithAsync(CounterNoteIssueHarness h, int docEntry, int draftEntry)
    {
        var note = await h.NoteAsync();
        Assert.Equal(((int?)docEntry, (int?)draftEntry), (note.SapDocEntry, note.SapDraftEntry));
        Assert.Equal((NfeStatus.Processing, InvoiceStatus.Pending), (note.NfeStatus, note.InvoiceStatus));
        Assert.Equal(("000198247", "001"), (note.TaxDocumentNumber, note.TaxDocumentSeries));
        Assert.Equal(2.04m, note.SapWithheldAmount);
    }

    private static async Task AssertNothingSavedAsync(CounterNoteIssueHarness h)
    {
        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.None, (int?)null, InvoiceStatus.Pending), (note.NfeStatus, note.SapDocEntry, note.InvoiceStatus));
    }

    [Fact]
    public async Task Save_failure_after_the_note_then_next_issue_adopts_it_without_creating()
    {
        var h = await CreateAsync(realClock: true);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));

        Assert.Equal(SapCounterNoteIssueService.SaveFailedMessage, e.Message);
        var conversion = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        await AssertNothingSavedAsync(h);

        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        var adopted = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (adopted.Status, adopted.SapDocEntry));
    }

    [Fact]
    public async Task Timeout_on_convert_then_note_found_is_adopted()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.ConvertThenFailWith = Timeout();

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapCounterNoteIssueService.UnconfirmedMessage, e.Message);
        await AssertNothingSavedAsync(h);

        h.Sap.ConvertThenFailWith = null;
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
    }

    [Fact]
    public async Task Timeout_on_convert_within_the_settle_time_refuses()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        h.Sap.FailConvertWith = null;
        h.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        h.NewRequest();
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(SapCounterNoteIssueService.UnconfirmedMessage, e.Message);
        Assert.Equal((1, 0), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        Assert.Empty(h.Sap.DeletedDrafts);
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task Timeout_on_create_with_nothing_found_waits_the_settle_time_then_creates_one()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailCreateWith = Timeout();

        var first = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapCounterNoteIssueService.CreateUnconfirmedMessage, first.Message);

        h.Sap.FailCreateWith = null;
        h.NewRequest();
        var second = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapCounterNoteIssueService.CreateUnconfirmedMessage, second.Message);
        Assert.Equal((1, 0), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));

        h.B.Clock.Advance(Settled);
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal((2, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
    }

    [Fact]
    public async Task Leftover_open_draft_is_replaced_one_delete_one_new_draft_one_conversion()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        h.Sap.FailConvertWith = null;
        h.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        h.ProgramPosting(SecondDraftEntry, SecondDocEntry, SecondDocNum);
        h.B.Clock.Advance(Settled);
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        Assert.Equal([SecondDraftEntry], h.Sap.ConvertedDrafts);
        Assert.Equal(2, h.Sap.CreateAttempts);
    }

    [Fact]
    public async Task Live_note_with_another_total_is_refused_with_NoteMismatchMessage()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));

        h.NewRequest();
        await h.UpdateNoteAsync(n => n.Items.Single().UnitPrice = 130m);
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapCounterNoteIssueService.NoteMismatchMessage, DocNum, DocTotal), e.Message);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task Live_note_with_another_access_key_is_refused_with_NoteMismatchMessage()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        var opch = h.S.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry);
        opch.AccessKey = "35261199999999000199550010000009991000009999";
        await h.S.SapDb.SaveChangesAsync();

        h.NewRequest();
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapCounterNoteIssueService.NoteMismatchMessage, DocNum, DocTotal), e.Message);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        await AssertNothingSavedAsync(h);
    }

    // ---------- só adoção (para a rodada, Task 11b) ----------

    [Fact]
    public async Task AdoptPrevious_without_a_cycle_returns_false_and_calls_nothing()
    {
        var h = await CreateAsync(realClock: true);
        var note = await h.NoteAsync();

        Assert.False(await h.Service().AdoptPreviousAsync(note, "sync"));

        Assert.Equal((0, 0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseInvoiceLookups, h.Sap.DraftStateLookups,
            h.Sap.ConvertedDrafts.Count));
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task AdoptPrevious_adopts_the_live_note_and_saves_like_the_issuance()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();
        var note = await h.NoteAsync();

        Assert.True(await h.Service().AdoptPreviousAsync(note, "sync"));

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal(SapSalesInvoiceIssueService.SentReason, (await h.NoteAsync()).NfeStatusReason);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        var adopted = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (adopted.Status, adopted.SapDocEntry));
    }

    /// <summary>O esboço aberto como a busca pela referência o devolve.</summary>
    private static SapDocumentResult OpenDraft(int draftEntry) =>
        new(draftEntry, null, DocTotal, null, null, [new SapDocumentLineResult(null, null, 125m)], WTAmount: WithheldTotal);
}
