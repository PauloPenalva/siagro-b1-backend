using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Nfe;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Transmitir NF-e" da devolução de venda em SAPB1 (GAC-1226 fatia 2, Task 11): a devolução confirmada tem um esboço
/// de NOTA DE CRÉDITO no SAP; transmitir o efetiva com as mesmas proteções da venda, procurando a nota em
/// <c>CreditNotes</c>/<c>ORIN</c> — nunca em <c>Invoices</c>/<c>OINV</c>. O SAP NÃO recusa efetivar esboço já efetivado:
/// uma efetivação a mais é uma segunda nota fiscal real.
/// </summary>
public partial class SapSalesReturnIssueServiceTests : IDisposable
{
    private const int ReturnDraftEntry = 131500;
    private const int CreditMemoEntry = 9001;
    private const string Reference = "B1C2D3E4F5A6";
    private const string Unconfirmed = "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de transmitir de novo.";
    // A devolução de recusa não estorna (SalesInvoicesReverseConfirmService): a saída é Cancelar (spec §6.5) ou informar.
    private const string NoDraft =
        "Esta devolução não tem esboço da nota de crédito no SAP: cancele a devolução e registre a recusa de novo, ou informe a nota do cliente.";
    private const string AlreadyIssued = "A nota fiscal deste documento já existe no SAP.";

    /// <summary>
    /// Revisão final D1: o "Transmitir" da devolução troca/recria o esboço baseado em vez de mandar cancelar — sem a venda
    /// de origem emitida pelo Siagro no SAP (este cenário) não há base para o esboço, e nada é apagado.
    /// </summary>
    private const string OriginNotIssued =
        "A venda de origem desta devolução não foi emitida pelo Siagro no SAP: lance a nota de crédito direto no SAP.";

    /// <summary>Agora: 27/11/2026 10h em Brasília. O documento é gravado no mesmo fuso (o do relógio).</summary>
    private static readonly DateTime Today = new(2026, 11, 27, 9, 30, 0);

    private readonly SapDraftBillingScenario _s = new();
    private readonly FakeNfeNumberReservationService _lock = new();

    public void Dispose() => _s.Dispose();

    private sealed class BrasiliaClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 27, 13, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => NfeIssueInputAssembler.BrasiliaZone;
    }

    private static SapDocumentResult SapCreditMemo() =>
        new(CreditMemoEntry, CreditMemoEntry, SapDraftBillingScenario.Total, 198300, "1", []);

    private SapSalesInvoiceIssueService Service() =>
        new(_s.Db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _s.Sap, _s.Log, new BrasiliaClock(),
            NullLogger<SapSalesInvoiceIssueService>.Instance, _lock, _s.DraftKeyLookup);

    /// <summary>
    /// Devolução marcada para nota, Confirmada hoje, com o esboço de nota de crédito 131500 aberto no SAP e o pedido
    /// <c>CreateDraft</c> do tipo <see cref="SapRequestDocumentType.SalesReturn"/> que o criou (Task 10).
    /// </summary>
    private async Task<SalesInvoice> ConfirmedReturnAsync(Action<SalesInvoice>? adjust = null, bool withDraftRequest = true,
        bool seed = true)
    {
        if (seed)
            await _s.SeedAsync();
        var invoice = _s.Invoice();
        invoice.InvoiceType = SalesInvoiceType.Return;
        invoice.IsNfeReturn = true;
        invoice.InvoiceStatus = InvoiceStatus.Confirmed;
        invoice.InvoiceDate = Today;
        invoice.SapDraftEntry = ReturnDraftEntry;
        adjust?.Invoke(invoice);
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();

        if (invoice.SapDraftEntry is { } open)
            _s.Sap.SeedOpenCreditMemoDraft(open);

        if (withDraftRequest && invoice.SapDraftEntry is { } draft)
        {
            var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, Reference, "tester",
                SapRequestDocumentType.SalesReturn);
            await _s.Log.CloseAsync(request, SapRequestStatus.Succeeded, draftEntry: draft);
        }

        return invoice;
    }

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    private async Task<List<SapDocumentRequest>> ConversionsAsync() =>
        (await _s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.ConvertDraft).ToList();

    [Fact]
    public async Task Transmitting_a_return_converts_its_credit_memo_draft_once()
    {
        var invoice = await ConfirmedReturnAsync();
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([ReturnDraftEntry], _s.Sap.ConvertedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(ReturnDraftEntry, saved.SapDraftEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal("Nota enviada ao SAP. Aguardando autorização.", outcome.Reason);
        // A nota é procurada em CreditNotes, nunca em Invoices.
        Assert.Equal(0, _s.Sap.InvoiceLookups);

        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestDocumentType.SalesReturn, request.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(Reference, request.Reference);
        Assert.Equal(CreditMemoEntry, request.SapDocEntry);
        Assert.Equal(0, _lock.LocksHeld);
        Assert.Equal(1, _lock.LockAttempts);
    }

    [Fact]
    public async Task Pending_return_is_refused_before_any_sap_call()
    {
        // Em SAPB1 o esboço da nota de crédito só existe depois da confirmação.
        var invoice = await ConfirmedReturnAsync(adjust: i => i.InvoiceStatus = InvoiceStatus.Pending);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Confirme a devolução antes de transmitir.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.CreditMemoLookups);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Second_transmit_after_success_is_refused_without_calling_sap()
    {
        var invoice = await ConfirmedReturnAsync();
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();
        await Service().IssueAsync(invoice.Key, "tester", null);
        _s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(AlreadyIssued, e.Message);
        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Equal(1, _s.Sap.CreditMemoLookups);
        Assert.Single(await ConversionsAsync());
    }

    [Fact]
    public async Task Unknown_result_then_credit_memo_found_by_reference_is_adopted_without_converting_again()
    {
        var invoice = await ConfirmedReturnAsync();
        // O SAP efetivou, mas a resposta se perdeu.
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();
        _s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        var unknown = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Unknown, unknown.Status);
        Assert.Equal(SapRequestDocumentType.SalesReturn, unknown.DocumentType);

        _s.Sap.ConvertThenFailWith = null;
        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        // A adoção fecha o próprio pedido incerto.
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
    }

    [Fact]
    public async Task Recent_unknown_result_without_credit_memo_does_not_convert_again()
    {
        var invoice = await ConfirmedReturnAsync();
        _s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));
        _s.Sap.ConvertThenFailWith = null;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    /// <summary>Banco do SAP de mentira entregue ao serviço como a leitura pelo draftKey.</summary>
    private SiagroB1.Infra.Context.SapErpDbContext SapDb()
    {
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);
        return sap;
    }

    [Fact]
    public async Task Credit_memo_found_by_draft_key_in_orin_is_adopted_without_converting()
    {
        // Esboço efetivado no SAP fora do Siagro (ou referência editada no Comments): a ORIN.draftKey acha a nota.
        var invoice = await ConfirmedReturnAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, CreditMemoEntry, ReturnDraftEntry, 1, SapDraftBillingScenario.Total);

        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestDocumentType.SalesReturn, request.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(CreditMemoEntry, request.SapDocEntry);
    }

    [Fact]
    public async Task Reversal_row_in_orin_is_ignored_and_the_open_draft_is_converted()
    {
        var invoice = await ConfirmedReturnAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9005, ReturnDraftEntry, 1, SapDraftBillingScenario.Total,
            canceled: "C");
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([ReturnDraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Invoice_in_oinv_with_the_same_draft_key_is_never_adopted_for_a_return()
    {
        var invoice = await ConfirmedReturnAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, ReturnDraftEntry, 1, SapDraftBillingScenario.Total);
        _s.Sap.InvoiceByReference = new SapDocumentResult(310026, 310026, SapDraftBillingScenario.Total, 198233, "1", []);
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([ReturnDraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
    }

    [Fact]
    public async Task Closed_draft_without_credit_memo_is_refused_without_converting()
    {
        var invoice = await ConfirmedReturnAsync();
        using var sap = SapDb();
        _s.Sap.DraftStates[ReturnDraftEntry] = SapDraftState.Closed;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(SapInvoiceSyncService.DraftClosedOutsideMessage, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(1, _s.Sap.CreditMemoLookups);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
    }

    [Fact]
    public async Task Draft_that_no_longer_exists_in_sap_is_refused_without_converting()
    {
        // Esboço apagado à mão no SAP, ou o resíduo de uma confirmação cujo commit falhou: mesma resposta da venda.
        var invoice = await ConfirmedReturnAsync();
        using var sap = SapDb();
        _s.Sap.DraftStates[ReturnDraftEntry] = SapDraftState.NotFound;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(OriginNotIssued, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
        var saved = await ReloadAsync(invoice.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
    }

    [Fact]
    public async Task Return_with_the_customer_note_informed_is_refused_before_any_sap_call()
    {
        var invoice = await ConfirmedReturnAsync(adjust: i => i.TaxDocumentIssuedByThirdParty = true);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Esta devolução já tem a nota do cliente informada.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.CreditMemoLookups);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Concurrent_transmit_of_the_same_return_is_refused_by_the_emission_lock()
    {
        var invoice = await ConfirmedReturnAsync();
        _lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("A emissão deste documento já está em andamento. Aguarde e consulte a situação.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.CreditMemoLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Draft_request_of_the_sale_type_does_not_count_for_a_return()
    {
        // O pedido que criou o esboço é procurado pelo tipo da devolução: o registro da venda não serve.
        var invoice = await ConfirmedReturnAsync(withDraftRequest: false);
        var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, Reference, "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Succeeded, draftEntry: ReturnDraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(OriginNotIssued, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Confirmed_return_without_any_draft_is_refused_with_the_return_text()
    {
        var invoice = await ConfirmedReturnAsync(adjust: i => i.SapDraftEntry = null);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(OriginNotIssued, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
    }

    // ---------------------------------------------------------------- faixa de erro (Task 11, fix 2)

    private const string Refusal = "O SAP recusou: -10 - Quantidade insuficiente no depósito 02";

    [Fact]
    public async Task Last_error_of_the_document_shows_the_refused_conversion_of_a_return()
    {
        var invoice = await ConfirmedReturnAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Refusal, await _s.Log.LastErrorOfDocumentAsync(invoice.Key));
        // A faixa da tela (função OData) usa o tipo do documento.
        var result = await new SiagroB1.Web.Functions.SalesInvoices.SalesInvoicesSapLastErrorController(_s.Log)
            .GetAsync(invoice.Key);
        Assert.Equal(Refusal, Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result).Value);
    }

    [Fact]
    public async Task Last_error_of_the_document_of_a_sale_is_unchanged()
    {
        await _s.SeedAsync();
        var sale = _s.Invoice();
        sale.InvoiceStatus = InvoiceStatus.Confirmed;
        _s.Db.Context.SalesInvoices.Add(sale);
        await _s.Db.SaveChangesAsync();
        var request = await _s.Log.OpenAsync(sale.Key, SapRequestOperation.ConvertDraft, Reference, "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Failed, error: Refusal);
        // Pedido de devolução com a mesma chave (não acontece; prova que o tipo filtra) não aparece para a venda.
        var other = await _s.Log.OpenAsync(sale.Key, SapRequestOperation.ConvertDraft, Reference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _s.Log.CloseAsync(other, SapRequestStatus.Succeeded);

        Assert.Equal(Refusal, await _s.Log.LastErrorOfDocumentAsync(sale.Key));
        Assert.Equal(await _s.Log.LastErrorAsync(sale.Key), await _s.Log.LastErrorOfDocumentAsync(sale.Key));
    }

    [Fact]
    public async Task Last_error_of_an_unknown_document_reads_the_sale_requests()
    {
        await _s.SeedAsync();
        var key = Guid.NewGuid();
        var request = await _s.Log.OpenAsync(key, SapRequestOperation.ConvertDraft, Reference, "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Failed, error: Refusal);

        Assert.Equal(Refusal, await _s.Log.LastErrorOfDocumentAsync(key));
    }
}
