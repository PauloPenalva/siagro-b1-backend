using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.PurchaseReturnIssueHarness;
using FailingSaveUnitOfWork = SiagroB1.Application.Tests.Sap.CounterNoteIssueHarness.FailingSaveUnitOfWork;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da devolução de compra depois de resultado incerto (GAC-1226 fatia 5, Task 9, Review Focus 3): nota de
/// crédito viva conferida → adotada; esboço que sobrou → trocado; pedido incerto recente → espera. Anti-objetivo de todo
/// teste, com contagens EXATAS: nunca duas notas de crédito para a devolução.
/// </summary>
public class SapPurchaseReturnIssueUncertainTests
{
    private static readonly TimeSpan Settled = SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1);

    private static SapResultUnknownException Timeout() => new("O SAP não respondeu a tempo.");

    private static async Task AssertIssuedWithAsync(PurchaseReturnIssueHarness h, int docEntry, int draftEntry)
    {
        var saved = await h.ReturnAsync();
        Assert.Equal(((int?)docEntry, (int?)draftEntry), (saved.SapDocEntry, saved.SapDraftEntry));
        Assert.Equal((NfeStatus.Processing, InvoiceStatus.Pending), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal((0.10m, "E009"), (saved.SapWithheldAmount, saved.SapWithholdingCodes));
    }

    private static async Task AssertNothingSavedAsync(PurchaseReturnIssueHarness h)
    {
        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.None, (int?)null, InvoiceStatus.Pending), (saved.NfeStatus, saved.SapDocEntry, saved.InvoiceStatus));
    }

    [Fact]
    public async Task Save_failure_after_the_note_then_next_issue_adopts_it_without_creating()
    {
        var h = await CreateAsync(realClock: true);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));

        Assert.Equal(SapPurchaseReturnIssueService.SaveFailedMessage, e.Message);
        var conversion = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        await AssertNothingSavedAsync(h);

        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal(1, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
        var adopted = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (adopted.Status, adopted.SapDocEntry));
    }

    /// <summary>
    /// Ruling R3 (b): a efetivação incerta (ConvertDraft Unknown) da devolução aparece na faixa enquanto o documento não
    /// aponta a nota; quando aponta (commit ambíguo), a faixa fica limpa.
    /// </summary>
    [Fact]
    public async Task Unknown_conversion_shows_in_the_banner_until_the_return_points_to_the_note()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();

        Assert.Equal(SapPurchaseReturnIssueService.SaveFailedMessage, await h.B.Log.LastErrorAsync(h.ReturnKey,
            SapRequestDocumentType.PurchaseInvoice, SapRequestDocumentType.PurchaseReturn));

        await h.UpdateReturnAsync(r => r.SapDocEntry = DocEntry);
        Assert.Equal(string.Empty, await h.B.Log.LastErrorAsync(h.ReturnKey,
            SapRequestDocumentType.PurchaseInvoice, SapRequestDocumentType.PurchaseReturn));
    }

    [Fact]
    public async Task Timeout_on_convert_then_note_found_is_adopted()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.ConvertThenFailWith = Timeout();

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapPurchaseReturnIssueService.UnconfirmedMessage, e.Message);
        await AssertNothingSavedAsync(h);

        h.Sap.ConvertThenFailWith = null;
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal(1, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Timeout_on_convert_within_the_settle_time_refuses()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        h.Sap.FailConvertWith = null;
        h.Sap.PurchaseCreditNoteDraftByReference = OpenDraft(DraftEntry);
        h.NewRequest();
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(SapPurchaseReturnIssueService.UnconfirmedMessage, e.Message);
        Assert.Equal(1, h.Sap.CreateAttempts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        Assert.Empty(h.Sap.DeletedDrafts);
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task Timeout_on_create_with_nothing_found_waits_the_settle_time_then_creates_one()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailCreateWith = Timeout();

        var first = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapPurchaseReturnIssueService.CreateUnconfirmedMessage, first.Message);

        h.Sap.FailCreateWith = null;
        h.NewRequest();
        var second = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());
        Assert.Equal(SapPurchaseReturnIssueService.CreateUnconfirmedMessage, second.Message);
        Assert.Equal((1, 0), (h.Sap.CreateAttempts, h.Sap.ConvertedDrafts.Count));

        h.B.Clock.Advance(Settled);
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal(2, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Leftover_open_draft_is_replaced_one_delete_one_new_draft_one_conversion()
    {
        var h = await CreateAsync(realClock: true);
        h.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        h.Sap.FailConvertWith = null;
        h.Sap.PurchaseCreditNoteDraftByReference = OpenDraft(DraftEntry);
        h.ProgramPosting(SecondDraftEntry, SecondDocEntry);
        h.B.Clock.Advance(Settled);
        h.NewRequest();
        await h.IssueAsync();

        await AssertIssuedWithAsync(h, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        Assert.Equal(2, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
        Assert.Equal([SecondDraftEntry], h.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Live_note_with_another_total_is_refused_with_NoteMismatchMessage()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));

        h.NewRequest();
        await h.UpdateReturnAsync(r => r.Items.Single().UnitPrice = 1.30m);
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapPurchaseReturnIssueService.NoteMismatchMessage, DocEntry, DocTotal), e.Message);
        Assert.Equal(1, h.Sap.CreateAttempts);
        // Só a efetivação da primeira tentativa: nenhuma nova por causa da nota divergente.
        Assert.Single(h.Sap.ConvertedDrafts);
        await AssertNothingSavedAsync(h);
    }

    // ---------- só adoção (para a rodada, Task 10) ----------

    [Fact]
    public async Task AdoptPrevious_without_a_cycle_returns_false_and_calls_nothing()
    {
        var h = await CreateAsync(realClock: true);

        Assert.False(await h.Service().AdoptPreviousAsync(await h.ReturnAsync(), "sync"));

        Assert.Equal((0, 0, 0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseCreditNoteLookups,
            h.Sap.PurchaseCreditNoteDraftLookups.Count, h.Sap.DraftStateLookups, h.Sap.ConvertedDrafts.Count));
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task AdoptPrevious_adopts_the_live_note_and_saves_like_the_issuance()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();

        Assert.True(await h.Service().AdoptPreviousAsync(await h.ReturnAsync(), "sync"));

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        var saved = await h.ReturnAsync();
        Assert.Equal((SapSalesInvoiceIssueService.SentReason, "000198257"), (saved.NfeStatusReason, saved.TaxDocumentNumber));
        Assert.Equal(1, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
        var adopted = (await h.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (adopted.Status, adopted.SapDocEntry));
    }

    /// <summary>
    /// Revisão 1 (Important 2): a ORPC desta devolução, efetivada e não gravada, está viva na RPC1 com a quantidade toda.
    /// O saldo do SAP não pode contá-la como "devolvida por fora": a próxima emissão a adota.
    /// </summary>
    [Fact]
    public async Task Full_quantity_note_left_by_a_failed_save_is_adopted_not_refused_on_the_sap_balance()
    {
        var h = await CreateAsync(realClock: true, quantity: 100m);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();

        await h.IssueAsync();

        await AssertIssuedWithAsync(h, DocEntry, DraftEntry);
        Assert.Equal(1, h.Sap.CreateAttempts);
        Assert.Single(h.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task AdoptPrevious_origin_withholding_read_failure_gives_the_withholding_message()
    {
        var h = await CreateAsync(realClock: true);
        await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(new FailingSaveUnitOfWork(h.S.Db)));
        h.NewRequest();

        var e = await Assert.ThrowsAsync<DefaultException>(async () =>
            await h.Service(reader: new FailingOriginWithholdingReader(h.S.SapDb)).AdoptPreviousAsync(await h.ReturnAsync(), "sync"));

        Assert.Equal(string.Format(SapPurchaseReturnIssueService.WithholdingReadFailedMessage,
            PurchaseReturnSapScenario.ThirdPartyDocEntry), e.Message);
        await AssertNothingSavedAsync(h);
    }

    private sealed class FailingOriginWithholdingReader(SiagroB1.Infra.Context.SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapWithholdingRead> ReadWithholdingAsync(SiagroB1.Domain.Dtos.Sap.SapMarketingDocument kind,
            int docEntry, CancellationToken ct = default) =>
            kind == SiagroB1.Domain.Dtos.Sap.SapMarketingDocument.PurchaseInvoice
                ? throw new TimeoutException("banco do SAP lento")
                : base.ReadWithholdingAsync(kind, docEntry, ct);
    }
}
