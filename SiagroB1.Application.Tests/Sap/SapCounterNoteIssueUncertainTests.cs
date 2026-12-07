using Microsoft.EntityFrameworkCore;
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

    /// <summary>Revisão da Task 9 (1): a nota viva já vinculada a outro documento do Siagro nunca é adotada.</summary>
    [Fact]
    public async Task Live_note_already_linked_to_another_document_is_never_adopted()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();
        var other = await h.S.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == h.NoteKey);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000999";
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.SapDocEntry = DocEntry;
        other.SapDocNum = DocNum;
        h.S.Db.Context.PurchaseInvoices.Add(other);
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapCounterNoteIssueService.NoteOfAnotherDocumentMessage, DocNum, "DE000999"), e.Message);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        await AssertNothingSavedAsync(h);

        // A rodada (só adoção) recusa igual, com o número da nota para o aviso do documento.
        h.NewRequest();
        var round = await Assert.ThrowsAsync<SapCounterNoteIssueService.AdoptionRefusedException>(async () =>
            await h.Service().AdoptPreviousAsync(await h.NoteAsync(), "sync"));
        Assert.Equal((e.Message, DocNum), (round.Message, round.DocNum));
        await AssertNothingSavedAsync(h);
    }

    /// <summary>GAC-1226 fatia 5: a devolução guarda o DocEntry da ORPC (sequência própria); o mesmo número nela não bloqueia.</summary>
    [Fact]
    public async Task Purchase_return_holding_the_same_number_does_not_block_the_adoption()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();
        var other = await h.S.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == h.NoteKey);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000998";
        other.InvoiceType = PurchaseInvoiceType.Return;
        other.IsNfeReturn = true;
        other.ProducerInvoiceKey = null;
        other.SapDocEntry = DocEntry;
        h.S.Db.Context.PurchaseInvoices.Add(other);
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();

        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
    }

    /// <summary>
    /// Revisão da Task 9 (2): a nota adotada leva a data DELA (OPCH.DocDate) como emissão e lançamento, e é o mês dessa data
    /// que precisa estar aberto — não o de hoje.
    /// </summary>
    [Fact]
    public async Task Adopted_note_takes_the_sap_note_date_and_checks_that_month()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest(); // a gravação que caiu deixou a nota rastreada no contexto compartilhado
        var noteDate = new DateTime(2026, 11, 28);
        var opch = h.S.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry);
        opch.DocDate = noteDate;
        await h.S.SapDb.SaveChangesAsync();
        h.S.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();

        var refused = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Contains("está fechado", refused.Message);
        await AssertNothingSavedAsync(h);

        var period = await h.S.Db.Context.FiscalStockPeriods.SingleAsync(p => p.Year == 2026 && p.Month == 11);
        period.Status = FiscalStockPeriodStatus.Open;
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        var saved = await h.NoteAsync();
        Assert.Equal(((DateTime?)noteDate, (DateTime?)noteDate), (saved.IssueDate, saved.PostingDate));
        Assert.Equal((1, 1), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
    }

    /// <summary>
    /// Spec §6.3 passo 1: com o mês de hoje fechado, a emissão recusa ANTES de qualquer escrita no SAP — o esboço que sobrou
    /// da tentativa anterior não é apagado, nada é criado e nenhum pedido novo é registrado.
    /// </summary>
    [Fact]
    public async Task Closed_current_month_refuses_before_replacing_a_leftover_draft()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        h.Sap.FailConvertWith = null;
        h.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        h.B.Clock.Advance(Settled);
        var today = SapSalesInvoiceIssueService.BrasiliaToday(h.B.Clock);
        h.NewRequest();
        h.S.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = today.Year, Month = today.Month, Status = FiscalStockPeriodStatus.Closed });
        await h.S.Db.SaveChangesAsync();
        var requestsBefore = (await h.RequestsAsync()).Count;
        h.NewRequest();

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Contains("está fechado", e.Message);
        Assert.Empty(h.Sap.DeletedDrafts);
        Assert.Equal((1, 0), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));
        Assert.Equal(requestsBefore, (await h.RequestsAsync()).Count);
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
