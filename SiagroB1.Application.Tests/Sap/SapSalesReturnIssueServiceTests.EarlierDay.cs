using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Irmãos "confirmada em dia anterior" dos testes do "Transmitir NF-e" da devolução (revisão final B-C1, decisão D1): a
/// devolução foi confirmada ontem, com o esboço baseado datado de ontem; hoje o "Transmitir" garante um esboço baseado de
/// hoje antes de efetivar. Mesmas proteções dos testes de hoje, e em todos: nunca dois esboços vivos, no máximo uma
/// efetivação, esboço que virou nota de crédito adotado (nunca apagado e recriado).
/// </summary>
public partial class SapSalesReturnIssueServiceTests
{
    private const int OriginDocEntry = 310026;
    private const int RebasedDraftEntry = ReturnDraftEntry + 1;

    /// <summary>Ontem em relação ao <see cref="BrasiliaClock"/> (27/11/2026).</summary>
    private static readonly DateTime Yesterday = new(2026, 11, 26, 16, 0, 0);

    private SapErpDbContext? _earlierSapDb;
    private readonly List<int> _earlierCreated = [];
    private readonly List<string> _earlierTwoLive = [];
    private int _earlierNextEntry = RebasedDraftEntry;

    /// <summary>Esboços vivos no SAP de mentira: criados (ou semeados) − apagados − efetivados − programados inexistentes.</summary>
    private IEnumerable<int> EarlierLiveDrafts() =>
        _earlierCreated.Except(_s.Sap.DeletedDrafts).Except(_s.Sap.ConvertedDrafts)
            .Where(d => !_s.Sap.DraftStates.TryGetValue(d, out var state) || state == SapDraftState.Open);

    private void AssertEarlierInvariants()
    {
        Assert.Empty(_earlierTwoLive);
        Assert.True(EarlierLiveDrafts().Count() <= 1, $"Esboços vivos: {string.Join(",", EarlierLiveDrafts())}");
        Assert.True(_s.Sap.ConvertedDrafts.Count <= 1, "Mais de uma efetivação.");
    }

    /// <summary>
    /// Devolução confirmada ONTEM, cuja venda de origem foi emitida pelo Siagro no SAP (nota 310026, linha 0 de SOJA no
    /// INV1 de mentira): a base para o esboço baseado recriado. O resto como <see cref="ConfirmedReturnAsync"/>.
    /// </summary>
    private async Task<SalesInvoice> ConfirmedYesterdayAsync(Action<SalesInvoice>? adjust = null, bool withDraftRequest = true)
    {
        await _s.SeedAsync();
        var origin = _s.Invoice();
        origin.InvoiceStatus = InvoiceStatus.Confirmed;
        origin.SapDraftEntry = 131000;
        origin.SapDocEntry = OriginDocEntry;
        origin.TaxDocumentNumber = "000198051";
        origin.TaxDocumentSeries = "1";
        _s.Db.Context.SalesInvoices.Add(origin);
        await _s.Db.SaveChangesAsync();

        var invoice = await ConfirmedReturnAsync(i =>
        {
            i.InvoiceDate = Yesterday;
            i.SalesInvoiceOriginKey = origin.Key;
            foreach (var item in i.Items) item.UsageCode = 1;
            adjust?.Invoke(i);
        }, withDraftRequest, seed: false);
        if (invoice.SapDraftEntry is { } seeded)
            _earlierCreated.Add(seeded);

        _earlierSapDb = SapDraftKeyTestSupport.CreateSapDb();
        _earlierSapDb.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = OriginDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = SapDraftBillingScenario.Quantity,
            Price = SapDraftBillingScenario.Price,
        });
        await _earlierSapDb.SaveChangesAsync();

        _s.Sap.DraftFactory = d =>
        {
            if (EarlierLiveDrafts().Any())
                _earlierTwoLive.Add($"esboço criado com {string.Join(",", EarlierLiveDrafts())} ainda vivo(s)");
            var entry = _earlierNextEntry++;
            _earlierCreated.Add(entry);
            return new SapDocumentResult(entry, null, SapDraftBillingScenario.Total, null, null,
                [new SapDocumentLineResult("RTS-0001", "1202")]);
        };
        return invoice;
    }

    private SapSalesInvoiceDraftService EarlierDraftService() =>
        new(_s.Db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _s.Sap, _s.Log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, draftKeyLookup: _s.DraftKeyLookup, sapErp: _earlierSapDb);

    private SapSalesInvoiceIssueService EarlierService() =>
        new(_s.Db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _s.Sap, _s.Log, new BrasiliaClock(),
            NullLogger<SapSalesInvoiceIssueService>.Instance, _lock, _s.DraftKeyLookup, EarlierDraftService());

    private Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> TransmitEarlierAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return EarlierService().IssueAsync(key, "tester", null);
    }

    private Task<DefaultException> TransmitEarlierRefusedAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return Assert.ThrowsAsync<DefaultException>(() => EarlierService().IssueAsync(key, "tester", null));
    }

    /// <summary>O esboço recriado: baseado na nota 310026 e com as três datas de hoje.</summary>
    private void AssertRebasedOnToday()
    {
        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal("oCreditNotes", draft.DocObjectCode);
        Assert.Equal("2026-11-27", draft.DocDate);
        Assert.Equal("2026-11-27", draft.TaxDate);
        Assert.Equal("2026-11-27", draft.DocDueDate);
        Assert.Equal(SapDraftLine.Based(13, OriginDocEntry, 0, SapDraftBillingScenario.Quantity, "02", 1),
            Assert.Single(draft.DocumentLines));
    }

    [Fact]
    public async Task Earlier_day_return_is_rebased_on_today_and_converted_once()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        var outcome = await TransmitEarlierAsync(invoice.Key);

        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        AssertRebasedOnToday();
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(RebasedDraftEntry, saved.SapDraftEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(Yesterday, saved.InvoiceDate); // a data da devolução no Siagro não muda
        Assert.Equal("Nota enviada ao SAP. Aguardando autorização.", outcome.Reason);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(new DateOnly(2026, 11, 27), SapDocumentRequestLog.DateOfReference(request.Reference));
        Assert.Equal(0, _lock.LocksHeld);
        Assert.Equal(1, _lock.LockAttempts);
    }

    [Fact]
    public async Task Earlier_day_pending_return_is_refused_before_any_sap_call()
    {
        var invoice = await ConfirmedYesterdayAsync(adjust: i => i.InvoiceStatus = InvoiceStatus.Pending);

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal("Confirme a devolução antes de transmitir.", e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
    }

    [Fact]
    public async Task Earlier_day_second_transmit_after_success_is_refused_without_calling_sap()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();
        await TransmitEarlierAsync(invoice.Key);

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal(AlreadyIssued, e.Message);
        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Single(_s.Sap.CreatedDrafts);
        AssertEarlierInvariants();
    }

    [Fact]
    public async Task Earlier_day_unknown_result_then_credit_memo_found_is_adopted_without_converting_again()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();
        _s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");

        var e = await TransmitEarlierRefusedAsync(invoice.Key);
        Assert.Equal(Unconfirmed, e.Message);

        _s.Sap.ConvertThenFailWith = null;
        var outcome = await TransmitEarlierAsync(invoice.Key);

        // O esboço recriado (de hoje) é o que virou a nota: adotado, sem nova troca nem efetivação.
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        Assert.Single(_s.Sap.CreatedDrafts);
        AssertEarlierInvariants();
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await ConversionsAsync()).Status);
    }

    [Fact]
    public async Task Earlier_day_recent_unknown_result_without_credit_memo_does_not_convert_again()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");
        await TransmitEarlierRefusedAsync(invoice.Key);
        _s.Sap.ConvertThenFailWith = null;

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        AssertEarlierInvariants();
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Earlier_day_credit_memo_found_by_draft_key_is_adopted_without_deleting_or_recreating()
    {
        var invoice = await ConfirmedYesterdayAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, CreditMemoEntry, ReturnDraftEntry, 1, SapDraftBillingScenario.Total);

        var outcome = await TransmitEarlierAsync(invoice.Key);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(ReturnDraftEntry, saved.SapDraftEntry);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await ConversionsAsync()).Status);
    }

    [Fact]
    public async Task Earlier_day_reversal_row_in_orin_is_ignored_and_the_rebased_draft_is_converted()
    {
        var invoice = await ConfirmedYesterdayAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sap, 9005, ReturnDraftEntry, 1, SapDraftBillingScenario.Total,
            canceled: "C");
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Earlier_day_invoice_in_oinv_with_the_same_draft_key_is_never_adopted_for_a_return()
    {
        var invoice = await ConfirmedYesterdayAsync();
        using var sap = SapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310099, ReturnDraftEntry, 1, SapDraftBillingScenario.Total);
        _s.Sap.InvoiceByReference = new SapDocumentResult(310099, 310099, SapDraftBillingScenario.Total, 198233, "1", []);
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        AssertEarlierInvariants();
    }

    [Fact]
    public async Task Earlier_day_closed_draft_without_credit_memo_is_refused_without_deleting_or_converting()
    {
        var invoice = await ConfirmedYesterdayAsync();
        using var sap = SapDb();
        _s.Sap.DraftStates[ReturnDraftEntry] = SapDraftState.Closed;

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal(SapInvoiceSyncService.DraftClosedOutsideMessage, e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(ReturnDraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
    }

    [Fact]
    public async Task Earlier_day_draft_that_no_longer_exists_is_recreated_on_today_and_converted()
    {
        var invoice = await ConfirmedYesterdayAsync();
        using var sap = SapDb();
        _s.Sap.DraftStates[ReturnDraftEntry] = SapDraftState.NotFound;
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Empty(_s.Sap.DeletedDrafts); // nada a apagar
        AssertRebasedOnToday();
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Same_day_draft_that_no_longer_exists_is_recreated_and_converted()
    {
        // D1 "sem esboço": vale também para o esboço de hoje que sumiu do SAP.
        var invoice = await ConfirmedYesterdayAsync(adjust: i => i.InvoiceDate = Today);
        using var sap = SapDb();
        _s.Sap.DraftStates[ReturnDraftEntry] = SapDraftState.NotFound;
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Empty(_s.Sap.DeletedDrafts);
        AssertRebasedOnToday();
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
    }

    [Fact]
    public async Task Earlier_day_return_with_the_customer_note_informed_is_refused_before_any_sap_call()
    {
        var invoice = await ConfirmedYesterdayAsync(adjust: i => i.TaxDocumentIssuedByThirdParty = true);

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal("Esta devolução já tem a nota do cliente informada.", e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
    }

    [Fact]
    public async Task Earlier_day_concurrent_transmit_is_refused_by_the_emission_lock()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _lock.EmissionBusy = true;

        var e = await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal("A emissão deste documento já está em andamento. Aguarde e consulte a situação.", e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(0, _s.Sap.CreditMemoLookups);
    }

    [Fact]
    public async Task Earlier_day_draft_without_its_creation_request_is_swapped_after_the_state_check()
    {
        // Sem o pedido do tipo devolução não há referência: a situação pelo DocEntry decide (aberto → troca).
        var invoice = await ConfirmedYesterdayAsync(withDraftRequest: false);
        var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, Reference, "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Succeeded, draftEntry: ReturnDraftEntry);
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        AssertRebasedOnToday();
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
    }

    [Fact]
    public async Task Earlier_day_confirmed_return_without_any_draft_gets_today_based_draft_and_converts()
    {
        var invoice = await ConfirmedYesterdayAsync(adjust: i => i.SapDraftEntry = null);
        _s.Sap.CreditMemoAfterConvert = SapCreditMemo();

        await TransmitEarlierAsync(invoice.Key);

        Assert.Empty(_s.Sap.DeletedDrafts);
        AssertRebasedOnToday();
        Assert.Equal([RebasedDraftEntry], _s.Sap.ConvertedDrafts);
        AssertEarlierInvariants();
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Earlier_day_refused_conversion_keeps_the_rebased_draft_and_shows_the_error()
    {
        var invoice = await ConfirmedYesterdayAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);

        await TransmitEarlierRefusedAsync(invoice.Key);

        Assert.Equal(Refusal, await _s.Log.LastErrorOfDocumentAsync(invoice.Key));
        Assert.Equal(RebasedDraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        Assert.Equal([ReturnDraftEntry], _s.Sap.DeletedDrafts);
        AssertEarlierInvariants();
    }

    /// <summary>
    /// Rodada residual R4: depois do D1 o "Transmitir" recria o esboço — os textos não mandam mais cancelar a devolução e
    /// registrar a recusa de novo. A pendência gravada com o texto antigo continua reconhecida como pendência do esboço.
    /// </summary>
    [Fact]
    public void Draft_texts_point_to_transmit_and_the_old_pendency_text_is_still_recognized()
    {
        foreach (var text in new[] { SapSalesInvoiceIssueService.ReturnNoDraftMessage, SapInvoiceSyncService.ReturnVanishedDraftMessage })
        {
            Assert.Contains("use Transmitir NF-e (o Siagro recria o esboço) ou informe a nota do cliente", text);
            Assert.DoesNotContain("registre a recusa", text);
        }

        Assert.Contains("Aguarde alguns minutos", SapSalesInvoiceDraftService.ReturnTimeoutMessage);
        Assert.True(SapInvoiceSyncService.IsDraftPendency(SapInvoiceSyncService.ReturnVanishedDraftMessage));
        Assert.True(SapInvoiceSyncService.IsDraftPendency(
            "O esboço da nota de crédito desta devolução não existe mais no SAP: cancele a devolução e registre a recusa de " +
            "novo, ou informe a nota do cliente."));
    }
}
