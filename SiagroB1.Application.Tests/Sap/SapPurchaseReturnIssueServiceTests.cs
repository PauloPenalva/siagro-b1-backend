using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.PurchaseReturnIssueHarness;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da devolução de compra em SAPB1 (GAC-1226 fatia 5, Task 9, spec §6.2): pré-condições antes de qualquer
/// escrita, esboço <c>oPurchaseCreditNotes</c> baseado na OPCH com a retenção da origem, conferência do total líquido,
/// efetivação, leitura de volta e a devolução Pendente com a NF-e em processamento.
/// </summary>
public class SapPurchaseReturnIssueServiceTests
{
    [Fact]
    public async Task Issue_creates_one_credit_note_and_keeps_return_pending_processing()
    {
        var h = await CreateAsync();

        var outcome = await h.IssueAsync();

        Assert.Equal(1, h.Sap.CreateAttempts);
        var draft = Assert.Single(h.Sap.CreatedPurchaseCreditNoteDrafts);
        Assert.Equal(CounterNoteSapScenario.SequenceCode, draft.SequenceCode);
        Assert.Contains("REF. A NF 198255 DO DIA 02/12/2026. " + Reason, draft.Comments);
        var line = Assert.Single(draft.DocumentLines);
        Assert.Equal((18, (int?)PurchaseReturnSapScenario.ThirdPartyDocEntry, (int?)0),
            (line.BaseType, line.BaseEntry, line.BaseLine));
        Assert.Single(h.Sap.ConvertedDrafts);

        var saved = await h.ReturnAsync();
        Assert.Equal(((int?)DraftEntry, (int?)DocEntry, (int?)DocEntry), (saved.SapDraftEntry, saved.SapDocEntry, saved.SapDocNum));
        Assert.Equal((SapTaxDocumentFormat.Number(Serial), "001"), (saved.TaxDocumentNumber, saved.TaxDocumentSeries));
        Assert.Equal((NfeStatus.Processing, SapSalesInvoiceIssueService.SentReason), (saved.NfeStatus, saved.NfeStatusReason));
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Equal((0.10m, "E009"), (saved.SapWithheldAmount, saved.SapWithholdingCodes));
        Assert.Null(saved.SapPendingReason);
        var today = SapSalesInvoiceIssueService.BrasiliaToday(h.B.Clock).ToDateTime(TimeOnly.MinValue);
        Assert.Equal(((DateTime?)today, (DateTime?)today), (saved.IssueDate, saved.PostingDate));
        var item = saved.Items.Single();
        Assert.Equal(("5202", "5202-F01", 12m, 6m), (item.Cfop, item.SapTaxCode, item.IcmsRate, item.IcmsValue));
        Assert.Equal(0m, item.FunruralValue);

        Assert.Equal((NfeStatus.Processing, (InvoiceStatus?)InvoiceStatus.Pending), (outcome.NfeStatus, outcome.InvoiceStatus));
        var requests = await h.RequestsAsync();
        Assert.All(requests, r => Assert.Equal((SapRequestStatus.Succeeded, SapRequestDocumentType.PurchaseReturn),
            (r.Status, r.DocumentType)));
        Assert.Equal([SapRequestOperation.CreateDraft, SapRequestOperation.ConvertDraft], requests.Select(r => r.Operation));
        Assert.Equal((1, 0), (h.B.Lock.LockAttempts, h.B.Lock.LocksHeld));
    }

    [Fact]
    public async Task Counter_note_origin_cites_the_producer_note_in_the_comments()
    {
        var h = await CreateAsync(fromCounterNote: true);

        await h.IssueAsync();

        var draft = Assert.Single(h.Sap.CreatedPurchaseCreditNoteDrafts);
        Assert.Contains("REF. A NF 78 DO DIA 13/11/2026.", draft.Comments);
        Assert.Equal((int?)PurchaseReturnSapScenario.CounterNoteDocEntry, draft.DocumentLines.Single().BaseEntry);
    }

    [Fact]
    public async Task Counter_note_origin_without_the_producer_note_cites_the_counter_note_itself()
    {
        var h = await CreateAsync(fromCounterNote: true);
        await h.S.UpdateAsync(h.S.CounterNoteKey, n => n.ProducerInvoiceKey = Guid.NewGuid());

        await h.IssueAsync();

        Assert.Contains("REF. A NF 25 DO DIA 14/11/2026.", Assert.Single(h.Sap.CreatedPurchaseCreditNoteDrafts).Comments);
    }

    [Fact]
    public async Task Origin_without_withholding_sends_no_codes_and_stores_none()
    {
        var h = await CreateAsync();
        h.S.SapDb.SapPurchaseInvoiceWithholdings.RemoveRange(h.S.SapDb.SapPurchaseInvoiceWithholdings);
        await h.S.SapDb.SaveChangesAsync();

        await h.IssueAsync();

        var line = Assert.Single(Assert.Single(h.Sap.CreatedPurchaseCreditNoteDrafts).DocumentLines);
        Assert.Equal("tNO", line.WTLiable);
        Assert.Equal(PurchaseInvoiceSapWithholdingNone, (await h.ReturnAsync()).SapWithholdingCodes);
    }

    private const string PurchaseInvoiceSapWithholdingNone =
        SiagroB1.Application.Services.PurchaseInvoices.PurchaseInvoiceSapWithholding.NoneMarker;

    // ---------- pré-condições: nada criado no SAP ----------

    private static async Task AssertRefusedAsync(PurchaseReturnIssueHarness h, string expected, bool contains = false,
        SapPurchaseInvoiceReader? reader = null)
    {
        h.NewRequest();
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync(reader: reader));

        if (contains)
            Assert.Contains(expected, e.Message);
        else
            Assert.Equal(expected, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        Assert.Empty(await h.RequestsAsync());
        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.None, (int?)null), (saved.NfeStatus, saved.SapDocEntry));
    }

    [Fact]
    public async Task Refuses_a_return_that_is_not_pending()
    {
        var h = await CreateAsync();
        await h.UpdateReturnAsync(r => r.InvoiceStatus = InvoiceStatus.Confirmed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(SapPurchaseReturnIssueService.NotPendingMessage, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    [Fact]
    public async Task Refuses_a_return_already_in_sap()
    {
        var h = await CreateAsync();
        await h.UpdateReturnAsync(r =>
        {
            r.SapDocEntry = DocEntry;
            r.SapDocNum = DocEntry;
        });

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapPurchaseReturnIssueService.AlreadyInSapMessage, DocEntry), e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    [Fact]
    public async Task Refuses_when_the_origin_is_cancelled_in_sap()
    {
        var h = await CreateAsync();
        h.S.SapDb.SapPurchaseInvoices.Single(i => i.DocEntry == PurchaseReturnSapScenario.ThirdPartyDocEntry).Canceled = "Y";
        await h.S.SapDb.SaveChangesAsync();

        await AssertRefusedAsync(h, string.Format(SapPurchaseReturnIssueService.OriginNotLiveMessage,
            PurchaseReturnSapScenario.ThirdPartyDocEntry));
    }

    [Fact]
    public async Task Refuses_when_the_counter_note_origin_is_not_authorized()
    {
        var h = await CreateAsync(fromCounterNote: true);
        await h.S.UpdateAsync(h.S.CounterNoteKey, n => n.NfeStatus = NfeStatus.Processing);

        await AssertRefusedAsync(h, PurchaseInvoicesNfeReturnCreateService.CounterNoteNotAuthorizedMessage);
    }

    [Fact]
    public async Task Refuses_beyond_the_siagro_balance()
    {
        var h = await CreateAsync();
        await h.UpdateReturnAsync(r => r.Items.Single().Quantity = 120m);

        await AssertRefusedAsync(h, "passa do saldo devolvível da compra", contains: true);
    }

    [Fact]
    public async Task Refuses_beyond_the_sap_balance_returned_outside_the_siagro()
    {
        var h = await CreateAsync();
        await h.S.AddSapReturnAsync(900, 70m);

        await AssertRefusedAsync(h, string.Format(SapPurchaseReturnBalance.ReturnedOutsideMessage,
            PurchaseReturnSapScenario.Item, "70", "30"));
    }

    [Fact]
    public async Task Refuses_a_line_without_origin()
    {
        var h = await CreateAsync();
        await h.UpdateReturnAsync(r => r.Items.Single().PurchaseInvoiceItemOriginKey = null);

        await AssertRefusedAsync(h, "não aponta um item da entrada", contains: true);
    }

    [Fact]
    public async Task Refuses_when_the_base_line_is_not_found_in_the_origin()
    {
        var h = await CreateAsync();
        h.S.SapDb.SapPurchaseInvoiceLines
            .Single(l => l.DocEntry == PurchaseReturnSapScenario.ThirdPartyDocEntry && l.LineNum == 0).Quantity = 90m;
        await h.S.SapDb.SaveChangesAsync();

        await AssertRefusedAsync(h, string.Format(SapPurchaseBaseLineMap.BaseLineNotFoundMessage,
            PurchaseReturnSapScenario.Item, PurchaseReturnSapScenario.ThirdPartyDocEntry));
    }

    [Fact]
    public async Task Refuses_when_the_origin_withholding_cannot_be_read()
    {
        var h = await CreateAsync();

        await AssertRefusedAsync(h, "Não foi possível ler a retenção da nota de entrada 139151 no SAP: tente de novo.",
            reader: new FailingOriginWithholdingReader(h.S.SapDb));
    }

    [Fact]
    public async Task Refuses_when_the_fiscal_stock_month_of_today_is_closed()
    {
        var h = await CreateAsync();
        var today = SapSalesInvoiceIssueService.BrasiliaToday(h.B.Clock);
        h.S.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
        {
            BranchCode = PurchaseReturnSapScenario.Branch, Year = today.Year, Month = today.Month,
            Status = FiscalStockPeriodStatus.Closed,
        });
        await h.S.Db.SaveChangesAsync();

        await AssertRefusedAsync(h, "está fechado", contains: true);
    }

    private sealed class FailingOriginWithholdingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapWithholdingRead> ReadWithholdingAsync(SapMarketingDocument kind, int docEntry,
            CancellationToken ct = default) =>
            kind == SapMarketingDocument.PurchaseInvoice
                ? throw new TimeoutException("banco do SAP lento")
                : base.ReadWithholdingAsync(kind, docEntry, ct);
    }

    // ---------- total, recusas do SAP ----------

    [Fact]
    public async Task Total_mismatch_deletes_the_draft_and_refuses_with_both_values()
    {
        var h = await CreateAsync();
        h.ProgramPosting(DraftEntry, DocEntry, docTotal: 40m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapPurchaseReturnIssueService.TotalMismatchMessage, 40.10m, 50m), e.Message);
        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.None, (int?)null), (saved.InvoiceStatus, saved.NfeStatus, saved.SapDocEntry));
    }

    [Fact]
    public async Task Draft_with_an_inherited_header_discount_is_deleted_and_refused()
    {
        var h = await CreateAsync();
        h.Sap.NextDraft = h.Sap.NextDraft! with { TotalDiscount = 0.10m };

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapPurchaseReturnIssueService.HeaderDiscountMessage, 0.10m), e.Message);
        Assert.EndsWith("NF-e não emitida.", e.Message);
        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.None, (int?)null), (saved.NfeStatus, saved.SapDocEntry));
    }

    [Fact]
    public async Task Sap_refusing_the_draft_keeps_the_return_pending_with_the_sap_message()
    {
        var h = await CreateAsync();
        h.Sap.FailCreateWith = new DefaultException("Linha base já fechada.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        await AssertPendingWithSapErrorAsync(h, e.Message, "Linha base já fechada.");
    }

    [Fact]
    public async Task Sap_refusing_the_conversion_keeps_the_return_pending_with_the_sap_message()
    {
        var h = await CreateAsync();
        h.Sap.FailConvertWith = new DefaultException("Período contábil bloqueado.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        await AssertPendingWithSapErrorAsync(h, e.Message, "Período contábil bloqueado.");
    }

    private static async Task AssertPendingWithSapErrorAsync(PurchaseReturnIssueHarness h, string actual, string message)
    {
        Assert.Equal(message, actual);
        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.None, (int?)null), (saved.InvoiceStatus, saved.NfeStatus, saved.SapDocEntry));
        Assert.Equal(message, await h.B.Log.LastErrorAsync(h.ReturnKey, SapRequestDocumentType.PurchaseInvoice,
            SapRequestDocumentType.PurchaseReturn));
        Assert.Empty(h.Sap.ConvertedDrafts);
    }

    // ---------- portões ----------

    [Fact]
    public async Task Write_block_refuses_before_any_read()
    {
        var h = await CreateAsync();
        h.B.Options = new SapServiceLayerOptions("", "SBO_X", "manager", "senha", false, "SBO_X");

        // Chave inexistente: recusar pela escrita bloqueada (e não "não encontrado") prova que nada foi lido.
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.Service().IssueAsync(Guid.NewGuid(), "tester"));

        Assert.StartsWith(SapServiceLayerOptions.NotConfiguredPrefix, e.Message);
        Assert.Equal((0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseCreditNoteLookups, h.B.Lock.LockAttempts));
    }

    [Fact]
    public async Task Busy_lock_refuses_without_calling_sap()
    {
        var h = await CreateAsync();
        h.B.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.True(SapPurchaseInvoicePostService.IsBusy(e));
        Assert.Equal((0, 0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseCreditNoteLookups,
            h.Sap.PurchaseCreditNoteDraftLookups.Count, h.Sap.DraftStateLookups));
    }

    [Fact]
    public async Task Applies_only_to_a_tracked_purchase_return()
    {
        var h = await CreateAsync();
        var service = h.Service();

        Assert.True(await service.AppliesToAsync(h.ReturnKey));
        Assert.False(await service.AppliesToAsync(h.S.ThirdPartyKey));
        Assert.False(await service.AppliesToAsync(h.S.CounterNoteKey));

        // Origem sem nota no SAP: a devolução não é acompanhada.
        await h.S.UpdateAsync(h.S.ThirdPartyKey, o => o.SapDocEntry = null);
        Assert.False(await service.AppliesToAsync(h.ReturnKey));
    }

    [Fact]
    public async Task Tax_read_failure_saves_the_note_with_the_warning()
    {
        var h = await CreateAsync();

        await h.IssueAsync(reader: new FailingReturnTaxReader(h.S.SapDb));

        var saved = await h.ReturnAsync();
        Assert.Equal(((int?)DocEntry, NfeStatus.Processing, InvoiceStatus.Pending), (saved.SapDocEntry, saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal(SapPurchaseReturnIssueService.TaxReadFailedMessage, saved.SapPendingReason);
        Assert.Single(h.Sap.ConvertedDrafts);
    }

    private sealed class FailingReturnTaxReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(SapMarketingDocument kind, int docEntry,
            CancellationToken ct = default) => throw new TimeoutException("banco do SAP lento");
    }

    [Fact]
    public void Reason_comes_from_the_comments_written_by_the_return()
    {
        Assert.Equal(Reason, SapPurchaseReturnIssueService.ReasonOf($"Devolução da NF-e 198255 série 1. Motivo: {Reason}"));
        Assert.Null(SapPurchaseReturnIssueService.ReasonOf("Sem motivo."));
        Assert.Null(SapPurchaseReturnIssueService.ReasonOf(null));
    }

    [Fact]
    public async Task Status_read_failure_does_not_fail_the_issuance()
    {
        var h = await CreateAsync();
        var applier = h.Applier(new FakeSapFiscalDocumentSource(), new FailingCreditNoteReader(h.S.SapDb));

        var outcome = await h.Service(applier: applier).IssueAsync(h.ReturnKey, "tester");

        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.Processing, (int?)DocEntry), (saved.NfeStatus, saved.SapDocEntry));
    }

    private sealed class FailingCreditNoteReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(SapMarketingDocument kind, int docEntry,
            CancellationToken ct = default) => throw new TimeoutException("banco do SAP lento");
    }
}
