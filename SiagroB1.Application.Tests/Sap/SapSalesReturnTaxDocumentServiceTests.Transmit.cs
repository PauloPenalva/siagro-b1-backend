using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Transmitir NF-e" da devolução em SAPB1 depois do dia da confirmação, e depois de um "Informar" que falhou (revisão
/// final, B-C1 + B-I2, decisão D1): o esboço é garantido BASEADO e de HOJE antes de efetivar, pela mesma troca do
/// "Informar" (<see cref="SapSalesReturnDraftSwap"/>). Em todo teste: nunca dois esboços vivos, no máximo uma efetivação,
/// e esboço que virou nota de crédito nunca é apagado e recriado.
/// </summary>
public sealed partial class SapSalesReturnTaxDocumentServiceTests
{
    /// <summary>Hoje pelo <see cref="FixedClock"/> (15h UTC = 12h em Brasília).</summary>
    private const string TodayIso = "2026-10-05";

    /// <summary>Dia da confirmação da devolução, anterior ao de hoje.</summary>
    private static readonly DateTime EarlierDay = new(2026, 10, 1, 10, 0, 0);

    private static SapDocumentResult OwnCreditMemo() => new(CreditMemoEntry, 7002, Returned * Price, 198240, "1", []);

    private async Task SetInvoiceDateAsync(Guid key, DateTime date)
    {
        _s.Db.Context.ChangeTracker.Clear();
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        (await db.SalesInvoices.SingleAsync(i => i.Key == key)).InvoiceDate = date;
        await db.SaveChangesAsync();
    }

    private Task<NfeIssueOutcomeDto> TransmitAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear(); // cada clique é uma requisição nova
        return IssueService().IssueAsync(key, "tester", null);
    }

    private async Task<DefaultException> TransmitRefusedAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await Assert.ThrowsAsync<DefaultException>(() => IssueService().IssueAsync(key, "tester", null));
    }

    private async Task<List<SapDocumentRequest>> ConversionsOfAsync(Guid key) =>
        (await RequestsAsync(key)).Where(r => r.Operation == SapRequestOperation.ConvertDraft).ToList();

    /// <summary>NF-e própria na devolução: nota de crédito gravada, em processamento, data da devolução intacta.</summary>
    private async Task AssertOwnCreditMemoStoredAsync(Guid key, int draftEntry, DateTime invoiceDate)
    {
        var saved = await ReloadAsync(key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(draftEntry, saved.SapDraftEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(invoiceDate, saved.InvoiceDate);
        Assert.Equal(0, _lock.LocksHeld);
    }

    /// <summary>O esboço baseado recriado: as três datas de hoje, referência datada, mesma montagem do da confirmação.</summary>
    private static void AssertRebasedOnToday(SapDraftRequest draft, SapDraftRequest confirmed)
    {
        Assert.Equal("oCreditNotes", draft.DocObjectCode);
        Assert.Equal(TodayIso, draft.DocDate);
        Assert.Equal(TodayIso, draft.TaxDate);
        Assert.Equal(TodayIso, draft.DocDueDate);
        Assert.Equal(confirmed.SequenceCode, draft.SequenceCode);
        Assert.Equal(confirmed.DocumentLines, draft.DocumentLines);
        Assert.Null(draft.SequenceSerial);
        Assert.Matches("^SIAGRO T261005[0-9A-F]{5} DOC ", draft.Comments);
    }

    [Fact]
    public async Task Return_confirmed_on_an_earlier_day_is_rebased_on_today_and_converted_once()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sap.CreditMemoAfterConvert = OwnCreditMemo();

        var outcome = await TransmitAsync(ret.Key);

        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        AssertRebasedOnToday(_sap.CreatedDrafts[1], _sap.CreatedDrafts[0]);
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        await AssertOwnCreditMemoStoredAsync(ret.Key, BasedDraftEntry + 1, EarlierDay);

        var requests = await RequestsAsync(ret.Key);
        Assert.All(requests, r => Assert.Equal(SapRequestDocumentType.SalesReturn, r.DocumentType));
        var create = requests.Last(r => r.Operation == SapRequestOperation.CreateDraft);
        Assert.Equal(new DateOnly(2026, 10, 5), SapDocumentRequestLog.DateOfReference(create.Reference));
        Assert.Equal(SapRequestStatus.Succeeded, create.Status);
        Assert.Equal(SapRequestStatus.Succeeded,
            Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        var convert = Assert.Single(await ConversionsOfAsync(ret.Key));
        Assert.Equal(create.Reference, convert.Reference);
        Assert.Equal(SapRequestStatus.Succeeded, convert.Status);
    }

    [Fact]
    public async Task Return_confirmed_today_converts_its_draft_without_any_swap()
    {
        var ret = await ConfirmedReturnAsync();
        var today = new DateTime(2026, 10, 5, 9, 0, 0);
        await SetInvoiceDateAsync(ret.Key, today);
        _sap.CreditMemoAfterConvert = OwnCreditMemo();

        await TransmitAsync(ret.Key);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Equal([BasedDraftEntry], _sap.ConvertedDrafts);
        await AssertOwnCreditMemoStoredAsync(ret.Key, BasedDraftEntry, today);
    }

    [Fact]
    public async Task Rebased_draft_refused_on_conversion_is_converted_on_the_same_day_retry_without_another_swap()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sap.FailConvertWith = new DefaultException("O SAP recusou: estoque insuficiente.");

        var e = await TransmitRefusedAsync(ret.Key);
        Assert.Equal("O SAP recusou: estoque insuficiente.", e.Message);
        Assert.Equal(BasedDraftEntry + 1, (await ReloadAsync(ret.Key)).SapDraftEntry);

        _sap.FailConvertWith = null;
        _sap.CreditMemoAfterConvert = OwnCreditMemo();
        await TransmitAsync(ret.Key);

        // O esboço recriado já é de hoje (referência datada): efetivado, sem nova troca.
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        await AssertOwnCreditMemoStoredAsync(ret.Key, BasedDraftEntry + 1, EarlierDay);
    }

    [Fact]
    public async Task Earlier_day_draft_already_converted_in_sap_is_adopted_without_deleting_or_recreating()
    {
        // Transmitir de ontem sem resposta; a nota de crédito nasceu no SAP. Hoje: adotada — nunca apagada e recriada.
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        var based = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.CreateDraft);
        var convert = await _log.OpenAsync(ret.Key, SapRequestOperation.ConvertDraft, based.Reference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(convert, SapRequestStatus.Unknown, BasedDraftEntry);
        _sap.CreditMemoByReference = OwnCreditMemo();

        await TransmitAsync(ret.Key);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        await AssertOwnCreditMemoStoredAsync(ret.Key, BasedDraftEntry, EarlierDay);
        var adopted = Assert.Single(await ConversionsOfAsync(ret.Key));
        Assert.Equal(convert, adopted.Key);
        Assert.Equal(SapRequestStatus.Succeeded, adopted.Status);
    }

    [Fact]
    public async Task Earlier_day_draft_converted_between_the_probe_and_the_delete_is_adopted_not_recreated()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _withDraftKey = true;
        _sap.AfterDelete = () =>
        {
            _sapErp.SapCreditMemos.Add(new SapCreditMemo
            {
                DocEntry = CreditMemoEntry, DocNum = 7002, DraftKey = BasedDraftEntry, BPLId = 1, DocTotal = Returned * Price,
                Serial = 198240, SeriesStr = "1", Canceled = "N",
            });
            _sapErp.SaveChanges();
        };

        await TransmitAsync(ret.Key);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts); // nenhum baseado novo
        Assert.Empty(_sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        await AssertOwnCreditMemoStoredAsync(ret.Key, BasedDraftEntry, EarlierDay);
        var requests = await RequestsAsync(ret.Key);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await ConversionsOfAsync(ret.Key)).Status);
    }

    [Fact]
    public async Task Transmit_after_an_inform_whose_conversion_was_refused_swaps_the_external_draft_and_converts()
    {
        // B-I2: o "Informar" apagou o baseado, criou o externo e o SAP recusou a efetivação. A nota própria continua possível.
        var ret = await ConfirmedReturnAsync();
        _sap.FailConvertWith = new DefaultException("O SAP recusou: período contábil fechado.");
        await AssertRefusedAsync(ret.Key, "O SAP recusou: período contábil fechado.");
        _sap.FailConvertWith = null;
        _sap.CreditMemoAfterConvert = OwnCreditMemo();

        await TransmitAsync(ret.Key);

        Assert.Equal([BasedDraftEntry, BasedDraftEntry + 1], _sap.DeletedDrafts);
        Assert.Equal(3, _sap.CreatedDrafts.Count);
        AssertRebasedOnToday(_sap.CreatedDrafts[2], _sap.CreatedDrafts[0]);
        Assert.Equal([BasedDraftEntry + 2], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        var saved = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        var succeeded = (await ConversionsOfAsync(ret.Key)).Where(r => r.Status == SapRequestStatus.Succeeded).ToList();
        Assert.False(SapDocumentRequestLog.IsExternalReference(Assert.Single(succeeded).Reference));
    }

    [Fact]
    public async Task Transmit_after_an_inform_that_left_no_draft_creates_today_based_draft_and_converts()
    {
        // B-I2: o SAP recusou o externo e o baseado não foi recriado — a devolução ficou sem esboço.
        var ret = await ConfirmedReturnAsync();
        _sap.FailCreateWith = new DefaultException("O SAP recusou: série inválida.");
        await AssertRefusedAsync(ret.Key,
            "O SAP recusou: série inválida." + SapSalesReturnTaxDocumentService.BasedDraftNotRestoredSuffix);
        _sap.FailCreateWith = null;
        _sap.CreditMemoAfterConvert = OwnCreditMemo();
        Assert.Null((await ReloadAsync(ret.Key)).SapDraftEntry);

        await TransmitAsync(ret.Key);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts); // só o do Informar
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        AssertRebasedOnToday(_sap.CreatedDrafts[1], _sap.CreatedDrafts[0]);
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(ret.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Transmit_with_the_customer_credit_memo_already_booked_refuses_without_deleting_it()
    {
        // O "Informar" lançou a nota do cliente no SAP e não a gravou na devolução: só o Informar conclui.
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        _sap.ConvertThenFailWith = new SapResultUnknownException("timeout");
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        _sap.ConvertThenFailWith = null;

        var e = await TransmitRefusedAsync(ret.Key);

        Assert.Equal(SapSalesInvoiceIssueService.ExternalDraftMessage, e.Message);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts); // o externo que virou nota fica
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        Assert.Single(_sap.ConvertedDrafts);
        var saved = await ReloadAsync(ret.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(BasedDraftEntry + 1, saved.SapDraftEntry);
    }

    [Fact]
    public async Task Uncertain_creation_of_the_rebased_draft_is_looked_up_before_another_is_created()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sap.FailCreateWith = new SapResultUnknownException("timeout");
        _sap.FailCreateOnAttempt = 2; // a 1ª foi o baseado da recusa

        var e = await TransmitRefusedAsync(ret.Key);
        Assert.Equal(SapSalesInvoiceDraftService.ReturnTimeoutMessage, e.Message);
        Assert.Null((await ReloadAsync(ret.Key)).SapDraftEntry);

        // Logo depois, sem o esboço achado: recusa sem criar outro.
        e = await TransmitRefusedAsync(ret.Key);
        Assert.Equal(SapSalesInvoiceIssueService.ReturnCreateUnconfirmedMessage, e.Message);
        Assert.Single(_sap.CreatedDrafts);

        // O esboço aparece (POST lento): é adotado e efetivado — nenhum segundo baseado.
        const int lateDraft = 131777;
        _created.Add(lateDraft);
        _sap.SeedOpenCreditMemoDraft(lateDraft);
        _sap.CreditMemoDraftByReference = new SapDocumentResult(lateDraft, null, Returned * Price, null, null, []);
        _sap.CreditMemoAfterConvert = OwnCreditMemo();

        await TransmitAsync(ret.Key);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Equal([lateDraft], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        await AssertOwnCreditMemoStoredAsync(ret.Key, lateDraft, EarlierDay);
    }

    // ---------------------------------------------------------------- recusas sem o SAP antes do DELETE (rodada residual R1)

    /// <summary>Recusa do Transmitir com o esboço antigo intacto: nenhum DELETE, nenhum esboço novo, ponteiro preservado.</summary>
    private async Task AssertRefusedBeforeTheDeleteAsync(Guid key, string message)
    {
        var e = await TransmitRefusedAsync(key);
        Assert.Equal(message, e.Message);
        Assert.Empty(_sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts); // só o da recusa
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(BasedDraftEntry, (await ReloadAsync(key)).SapDraftEntry);
        Assert.DoesNotContain(await RequestsAsync(key), r => r.Operation == SapRequestOperation.DeleteDraft);
        AssertNeverTwoLiveDrafts();
    }

    [Fact]
    public async Task Origin_line_missing_from_the_sap_invoice_refuses_with_the_old_draft_intact()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sapErp.SapInvoiceLines.RemoveRange(_sapErp.SapInvoiceLines);
        await _sapErp.SaveChangesAsync();

        await AssertRefusedBeforeTheDeleteAsync(ret.Key,
            string.Format(SapSalesReturnDraftBuilder.OriginLineNotFoundMessage, "SOJA", await OriginNoteTextAsync()));
    }

    [Fact]
    public async Task Ambiguous_origin_line_refuses_with_the_old_draft_intact()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = SaleDocEntry, LineNum = 1, ItemCode = "SOJA", Quantity = 1m, Price = Price,
        });
        await _sapErp.SaveChangesAsync();

        await AssertRefusedBeforeTheDeleteAsync(ret.Key,
            string.Format(SapSalesReturnDraftBuilder.OriginLineAmbiguousMessage, "SOJA", await OriginNoteTextAsync()));
    }

    /// <summary>Número da NF da venda como o SAP o mostra (o texto das recusas de linha).</summary>
    private async Task<string> OriginNoteTextAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var sale = await db.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == _s.SaleKeys[0]);
        return sale.TaxDocumentNumber!.Trim().TrimStart('0');
    }

    [Fact]
    public async Task Return_line_without_usage_refuses_with_the_old_draft_intact()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        string originNumber;
        await using (var db = new AppDbContext(TestDb.Options(_s.DatabaseName)))
        {
            foreach (var item in await db.SalesInvoicesItems.Where(i => i.SalesInvoiceKey == ret.Key).ToListAsync())
                item.UsageCode = null;
            await db.SaveChangesAsync();
            originNumber = (await db.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == _s.SaleKeys[0])).InvoiceNumber!;
        }

        await AssertRefusedBeforeTheDeleteAsync(ret.Key,
            string.Format(SapSalesReturnDraftBuilder.MissingUsageMessage, originNumber));
    }

    [Fact]
    public async Task Closed_fiscal_stock_month_of_today_refuses_with_the_old_draft_intact()
    {
        // A nota de crédito sai com a data de hoje (05/10): é por ela que a devolução entra no estoque fiscal.
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        await using (var db = new AppDbContext(TestDb.Options(_s.DatabaseName)))
        {
            foreach (var item in await db.SalesInvoicesItems.Where(i => i.SalesInvoiceKey == ret.Key).ToListAsync())
                item.MovesFiscalInventory = true;
            db.FiscalStockPeriods.Add(new FiscalStockPeriod
            {
                Key = Guid.NewGuid(), BranchCode = "01", Year = 2026, Month = 10, Status = FiscalStockPeriodStatus.Closed,
            });
            await db.SaveChangesAsync();
        }

        await AssertRefusedBeforeTheDeleteAsync(ret.Key,
            "O estoque fiscal de 10/2026 da filial 01 está fechado. Use uma data de entrada no estoque a partir de " +
            "01/11/2026 ou peça a reabertura do mês.");
    }

    // ---------------------------------------------------------------- pesos da própria devolução (rodada residual R3)

    [Fact]
    public async Task Rebased_draft_carries_the_return_weights_not_the_sale_weights()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sap.CreditMemoAfterConvert = OwnCreditMemo();
        var stored = await ReloadAsync(ret.Key);
        Assert.Equal(Returned, stored.NetWeight);

        await TransmitAsync(ret.Key);

        foreach (var draft in new[] { _sap.CreatedDrafts[0], _sap.CreatedDrafts[1] }) // o da recusa e o recriado
        {
            Assert.NotNull(draft.TaxExtension);
            Assert.Equal(stored.NetWeight, draft.TaxExtension!.NetWeight);
            Assert.Equal(stored.GrossWeight, draft.TaxExtension.GrossWeight);
            Assert.Equal("0", draft.TaxExtension.Incoterms); // CIF, como a venda
        }
    }

    // ---------------------------------------------------------------- "Informar": reinformação com o Comments editado (B-M4)

    [Fact]
    public async Task Informing_again_finds_the_booked_credit_memo_by_draft_key_when_the_comments_were_edited_in_sap()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(new FailingSaveUnitOfWork(_s.Db, SavingInformedNote)).InformAsync(Request(ret.Key), "tester"));
        Assert.Equal(CreditMemoEntry, (await ReloadAsync(ret.Key)).SapDocEntry);

        // Alguém editou o Comments da nota de crédito no SAP: a referência não a acha mais; a ORIN.draftKey acha.
        _sap.CreditMemoByReference = null;
        _withDraftKey = true;
        _sapErp.SapCreditMemos.Add(new SapCreditMemo
        {
            DocEntry = CreditMemoEntry, DocNum = 7001, DraftKey = BasedDraftEntry + 1, BPLId = 1, DocTotal = Returned * Price,
            Serial = 175245, SeriesStr = "7", Canceled = "N",
        });
        await _sapErp.SaveChangesAsync();

        await Inform().InformAsync(Request(ret.Key), "tester");

        var done = await ReloadAsync(ret.Key);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        AssertNeverTwoLiveDrafts();
    }

    [Fact]
    public async Task Informing_again_with_another_number_is_refused_when_the_credit_memo_is_found_by_draft_key()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(new FailingSaveUnitOfWork(_s.Db, SavingInformedNote)).InformAsync(Request(ret.Key), "tester"));
        _sap.CreditMemoByReference = null;
        _withDraftKey = true;
        _sapErp.SapCreditMemos.Add(new SapCreditMemo
        {
            DocEntry = CreditMemoEntry, DocNum = 7001, DraftKey = BasedDraftEntry + 1, BPLId = 1, DocTotal = Returned * Price,
            Serial = 175245, SeriesStr = "7", Canceled = "N",
        });
        await _sapErp.SaveChangesAsync();

        await AssertRefusedAsync(ret.Key, string.Format(SapSalesReturnTaxDocumentService.CreditMemoMismatchMessage, 175245, "7"),
            Request(ret.Key, number: "175246"));
    }

    // ---------------------------------------------------------------- pendência do esboço sumido (B-M5)

    [Fact]
    public async Task Inform_that_zeroes_the_vanished_draft_pointer_and_then_fails_drops_the_vanished_draft_pendency()
    {
        var ret = await ConfirmedReturnAsync();
        _s.Db.Context.ChangeTracker.Clear();
        await using (var db = new AppDbContext(TestDb.Options(_s.DatabaseName)))
        {
            var stored = await db.SalesInvoices.SingleAsync(i => i.Key == ret.Key);
            stored.SapCancelPending = true;
            stored.SapCancelPendingReason = SapInvoiceSyncService.ReturnVanishedDraftMessage;
            stored.SapCancelDetectedAt = new DateTime(2026, 10, 5, 8, 0, 0);
            await db.SaveChangesAsync();
        }
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.NotFound;
        _sap.FailCreateWith = new DefaultException("O SAP recusou: série inválida.");

        var saved = await AssertRefusedAsync(ret.Key,
            "O SAP recusou: série inválida." + SapSalesReturnTaxDocumentService.BasedDraftNotRestoredSuffix);

        // O esboço de que a pendência falava saiu da devolução: a pendência não fica velha.
        Assert.Null(saved.SapDraftEntry);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapCancelDetectedAt);
        Assert.Empty(_sap.DeletedDrafts);
    }

    // ---------------------------------------------------------------- "Informar": datas do esboço externo (D1)

    [Fact]
    public async Task Customer_note_is_posted_today_with_the_issue_date_as_tax_date()
    {
        var ret = await ConfirmedReturnAsync();
        await SetInvoiceDateAsync(ret.Key, EarlierDay);
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();

        await Inform().InformAsync(Request(ret.Key), "tester");

        var external = _sap.CreatedDrafts[1];
        Assert.Equal(TodayIso, external.DocDate);
        Assert.Equal("2026-10-02", external.TaxDate);
        Assert.Null(external.DocDueDate);
        Assert.Single(_sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        Assert.Equal(EarlierDay, (await ReloadAsync(ret.Key)).InvoiceDate);
    }
}
