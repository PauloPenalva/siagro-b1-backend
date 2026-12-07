using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Confirmar depois de resultado incerto (GAC-1226 fatia 3, Task 7, spec §6.2 "Falha"): o SAP não respondeu ou a gravação
/// do Siagro falhou, e a tentativa seguinte sonda a anterior pela referência e pelo esboço DELA — adota a nota viva,
/// efetiva o esboço que ficou aberto, troca o esboço de um documento editado, espera o tempo mínimo da venda antes de
/// criar outro. Anti-objetivo de todo teste: NUNCA duas notas para o documento (somando as tentativas).
/// </summary>
public class SapPurchaseInvoicePostUncertainTests
{
    private const int SecondDraftEntry = 131431;
    private const int SecondDocEntry = 139121;
    private const int SecondDocNum = 5002;

    /// <summary>Mais velho que o tempo mínimo da venda (a mesma regra, <c>HasSettled</c>).</summary>
    private static readonly TimeSpan Settled = SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1);

    private static SapResultUnknownException Timeout() => new("O SAP não respondeu a tempo.");

    /// <summary>
    /// O cenário com o relógio na hora real: os pedidos são gravados com <c>DateTime.Now</c> e o tempo mínimo compara com
    /// o relógio do serviço; "passado o tempo" é <c>Clock.Advance(Settled)</c>.
    /// </summary>
    private static async Task<PurchaseInvoiceSapScenario> ScenarioAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        return s;
    }

    /// <summary>O esboço aberto como a busca pela referência o devolve: número, série, total e linhas.</summary>
    private static SapDocumentResult OpenDraft(int draftEntry, int number = 992115, string series = "7", decimal total = 1500m) =>
        new(draftEntry, null, total, number, series, [new SapDocumentLineResult("1102-F01", "1102", total)]);

    /// <summary>Nova requisição: nada do que a anterior deixou no contexto (não gravado) vaza para a próxima.</summary>
    private static void NewRequest(PurchaseInvoiceSapScenario s) => s.Db.Context.ChangeTracker.Clear();

    /// <summary>Confirmar cuja gravação do Siagro falha depois do PostAsync (unidade de trabalho que lança no SaveChanges).</summary>
    private static Task ConfirmWithFailingSaveAsync(PurchaseInvoiceSapScenario s, bool failRollback = false) =>
        TaxTestServices.PurchaseConfirm(s.Db, s.Erp, PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(),
            confirmDb: new FailingSaveUnitOfWork(s.Db, failRollback)).ExecuteAsync(s.Key, "tester");

    /// <summary>A segunda tentativa cria o esboço <see cref="SecondDraftEntry"/>, que vira a nota <see cref="SecondDocEntry"/>.</summary>
    private static void ProgramSecondPosting(PurchaseInvoiceSapScenario s, int number = 992115)
    {
        s.Sap.NextDraft = new SapDocumentResult(SecondDraftEntry, null, 1500m, null, null,
            [new SapDocumentLineResult("1102-F01", "1102", 1500m)]);
        s.Sap.PurchaseInvoiceAfterConvert = new SapDocumentResult(SecondDocEntry, SecondDocNum, 1500m, number, Series, []);
        s.Sap.BeforeConvert = draft =>
        {
            s.AddNote(SecondDocEntry, SecondDocNum, draftKey: draft, number: number);
            s.AddLine(SecondDocEntry, 0, "TRIGO", 1500m);
            s.SapDb.SaveChanges();
        };
    }

    private static async Task EditNumberAsync(PurchaseInvoiceSapScenario s, string number)
    {
        NewRequest(s);
        await s.UpdateAsync(d =>
        {
            d.TaxDocumentNumber = number;
            d.ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, number);
        });
    }

    private static async Task<int> LiveNotesInSapAsync(PurchaseInvoiceSapScenario s) =>
        await s.SapDb.SapPurchaseInvoices.AsNoTracking().CountAsync(n => n.Canceled == null || n.Canceled == "N");

    private static async Task AssertConfirmedWithAsync(PurchaseInvoiceSapScenario s, int docEntry, int draftEntry)
    {
        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(((int?)docEntry, (int?)draftEntry), (saved.SapDocEntry, saved.SapDraftEntry));
        Assert.Equal("1102", saved.Items.Single().Cfop);
    }

    /// <summary>Anti-objetivo: no máximo uma efetivação e nunca dois esboços vivos (abertos) no SAP.</summary>
    private static async Task AssertNeverTwoAsync(PurchaseInvoiceSapScenario s)
    {
        Assert.True(s.Sap.ConvertedDrafts.Count <= 1);
        var open = 0;
        foreach (var entry in new[] { DraftEntry, SecondDraftEntry })
            if (await s.Sap.GetDraftStateAsync(entry) == SapDraftState.Open)
                open++;
        Assert.True(open <= 1);
    }

    private static async Task<string> FirstReferenceAsync(PurchaseInvoiceSapScenario s) =>
        (await s.RequestsAsync()).First(r => r.Operation == SapRequestOperation.CreateDraft).Reference;

    // ---------- Review Focus 1: a nota lançada e o Siagro que não gravou ----------

    [Fact]
    public async Task Note_posted_but_save_failed_is_adopted_by_the_next_confirm()
    {
        var s = await ScenarioAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));

        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage, e.Message);
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        // BR-C1b: a faixa mostra só a mensagem de negócio (o texto do EF vai para o log).
        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage,
            await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));

        // A nota viva do SAP é a DESTE documento: a duplicidade não a recusa, a confirmação a adota.
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal(DocNum, (await s.LoadAsync()).SapDocNum);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        // O pedido incerto é o da adoção: fechado Succeeded com a nota; a faixa limpa.
        var adopted = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (adopted.Status, adopted.SapDocEntry));
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(1, await LiveNotesInSapAsync(s));
    }

    [Fact]
    public async Task Timeout_on_convert_then_note_found_is_adopted_without_converting_again()
    {
        var s = await ScenarioAsync();
        s.Sap.ConvertThenFailWith = Timeout();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        var unknown = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Unknown, unknown.Status);
        // BR-C1b: só a mensagem de negócio no pedido, sem o texto técnico do timeout.
        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, unknown.LastError);

        s.Sap.ConvertThenFailWith = null;
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        Assert.True(s.Sap.ConvertedDrafts.Count <= 1);
    }

    [Fact]
    public async Task Timeout_on_convert_within_settle_time_refuses_and_writes_nothing()
    {
        var s = await ScenarioAsync();
        s.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        s.Sap.FailConvertWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        var before = await s.RequestsAsync();
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        var after = await s.RequestsAsync();
        Assert.Equal(before.Select(r => (r.Key, r.Status)), after.Select(r => (r.Key, r.Status)));
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();

        // F1: passado o tempo mínimo com o esboço velho ainda aberto, ele NUNCA é efetivado: exclusão guardada e esboço
        // novo do documento atual, uma efetivação só.
        ProgramSecondPosting(s);
        s.Clock.Advance(Settled);
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal([SecondDraftEntry], s.Sap.ConvertedDrafts);
        Assert.Equal(2, s.Sap.CreateAttempts);
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task Timeout_on_create_then_draft_found_by_reference_is_converted_once()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = Timeout();
        // O SAP criou o esboço; só a resposta se perdeu.
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);

        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        var create = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CreateDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DraftEntry), (create.Status, create.SapDraftEntry));
    }

    [Fact]
    public async Task Timeout_on_create_and_nothing_found_waits_the_settle_time_then_creates_one()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = Timeout();

        var first = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.CreateUnconfirmedMessage, first.Message);
        Assert.Equal(SapRequestStatus.Unknown, Assert.Single(await s.RequestsAsync()).Status);

        // Dentro do tempo mínimo: o esboço ainda pode aparecer — nada é criado.
        s.Sap.FailCreateWith = null;
        NewRequest(s);
        var second = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.CreateUnconfirmedMessage, second.Message);
        Assert.Equal(1, s.Sap.CreateAttempts);
        Assert.Single(await s.RequestsAsync());

        s.Clock.Advance(Settled);
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((2, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        var creates = (await s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.CreateDraft).ToList();
        Assert.Equal([SapRequestStatus.Failed, SapRequestStatus.Succeeded], creates.Select(r => r.Status));
    }

    // ---------- Item 1: a sonda usa a referência e o esboço da tentativa ANTERIOR ----------

    [Fact]
    public async Task Late_draft_is_found_by_the_previous_attempt_reference_and_replaced_never_converted()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        var previous = await FirstReferenceAsync(s);

        // O esboço aparece atrasado, achável SÓ pela referência da tentativa anterior.
        s.Sap.FailCreateWith = null;
        s.Sap.PurchaseInvoiceReferenceMatches = r => r == previous;
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
        ProgramSecondPosting(s);
        NewRequest(s);
        await s.ConfirmAsync();

        // F1: achado pela referência anterior (e só por ela), apagado com a guarda e trocado por um esboço novo.
        await AssertConfirmedWithAsync(s, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal([SecondDraftEntry], s.Sap.ConvertedDrafts);
        var delete = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal((SapRequestStatus.Succeeded, previous, (int?)DraftEntry), (delete.Status, delete.Reference, delete.SapDraftEntry));
        Assert.Contains(previous, s.Sap.PurchaseInvoiceReferencesLookedUp);
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task Note_found_only_by_the_previous_reference_is_reread_and_adopted()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        var previous = await FirstReferenceAsync(s);

        // O esboço nasceu e alguém o efetivou no SAP: nenhum esboço aberto, a nota só pela referência anterior.
        s.Sap.FailCreateWith = null;
        s.Sap.PurchaseInvoiceReferenceMatches = r => r == previous;
        s.Sap.PurchaseInvoiceByReference = new SapDocumentResult(DocEntry, DocNum, 1500m, 992115, Series, []);
        s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
        s.AddLine(DocEntry, 0, "TRIGO", 1500m);
        await s.SapDb.SaveChangesAsync();
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal(1, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    // ---------- Item 2: nota cancelada nunca é a nota do documento ----------

    [Fact]
    public async Task Cancelled_previous_note_is_never_adopted_and_after_the_settle_time_a_new_one_is_posted()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        // A nota da tentativa anterior foi cancelada no SAP: a tentativa está morta.
        (await s.SapDb.SapPurchaseInvoices.SingleAsync(n => n.DocEntry == DocEntry)).Canceled = "Y";
        await s.SapDb.SaveChangesAsync();
        ProgramSecondPosting(s);

        // Efetivação incerta recente: espera o tempo mínimo antes de lançar outra.
        NewRequest(s);
        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        Assert.Equal(1, s.Sap.CreateAttempts);

        s.Clock.Advance(Settled);
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, SecondDocEntry, SecondDraftEntry);
        Assert.Equal(2, s.Sap.CreateAttempts);
        // Duas efetivações, uma nota cancelada: nunca duas notas VIVAS.
        Assert.Equal(1, await LiveNotesInSapAsync(s));
    }

    // ---------- Item 4: documento editado enquanto Pendente ----------

    [Fact]
    public async Task Leftover_draft_of_an_edited_document_is_deleted_and_recreated()
    {
        var s = await ScenarioAsync();
        s.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        s.Sap.FailConvertWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        var previous = await FirstReferenceAsync(s);

        await EditNumberAsync(s, "992116");
        ProgramSecondPosting(s, number: 992116);
        s.Clock.Advance(Settled);
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal(2, s.Sap.CreateAttempts);
        Assert.Equal([SecondDraftEntry], s.Sap.ConvertedDrafts);
        Assert.Equal(992116, s.Sap.CreatedPurchaseInvoiceDrafts.Last().SequenceSerial);
        var delete = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal((SapRequestStatus.Succeeded, previous, (int?)DraftEntry), (delete.Status, delete.Reference, delete.SapDraftEntry));
    }

    [Fact]
    public async Task Leftover_draft_that_became_a_note_during_the_delete_is_treated_as_the_live_note()
    {
        var s = await ScenarioAsync();
        s.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        s.Sap.FailConvertWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);
        await EditNumberAsync(s, "992116");
        // O SAP apaga até esboço já efetivado: a nota (do número antigo) só aparece depois do DELETE.
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };
        s.Clock.Advance(Settled);
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        Assert.Equal(1, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
        // O ciclo segue aberto (DELETE Unknown): a próxima tentativa continua achando a nota.
        var delete = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Unknown, delete.Status);
    }

    [Fact]
    public async Task Live_note_with_another_number_is_refused_with_NoteMismatchMessage()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));

        await EditNumberAsync(s, "992116");
        NewRequest(s);
        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        Assert.Equal(0, s.Counting.Begins);
    }

    // ---------- trava, falha da sonda, ciclo encerrado ----------

    [Fact]
    public async Task Second_request_while_the_first_holds_the_lock_is_refused()
    {
        var s = await ScenarioAsync();
        Exception? second = null;
        (int Creates, int Lookups, int States) seenBySecond = default;
        var first = new BeforePostErp(s.Service(), async () =>
        {
            // A primeira requisição está dentro do lançamento, com a trava: a segunda chega.
            s.Lock.EmissionBusy = true;
            var calls = (s.Sap.CreateAttempts, s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups);
            second = await Record.ExceptionAsync(() => s.ConfirmAsync());
            seenBySecond = (s.Sap.CreateAttempts - calls.CreateAttempts, s.Sap.PurchaseInvoiceLookups - calls.PurchaseInvoiceLookups,
                s.Sap.DraftStateLookups - calls.DraftStateLookups);
            s.Lock.EmissionBusy = false;
        });

        await s.ConfirmAsync(first);

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, Assert.IsType<DefaultException>(second).Message);
        Assert.Equal((0, 0, 0), seenBySecond);
        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal(1, s.Sap.ConvertedDrafts.Count);
    }

    [Fact]
    public async Task Probe_failure_refuses_without_writing()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        s.Sap.FailCreateWith = null;
        s.Sap.FailFindPurchaseInvoiceWith = new SapResultUnknownException("SAP fora do ar");
        s.Clock.Advance(Settled);
        var before = await s.RequestsAsync();
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        var after = await s.RequestsAsync();
        Assert.Equal(before.Select(r => (r.Key, r.Status)), after.Select(r => (r.Key, r.Status)));
        Assert.Equal(1, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Confirm_after_reverse_starts_a_new_cycle()
    {
        var s = await ScenarioAsync();
        // Ciclo anterior encerrado pelo estorno (nota cancelada no SAP com sucesso), preparado à mão no registro. A nota dele
        // aparece viva aqui de propósito: se fosse sondada, seria adotada (ou recusada por não bater), nunca ignorada.
        const string reversed = "ABCDEF012345";
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, reversed, "tester", SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: 120000);
        var cancel = await s.Log.OpenAsync(s.Key, SapRequestOperation.CancelInvoice, reversed, "tester", SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(cancel, SapRequestStatus.Succeeded, docEntry: 130000);
        s.AddNote(130000, 4000, draftKey: 120000, number: 111);
        await s.SapDb.SaveChangesAsync();

        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        Assert.DoesNotContain(reversed, s.Sap.PurchaseInvoiceReferencesLookedUp);
        // O ciclo aberto agora é o novo (referência nova), nunca o estornado.
        var open = await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice);
        Assert.NotNull(open);
        Assert.NotEqual(reversed, open.Reference);
        Assert.Equal((int?)DraftEntry, open.SapDraftEntry);
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task Last_open_create_skips_failed_creates_and_cycles_closed_by_delete_or_cancel()
    {
        var s = await ScenarioAsync();
        async Task<Guid> RequestAsync(SapRequestOperation operation, string reference, SapRequestStatus status)
        {
            var key = await s.Log.OpenAsync(s.Key, operation, reference, "tester", SapRequestDocumentType.PurchaseInvoice);
            await s.Log.CloseAsync(key, status);
            return key;
        }

        var open = await RequestAsync(SapRequestOperation.CreateDraft, "000000000001", SapRequestStatus.Unknown);
        await RequestAsync(SapRequestOperation.CreateDraft, "000000000002", SapRequestStatus.Succeeded);
        await RequestAsync(SapRequestOperation.DeleteDraft, "000000000002", SapRequestStatus.Succeeded);
        await RequestAsync(SapRequestOperation.CreateDraft, "000000000003", SapRequestStatus.Failed);
        await RequestAsync(SapRequestOperation.CreateDraft, "000000000004", SapRequestStatus.Succeeded);
        await RequestAsync(SapRequestOperation.CancelInvoice, "000000000004", SapRequestStatus.Succeeded);
        // DELETE que não deu certo não encerra o ciclo.
        var openToo = await RequestAsync(SapRequestOperation.CreateDraft, "000000000005", SapRequestStatus.Succeeded);
        await RequestAsync(SapRequestOperation.DeleteDraft, "000000000005", SapRequestStatus.Unknown);

        Assert.Equal(openToo, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
        // Da venda: nunca misturado.
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.SalesInvoice));
        Assert.NotEqual(open, openToo);
    }

    // ---------- da revisão da Task 6 ----------

    [Fact]
    public async Task Repeated_line_number_in_the_tax_rows_confirms_with_the_tax_warning_and_keeps_the_trace()
    {
        var s = await ScenarioAsync();

        await s.ConfirmAsync(s.Service(new RepeatedLineTaxesReader(s.SapDb)));

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task Rollback_failure_does_not_hide_the_save_failure_after_the_note()
    {
        var s = await ScenarioAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s, failRollback: true));

        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage, e.Message);
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task Failure_before_any_note_keeps_the_original_error_even_with_a_failing_rollback()
    {
        var s = await ScenarioAsync();
        s.Sap.FailCreateWith = new DefaultException("Recusa do SAP na criação.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s, failRollback: true));

        Assert.Equal("Recusa do SAP na criação.", e.Message);
        await AssertNeverTwoAsync(s);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Partner_read_timeout_is_the_sap_read_refusal()
    {
        var s = await ScenarioAsync();
        var partners = PurchaseNfeTestSeed.Partners();
        partners.FailGetByIdWith = new TimeoutException("SapDB sem resposta");
        var document = await s.LoadAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service(partners: partners).EnsureCanPostAsync(document, document.Items.ToList()));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        await AssertNeverTwoAsync(s);
    }

    // ---------- rodada de correção 1 da Task 7 ----------

    [Fact]
    public async Task F1_leftover_draft_matching_number_series_and_total_is_never_converted_after_an_edit()
    {
        var s = await ScenarioAsync();
        s.Sap.FailConvertWith = Timeout();
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        s.Sap.FailConvertWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = OpenDraft(DraftEntry);

        // Mesmo número, série e total (750 x 2,00 = 1.500), outra quantidade: o esboço velho não é mais o documento.
        NewRequest(s);
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            line.Quantity = 750m;
            line.UnitPrice = 2m;
        });
        ProgramSecondPosting(s);
        s.Clock.Advance(Settled);
        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, SecondDocEntry, SecondDraftEntry);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal([SecondDraftEntry], s.Sap.ConvertedDrafts);
        Assert.Equal(750m, s.Sap.CreatedPurchaseInvoiceDrafts.Last().DocumentLines.Single().Quantity);
        await AssertNeverTwoAsync(s);
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("item")]
    public async Task F2_adopted_note_is_compared_line_by_line_with_the_current_document(string edit)
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));

        NewRequest(s);
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            switch (edit)
            {
                case "quantity":
                    (line.Quantity, line.UnitPrice) = (750m, 2m); // mesmo total
                    break;
                case "item":
                    line.ItemCode = "MILHO";
                    break;
            }
        });
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task F2_free_of_charge_note_with_zero_total_is_still_compared_line_by_line()
    {
        var s = await ScenarioAsync();
        // Remessa (utilização sem cobrança): a nota nasce com DocTotal 0 e LineTotal cheio.
        await s.UpdateAsync(d => d.Items.Single().UsageCode = FreeOfChargeUsage);
        s.ProgramPosting(docTotal: 0m);
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        (await s.SapDb.SapPurchaseInvoices.SingleAsync(n => n.DocEntry == DocEntry)).DocTotal = 0m;
        await s.SapDb.SaveChangesAsync();

        // Mesma soma (750 x 2,00), outra quantidade: o total 0 não acusa nada; a linha acusa.
        NewRequest(s);
        await s.UpdateAsync(d => (d.Items.Single().Quantity, d.Items.Single().UnitPrice) = (750m, 2m));
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 0m), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task F3_adoption_is_not_blocked_by_a_unit_changed_in_sap_after_the_posting()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        // Depois do lançamento, a unidade de estoque do item mudou no SAP: só barra a CRIAÇÃO de uma nota nova.
        (await s.SapDb.Items.SingleAsync(i => i.ItemCode == "TRIGO")).InventoryUom = "SC";
        await s.SapDb.SaveChangesAsync();

        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
        await AssertNeverTwoAsync(s);
    }

    [Fact]
    public async Task F3_note_already_linked_to_another_document_is_never_adopted()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        var other = await s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Key);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000999";
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.SapDocEntry = DocEntry;
        other.SapDraftEntry = null;
        other.SapDocNum = DocNum;
        s.Db.Context.PurchaseInvoices.Add(other);
        await s.Db.SaveChangesAsync();
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteOfAnotherDocumentMessage, DocNum, "DE000999"), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>GAC-1226 fatia 5: a devolução guarda o DocEntry da ORPC (sequência própria); o mesmo número nela não bloqueia.</summary>
    [Fact]
    public async Task F3b_purchase_return_holding_the_same_number_does_not_block_the_adoption()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        var other = await s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Key);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000998";
        other.IssuerType = DocumentIssuerType.Own;
        other.InvoiceType = PurchaseInvoiceType.Return;
        other.IsNfeReturn = true;
        other.SapDocEntry = DocEntry;
        other.SapDraftEntry = null;
        s.Db.Context.PurchaseInvoices.Add(other);
        await s.Db.SaveChangesAsync();
        NewRequest(s);

        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    [Fact]
    public async Task F4_second_live_note_typed_by_hand_does_not_block_the_adoption_after_a_failed_save()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        // Alguém digitou a mesma nota à mão no SAP: duas vivas.
        s.AddNote(139500, 5100);
        await s.SapDb.SaveChangesAsync();

        NewRequest(s);
        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, Number, Series, DocNum, "5100"),
            (await s.LoadAsync()).SapPendingReason);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    [Fact]
    public async Task F5_read_failure_while_comparing_the_adopted_note_refuses_like_the_probe()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        var before = await s.RequestsAsync();
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(s.Service(new FailingLineAmountsReader(s.SapDb))));

        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        Assert.Equal(before.Select(r => (r.Key, r.Status)), (await s.RequestsAsync()).Select(r => (r.Key, r.Status)));
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        await AssertNeverTwoAsync(s);
    }

    // ---------- rodada de correção 1 da Task 8 (re-revisão da Task 7) ----------

    /// <summary>H1: o SAP arredonda a quantidade nas casas da empresa (2 aqui): 1000,004 no Siagro, 1000,00 no SAP.</summary>
    [Fact]
    public async Task H1_quantity_rounded_by_sap_within_the_tolerance_is_adopted()
    {
        var s = await ScenarioAsync();
        await s.UpdateAsync(d => d.Items.Single().Quantity = 1000.004m);
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);

        await s.ConfirmAsync();

        await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>H1: uma edição de 0,01 na quantidade (mesmo total) continua recusada.</summary>
    [Fact]
    public async Task H1_quantity_edit_of_one_hundredth_is_still_refused()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        await s.UpdateAsync(d => (d.Items.Single().Quantity, d.Items.Single().UnitPrice) = (1000.01m, 1.49999m));
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    /// <summary>Duas linhas do mesmo item: o SAP as tem na ordem inversa da do documento.</summary>
    private static async Task<PurchaseInvoiceSapScenario> TwoWheatLinesPostedInReverseOrderAsync()
    {
        var s = await ScenarioAsync();
        await s.UpdateAsync(d => d.Items.Single().Quantity = 600m);
        s.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = s.Key, ItemCode = "TRIGO", ItemName = "TRIGO EM GRAOS",
            UnitOfMeasureCode = "KG", Quantity = 400m, UnitPrice = 1.5m, UsageCode = s.PurchaseUsage,
        });
        await s.Db.SaveChangesAsync();
        NewRequest(s);
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered((await s.LoadAsync()).Items);
        NewRequest(s);
        s.Sap.NextDraft = new SapDocumentResult(DraftEntry, null, 1500m, null, null,
            ordered.Select(l => new SapDocumentLineResult("1102-F01", "1102", l.Total)).ToList());
        s.Sap.BeforeConvert = draft =>
        {
            s.AddNote(DocEntry, DocNum, draftKey: draft);
            for (var line = 0; line < ordered.Count; line++)
            {
                var source = ordered[ordered.Count - 1 - line];
                s.AddLine(DocEntry, line, "TRIGO", source.Total, source.Quantity);
            }
            s.SapDb.SaveChanges();
        };
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        return s;
    }

    [Fact]
    public async Task H1_identical_item_lines_in_another_order_are_adopted()
    {
        var s = await TwoWheatLinesPostedInReverseOrderAsync();

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    [Fact]
    public async Task H1_identical_item_lines_with_other_quantities_are_refused()
    {
        var s = await TwoWheatLinesPostedInReverseOrderAsync();
        await s.UpdateAsync(d =>
        {
            foreach (var line in d.Items)
                line.Quantity = 500m;
        });
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    // ---------- rodada de acabamento (P3): DocTotal nulo ----------

    /// <summary>Depois da gravação que falhou: a nota do SAP fica com DocTotal nulo e cada LineTotal + <paramref name="perLine"/>.</summary>
    private static async Task<PurchaseInvoiceSapScenario> NullDocTotalNoteAsync(decimal perLine)
    {
        var s = await TwoWheatLinesPostedInReverseOrderAsync();
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry).DocTotal = null;
        foreach (var line in s.SapDb.SapPurchaseInvoiceLines.Where(l => l.DocEntry == DocEntry).ToList())
            line.LineTotal += perLine;
        await s.SapDb.SaveChangesAsync();
        return s;
    }

    /// <summary>
    /// P3: com <c>OPCH.DocTotal</c> nulo, R$ 0,01 a mais em cada uma das duas linhas (cada uma na tolerância) soma R$ 0,02:
    /// a soma das linhas do SAP × a soma das linhas do documento recusa.
    /// </summary>
    [Fact]
    public async Task P3_null_doc_total_still_compares_the_line_sums()
    {
        var s = await NullDocTotalNoteAsync(0.01m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 0m), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>P3: DocTotal nulo e as somas batendo → adota, como antes.</summary>
    [Fact]
    public async Task P3_null_doc_total_with_matching_line_sums_is_adopted()
    {
        var s = await NullDocTotalNoteAsync(0m);

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>H2: depois da gravação que falhou, o fornecedor do documento Pendente mudou (número, série e linhas iguais).</summary>
    [Fact]
    public async Task H2_note_of_another_supplier_is_never_adopted()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        await s.UpdateAsync(d => (d.CardCode, d.CardName) = ("F-OUTRO", "OUTRO PRODUTOR"));
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal((1, 1), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>H2: a nota do SAP tem a chave de acesso: outra chave recusa, a mesma (com espaços) adota.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task H2_access_key_of_the_note_must_be_the_document_key(bool sameKey)
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        var documentKey = (await s.LoadAsync()).ChaveNFe!;
        var note = await s.SapDb.SapPurchaseInvoices.SingleAsync(n => n.DocEntry == DocEntry);
        note.AccessKey = sameKey ? " " + documentKey + " " : SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, "992116");
        await s.SapDb.SaveChangesAsync();
        NewRequest(s);

        if (sameKey)
        {
            await s.ConfirmAsync();
            await AssertConfirmedWithAsync(s, DocEntry, DraftEntry);
            return;
        }

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    /// <summary>H3: o SAP RECUSA apagar o esboço que sobrou: a mensagem traz o motivo e diz o que fazer.</summary>
    [Fact]
    public async Task H3_sap_refusing_to_delete_the_leftover_draft_says_why_and_what_to_do()
    {
        var s = await ScenarioAsync();
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "A1B2C3D4E5F6", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
        s.Sap.FailDeleteWith = new DefaultException("Esboço em uso por outro usuário");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.DraftDeleteRefusedMessage, DraftEntry,
            "Esboço em uso por outro usuário"), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((0, 0), (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count));
    }

    /// <summary>H3: o outro documento sem número interno nunca deixa a mensagem em branco (nem passa por "sem vínculo").</summary>
    [Fact]
    public async Task H3_note_linked_to_another_document_without_number_says_so()
    {
        var s = await ScenarioAsync();
        await Assert.ThrowsAsync<DefaultException>(() => ConfirmWithFailingSaveAsync(s));
        NewRequest(s);
        var other = await s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Key);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = null;
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.SapDocEntry = DocEntry;
        other.SapDraftEntry = null;
        s.Db.Context.PurchaseInvoices.Add(other);
        await s.Db.SaveChangesAsync();
        NewRequest(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteOfAnotherDocumentMessage, DocNum, "sem número"), e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    // ---------- apoio ----------

    /// <summary>Unidade de trabalho do Confirmar cujo SaveChanges falha (e, opcionalmente, o rollback também).</summary>
    private sealed class FailingSaveUnitOfWork(UnitOfWork inner, bool failRollback) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();

        public Task RollbackAsync() =>
            failRollback ? throw new InvalidOperationException("rollback sem conexão") : inner.RollbackAsync();

        public Task SaveChangesAsync() => throw new InvalidOperationException("queda no SaveChanges");
    }

    /// <summary>Roda <paramref name="before"/> dentro do lançamento (com a trava tomada), antes do PostAsync real.</summary>
    private sealed class BeforePostErp(IPurchaseInvoiceErpDocument inner, Func<Task> before) : IPurchaseInvoiceErpDocument
    {
        public Task<IAsyncDisposable?> LockAsync(Guid key) => inner.LockAsync(key);
        public Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) => inner.PostsOnConfirmAsync(invoice);

        public Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines,
            bool adoptOnly = false) => inner.EnsureCanPostAsync(invoice, lines, adoptOnly);

        public async Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName,
            bool adoptOnly = false)
        {
            await before();
            await inner.PostAsync(invoice, lines, userName, adoptOnly);
        }

        public Task PostSavedAsync(PurchaseInvoice invoice) => inner.PostSavedAsync(invoice);
        public Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure) => inner.PostNotSavedAsync(invoice, failure);
        public Task CancelAsync(PurchaseInvoice invoice, string userName) => inner.CancelAsync(invoice, userName);
        public Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure) => inner.CancelNotSavedAsync(invoice, failure);
        public Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName) => inner.DeleteLeftoverDraftAsync(invoice, userName);
        public Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName) => inner.CancelLeftoverAsync(invoice, userName);
    }

    /// <summary>Leitor cujas linhas da nota (item, quantidade, total) não podem ser lidas.</summary>
    private sealed class FailingLineAmountsReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlyList<SapPurchaseLineAmount>> ReadLineAmountsAsync(int docEntry,
            CancellationToken ct = default) => throw new TimeoutException("SapDB sem resposta");
    }

    /// <summary>Leitor cujas linhas de imposto vêm com LineNum repetido.</summary>
    private sealed class RepeatedLineTaxesReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override async Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(int docEntry,
            CancellationToken ct = default)
        {
            var rows = await base.ReadLineTaxesAsync(docEntry, ct);
            return rows.Concat(rows).ToList();
        }
    }
}
