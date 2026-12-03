using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.CounterNoteIssueHarness;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da contra-nota em SAPB1 (GAC-1226 fatia 4, Task 9, spec §6.3): pré-condições antes de qualquer escrita,
/// esboço com a sequência da filial e conferência do total líquido da retenção, efetivação, leitura de volta (número,
/// série, imposto, retenção) e o documento Pendente com a NF-e em processamento.
/// </summary>
public class SapCounterNoteIssueServiceTests
{
    [Fact]
    public async Task Issue_creates_one_note_and_keeps_document_pending_processing()
    {
        var h = await CreateAsync();

        var outcome = await h.IssueAsync();

        var draft = Assert.Single(h.Sap.CreatedPurchaseInvoiceDrafts);
        Assert.Equal(CounterNoteSapScenario.SequenceCode, draft.SequenceCode);
        Assert.Equal(h.ProducerAccessKey, draft.UserFields!["U_ChaveAcesso"]);
        Assert.Equal([DraftEntry], h.Sap.ConvertedDrafts);

        var note = await h.NoteAsync();
        Assert.Equal(((int?)DraftEntry, (int?)DocEntry, (int?)DocNum), (note.SapDraftEntry, note.SapDocEntry, note.SapDocNum));
        Assert.Equal(("000198247", "001"), (note.TaxDocumentNumber, note.TaxDocumentSeries));
        Assert.Equal((NfeStatus.Processing, (string?)null, "Nota enviada ao SAP. Aguardando autorização."),
            (note.NfeStatus, note.NfeStatusCode, note.NfeStatusReason));
        Assert.Equal(InvoiceStatus.Pending, note.InvoiceStatus);
        Assert.Equal(2.04m, note.SapWithheldAmount);
        Assert.Null(note.SapPendingReason);
        var today = SapSalesInvoiceIssueService.BrasiliaToday(h.B.Clock).ToDateTime(TimeOnly.MinValue);
        Assert.Equal(((DateTime?)today, (DateTime?)today), (note.IssueDate, note.PostingDate));

        // Imposto da linha lido de PCH1/PCH4.
        var line = note.Items.Single();
        Assert.Equal(("1102", "1102-F01", 12m, 15m), (line.Cfop, line.SapTaxCode, line.IcmsRate, line.IcmsValue));

        Assert.Equal((NfeStatus.Processing, (InvoiceStatus?)InvoiceStatus.Pending), (outcome.NfeStatus, outcome.InvoiceStatus));
        Assert.Equal(SapSalesInvoiceIssueService.SentReason, outcome.Reason);

        var requests = await h.RequestsAsync();
        Assert.All(requests, r => Assert.Equal(SapRequestStatus.Succeeded, r.Status));
        Assert.Equal([SapRequestOperation.CreateDraft, SapRequestOperation.ConvertDraft], requests.Select(r => r.Operation));
        Assert.Equal((1, 0), (h.B.Lock.LockAttempts, h.B.Lock.LocksHeld));
    }

    [Fact]
    public async Task Without_series_and_sequence_in_the_result_reads_them_from_opch()
    {
        var h = await CreateAsync();
        h.Sap.PurchaseInvoiceAfterConvert = h.Sap.PurchaseInvoiceAfterConvert! with { SequenceSerial = null, SeriesString = null };

        await h.IssueAsync();

        var note = await h.NoteAsync();
        Assert.Equal(("000198247", "001"), (note.TaxDocumentNumber, note.TaxDocumentSeries));
    }

    // ---------- pré-condições: nada criado no SAP ----------

    private static async Task AssertRefusedAsync(CounterNoteIssueHarness h, string expected, bool contains = false)
    {
        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        if (contains)
            Assert.Contains(expected, e.Message);
        else
            Assert.Equal(expected, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        Assert.Empty(await h.RequestsAsync());
    }

    [Fact]
    public async Task Refuses_a_document_that_is_not_pending()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.InvoiceStatus = InvoiceStatus.Confirmed);

        await AssertRefusedAsync(h, SapCounterNoteIssueService.NotPendingMessage);
    }

    [Fact]
    public async Task Refuses_a_document_with_nfe_status()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.NfeStatus = NfeStatus.Rejected);

        // Revisão da Task 9 (3): sem nota no SAP o texto não traz número (nada de "(nota de entrada )").
        await AssertRefusedAsync(h, SapCounterNoteIssueService.NfeAlreadyStartedMessage);
    }

    [Fact]
    public async Task Refuses_a_document_already_in_sap()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n =>
        {
            n.SapDocEntry = DocEntry;
            n.SapDocNum = DocNum;
        });

        await AssertRefusedAsync(h, string.Format(SapCounterNoteIssueService.AlreadyInSapMessage, DocNum));
    }

    [Fact]
    public async Task Refuses_when_the_producer_note_is_pending()
    {
        var h = await CreateAsync();
        await h.S.UpdateProducerAsync(p => p.InvoiceStatus = InvoiceStatus.Pending);

        await AssertRefusedAsync(h, SapCounterNoteIssueService.ProducerNotReadyMessage);
    }

    [Fact]
    public async Task Refuses_when_the_producer_note_is_in_sap()
    {
        var h = await CreateAsync();
        await h.S.UpdateProducerAsync(p => p.SapDocEntry = 139000);

        await AssertRefusedAsync(h, SapCounterNoteIssueService.ProducerNotReadyMessage);
    }

    [Fact]
    public async Task Refuses_when_the_producer_key_is_not_44_digits()
    {
        var h = await CreateAsync();
        await h.S.UpdateProducerAsync(p => p.ChaveNFe = "3526111234");

        await AssertRefusedAsync(h, SapCounterNoteIssueService.ProducerNotReadyMessage);
    }

    /// <summary>Sem o número do produtor o Comments do esboço sairia "REF. A NF  DO DIA" (parked da Task 7).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("000")]
    public async Task Refuses_when_the_producer_note_has_no_number(string? number)
    {
        var h = await CreateAsync();
        await h.S.UpdateProducerAsync(p => p.TaxDocumentNumber = number);

        await AssertRefusedAsync(h, SapCounterNoteIssueService.ProducerNumberMissingMessage);
    }

    [Fact]
    public async Task Refuses_when_the_withholding_is_not_chosen()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.SapWithholdingCodes = null);

        await AssertRefusedAsync(h, "Escolha a retenção (SAP) da contra-nota.");
    }

    [Fact]
    public async Task Refuses_withholding_codes_unknown_or_inactive_in_sap()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.SapWithholdingCodes = "E008,E099");

        await AssertRefusedAsync(h, string.Format(SapCounterNoteIssueService.UnknownWithholdingMessage, "E099"));
    }

    [Fact]
    public async Task Refuses_a_line_without_usage()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.Items.Single().UsageCode = null);

        await AssertRefusedAsync(h, string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, 1));
    }

    [Fact]
    public async Task Refuses_a_line_with_freight()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.Items.Single().FreightValue = 10m);

        await AssertRefusedAsync(h, SapPurchaseInvoicePostingRules.LineChargesMessage);
    }

    [Fact]
    public async Task Refuses_a_line_in_another_unit()
    {
        var h = await CreateAsync();
        await h.UpdateNoteAsync(n => n.Items.Single().UnitOfMeasureCode = "TON");

        await AssertRefusedAsync(h, string.Format(SapPurchaseInvoicePostingRules.UnitMismatchMessage, 1, "TRIGO", "TON", "KG"));
    }

    [Fact]
    public async Task Refuses_when_the_fiscal_stock_month_of_today_is_closed()
    {
        var h = await CreateAsync();
        var today = SapSalesInvoiceIssueService.BrasiliaToday(h.B.Clock);
        h.S.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = today.Year, Month = today.Month, Status = FiscalStockPeriodStatus.Closed });
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();

        await AssertRefusedAsync(h, "está fechado", contains: true);
    }

    [Fact]
    public async Task Sap_read_failure_refuses_with_the_read_message()
    {
        var h = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            h.Service(reader: new FailingWithholdingReader(h.S.SapDb)).IssueAsync(h.NoteKey, "tester", null));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    /// <summary>
    /// Revisão final (Important 1): a nota do produtor confirmada antes do deploy (ou com a filial desligada) fica sem
    /// SapDocEntry mesmo quando o Fiscal já digitou a contra-nota (ou uma nota avulsa) no SAP com a chave do produtor.
    /// </summary>
    [Fact]
    public async Task Live_sap_note_with_the_producer_key_from_outside_the_siagro_refuses_before_creating()
    {
        var h = await CreateAsync();
        h.AddNote(SecondDocEntry, SecondDocNum, null);
        await h.S.SapDb.SaveChangesAsync();

        await AssertRefusedAsync(h, string.Format(SapCounterNoteIssueService.LiveNoteWithProducerKeyMessage, SecondDocNum));
        await AssertNothingSavedAsync(h);
    }

    [Fact]
    public async Task Cancelled_sap_note_with_the_producer_key_does_not_refuse()
    {
        var h = await CreateAsync();
        h.AddNote(SecondDocEntry, SecondDocNum, null);
        h.S.SapDb.SapPurchaseInvoices.Local.Single(i => i.DocEntry == SecondDocEntry).Canceled = "Y";
        await h.S.SapDb.SaveChangesAsync();

        await h.IssueAsync();

        Assert.Equal((int?)DocEntry, (await h.NoteAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Sap_read_failure_in_the_producer_key_check_refuses_with_the_read_message()
    {
        var h = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            h.Service(reader: new FailingKeyReader(h.S.SapDb)).IssueAsync(h.NoteKey, "tester", null));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    private static async Task AssertNothingSavedAsync(CounterNoteIssueHarness h)
    {
        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.None, (int?)null), (note.NfeStatus, note.SapDocEntry));
    }

    private sealed class FailingKeyReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapPurchaseInvoiceRef?> LiveByAccessKeyAsync(string cardCode, string accessKey,
            int? exceptDocEntry = null, CancellationToken ct = default) => throw new TimeoutException("banco do SAP lento");
    }

    private sealed class FailingWithholdingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlySet<string>> ActiveWithholdingCodesAsync(IReadOnlyCollection<string> codes,
            CancellationToken ct = default) => throw new TimeoutException("banco do SAP lento");
    }

    // ---------- total, recusas do SAP ----------

    [Fact]
    public async Task Total_mismatch_deletes_the_draft_and_refuses_with_both_values()
    {
        var h = await CreateAsync();
        h.ProgramPosting(DraftEntry, DocEntry, DocNum, docTotal: 100m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(string.Format(SapCounterNoteTotalCheck.MismatchMessage, 102.04m, 125m), e.Message);
        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        Assert.Empty(h.Sap.ConvertedDrafts);
        var note = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.None, (int?)null), (note.InvoiceStatus, note.NfeStatus, note.SapDocEntry));
    }

    [Fact]
    public async Task Sap_refusing_the_draft_keeps_the_document_pending_with_the_sap_message()
    {
        var h = await CreateAsync();
        h.Sap.FailCreateWith = new DefaultException("Código de retenção não permitido para o parceiro.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal("Código de retenção não permitido para o parceiro.", e.Message);
        await AssertPendingWithSapErrorAsync(h, e.Message);
    }

    [Fact]
    public async Task Sap_refusing_the_conversion_keeps_the_document_pending_with_the_sap_message()
    {
        var h = await CreateAsync();
        h.Sap.FailConvertWith = new DefaultException("Período contábil bloqueado.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal("Período contábil bloqueado.", e.Message);
        await AssertPendingWithSapErrorAsync(h, e.Message);
    }

    private static async Task AssertPendingWithSapErrorAsync(CounterNoteIssueHarness h, string message)
    {
        var note = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.None, (int?)null), (note.InvoiceStatus, note.NfeStatus, note.SapDocEntry));
        Assert.Equal(message, await h.B.Log.LastErrorAsync(h.NoteKey, SapRequestDocumentType.PurchaseInvoice));
        Assert.Empty(h.Sap.ConvertedDrafts);
    }

    // ---------- portões ----------

    [Fact]
    public async Task Write_block_refuses_before_any_read()
    {
        var h = await CreateAsync();
        h.B.Options = new SapServiceLayerOptions("", "SBO_X", "manager", "senha", false, "SBO_X");

        // Chave inexistente: recusar pela escrita bloqueada (e não "não encontrado") prova que nada foi lido.
        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            h.Service().IssueAsync(Guid.NewGuid(), "tester", null));

        Assert.StartsWith(SapServiceLayerOptions.NotConfiguredPrefix, e.Message);
        Assert.Equal((0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseInvoiceLookups, h.B.Lock.LockAttempts));
    }

    [Fact]
    public async Task Document_that_is_not_a_counter_note_is_refused()
    {
        var h = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            h.Service().IssueAsync(h.S.ProducerKey, "tester", null));

        Assert.Equal(SapCounterNoteIssueService.OnlyCounterNoteMessage, e.Message);
        Assert.Equal(0, h.Sap.CreateAttempts);
    }

    [Fact]
    public async Task Busy_lock_refuses_without_calling_sap()
    {
        var h = await CreateAsync();
        h.B.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.IssueAsync());

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
        Assert.True(SapPurchaseInvoicePostService.IsBusy(e));
        Assert.Equal((0, 0, 0), (h.Sap.CreateAttempts, h.Sap.PurchaseInvoiceLookups, h.Sap.DraftStateLookups));
    }

    [Fact]
    public void Requires_no_series()
    {
        Assert.False(new SapCounterNoteIssueService(null!, null!, null!, null!, null!, null!, null!, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SapCounterNoteIssueService>.Instance).RequiresSeries);
    }

    // ---------- leitura da situação logo depois (spec §6.3 passo 6) ----------

    [Fact]
    public async Task Status_is_read_right_after_issuing_under_the_lock()
    {
        var h = await CreateAsync();
        h.B.Lock.NonReentrant = true;
        var fiscal = new FakeSapFiscalDocumentSource();
        fiscal.PurchaseInvoiceInfos[DocEntry] = new SapFiscalDocumentInfo(DocEntry, null, false, false, null,
            Rejected: true, StatusReason: "Cód. 539 - Duplicidade de NF-e", CompanyScoped: true);

        var outcome = await h.Service(applier: h.Applier(fiscal)).IssueAsync(h.NoteKey, "tester", null);

        Assert.Equal((NfeStatus.Rejected, "Cód. 539 - Duplicidade de NF-e"), (outcome.NfeStatus, outcome.Reason));
        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.Rejected, InvoiceStatus.Pending, (int?)DocEntry), (note.NfeStatus, note.InvoiceStatus, note.SapDocEntry));
        Assert.Equal(1, fiscal.PurchaseInvoiceCalls);
        Assert.Equal((1, 0, 0), (h.B.Lock.LockAttempts, h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
    }

    [Fact]
    public async Task Status_read_failure_does_not_fail_the_issuance()
    {
        var h = await CreateAsync();
        var applier = h.Applier(new FakeSapFiscalDocumentSource(), new FailingNoteReader(h.S.SapDb));

        var outcome = await h.Service(applier: applier).IssueAsync(h.NoteKey, "tester", null);

        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.Processing, (int?)DocEntry), (note.NfeStatus, note.SapDocEntry));
    }

    private sealed class FailingNoteReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default) =>
            throw new TimeoutException("banco do SAP lento");
    }

    // ---------- imposto e retenção ilegíveis ----------

    [Fact]
    public async Task Tax_read_failure_saves_the_note_with_the_warning()
    {
        var h = await CreateAsync();

        await h.Service(reader: new FailingTaxReader(h.S.SapDb)).IssueAsync(h.NoteKey, "tester", null);

        var note = await h.NoteAsync();
        Assert.Equal(((int?)DocEntry, NfeStatus.Processing, InvoiceStatus.Pending), (note.SapDocEntry, note.NfeStatus, note.InvoiceStatus));
        Assert.Equal(SapCounterNoteIssueService.TaxReadFailedMessage, note.SapPendingReason);
        Assert.Single(h.Sap.ConvertedDrafts);
    }

    private sealed class FailingTaxReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapWithholdingRead> ReadWithholdingAsync(int docEntry, CancellationToken ct = default) =>
            throw new TimeoutException("banco do SAP lento");
    }
}
