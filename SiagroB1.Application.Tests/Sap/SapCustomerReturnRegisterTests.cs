using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Devolução do cliente em SAPB1 (GAC-1226 parte B, tarefa 4): a nota que o CLIENTE emitiu vira nota de crédito externa
/// (sequência −2) criada direto, sem esboço baseado, e efetivada na hora. <c>RegisterNewAsync</c> roda na transação de
/// quem chama; <c>CompensateNewAsync</c> desfaz o que ficou no SAP, sem nunca lançar.
/// </summary>
public sealed class SapCustomerReturnRegisterTests : IAsyncLifetime
{
    private SapFiscalAdjustmentScenario _s = null!;
    private TestLogger<SapSalesReturnTaxDocumentService> _logger = null!;

    public async Task InitializeAsync()
    {
        _s = await SapFiscalAdjustmentScenario.CreateAsync(SalesInvoiceType.FiscalReturn, withLoad: false);
        _logger = new TestLogger<SapSalesReturnTaxDocumentService>();
        _s.Sap.DraftFactory = d => new SapDocumentResult(CustomerDraftEntry, null, _s.Total, null, null,
            d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());
        _s.Sap.CreditMemoAfterConvert = _s.Note();
    }

    public Task DisposeAsync()
    {
        _s.Dispose();
        return Task.CompletedTask;
    }

    private const int CustomerDraftEntry = 9100;
    private const string CustomerNumber = "175245";

    private static InformTaxDocumentRequest Request(string number = CustomerNumber) =>
        new(Guid.NewGuid(), number, "007", new string('1', 44), new DateTime(2026, 12, 18));

    private SapSalesReturnTaxDocumentService Service(IUnitOfWork db, SapServiceLayerOptions? options = null) =>
        new(db, _s.Sap, _s.Log, options ?? _s.Options, _s.IssueService(db), _s.DraftService(db),
            new SapFiscalAdjustmentScenario.BrasiliaClock(), _logger);

    private async Task<(IUnitOfWork Db, SalesInvoice Doc)> LoadAsync()
    {
        var db = _s.Seed.NewDb();
        var doc = await _s.LoadTrackedAsync(db);
        doc.TaxDocumentIssuedByThirdParty = true;
        return (db, doc);
    }

    [Fact]
    public async Task Register_creates_one_credit_memo_draft_without_based_and_converts_it()
    {
        var (db, doc) = await LoadAsync();

        await Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester");

        var draft = Assert.Single(_s.Sap.CreatedCreditMemoDrafts);
        Assert.Equal(-2, draft.SequenceCode);
        Assert.Equal(175245, draft.SequenceSerial);
        Assert.Equal("7", draft.SeriesString);
        Assert.All(draft.DocumentLines, l => Assert.Null(l.BaseType));
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Equal([CustomerDraftEntry], _s.Sap.ConvertedDrafts);

        var saved = await _s.ReloadAsync();
        Assert.Equal(CustomerDraftEntry, saved.SapDraftEntry);
        Assert.Equal(SapFiscalAdjustmentScenario.CreditMemoNoteEntry, saved.SapDocEntry);
        Assert.Equal(SapFiscalAdjustmentScenario.CreditMemoNoteEntry, saved.SapDocNum);
    }

    [Fact]
    public async Task Register_writes_the_cfop_the_draft_answered_on_each_line()
    {
        var (db, doc) = await LoadAsync();

        await Service(db).RegisterNewAsync(doc, null, Request(), "tester");

        Assert.All((await _s.ReloadAsync()).Items, i => Assert.Equal("1202", i.Cfop));
        Assert.DoesNotContain("DEV REF NF", Assert.Single(_s.Sap.CreatedCreditMemoDrafts).Comments);
    }

    [Fact]
    public async Task Register_refuses_before_the_sap_when_writing_is_blocked()
    {
        var (db, doc) = await LoadAsync();
        var blocked = _s.Options with { SapDatabase = "OUTRO_BANCO" };

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db, blocked).RegisterNewAsync(doc, _s.Origin, Request(), "tester"));

        Assert.Equal(blocked.WriteBlockReason, e.Message);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Register_refuses_a_document_that_already_has_a_note_in_the_sap(bool withDocEntry)
    {
        var (db, doc) = await LoadAsync();
        if (withDocEntry) doc.SapDocEntry = 55; else doc.SapDraftEntry = 54;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester"));

        Assert.Equal("A devolução do cliente já tem nota no SAP.", e.Message);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Register_refusal_on_draft_creation_throws_and_never_recreates_a_based_draft()
    {
        var (db, doc) = await LoadAsync();
        _s.Sap.FailCreateWith = new DefaultException("SAP recusou o esboço");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester"));

        Assert.Equal("SAP recusou o esboço", e.Message);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(1, _s.Sap.CreateAttempts);
        Assert.Null(doc.SapDraftEntry);
    }

    [Fact]
    public async Task Convert_refusal_throws_and_compensation_deletes_the_draft()
    {
        var (db, doc) = await LoadAsync();
        _s.Sap.FailConvertWith = new DefaultException("SAP recusou a efetivação");

        await Assert.ThrowsAsync<DefaultException>(() => Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester"));
        Assert.Equal(CustomerDraftEntry, doc.SapDraftEntry);
        await Service(db).CompensateNewAsync(doc, "tester");

        Assert.Contains(CustomerDraftEntry, _s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CancelledCreditMemos);
    }

    [Fact]
    public async Task Compensation_cancels_the_credit_memo_when_it_was_converted()
    {
        var (db, doc) = await LoadAsync();
        await Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester");

        await Service(db).CompensateNewAsync(doc, "tester");

        Assert.Equal([SapFiscalAdjustmentScenario.CreditMemoNoteEntry], _s.Sap.CancelledCreditMemos);
        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Compensation_never_throws_and_logs_the_credit_memo_left_in_the_sap()
    {
        var (db, doc) = await LoadAsync();
        await Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester");
        _s.Sap.FailCancelCreditMemoWith = new InvalidOperationException("SAP fora do ar");

        await Service(db).CompensateNewAsync(doc, "tester");

        var entry = Assert.Single(_logger.Entries, x => x.Level == LogLevel.Error);
        Assert.Equal(
            $"Nota de crédito {SapFiscalAdjustmentScenario.CreditMemoNoteEntry} da devolução do cliente {doc.Key} ficou no SAP " +
            "sem documento no Siagro: cancele-a no SAP.", entry.Message);
    }

    [Fact]
    public async Task Compensation_with_nothing_in_the_sap_does_nothing()
    {
        var (db, doc) = await LoadAsync();

        await Service(db).CompensateNewAsync(doc, "tester");

        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CancelledCreditMemos);
    }

    [Fact]
    public async Task Compensation_failing_to_delete_the_draft_does_not_throw()
    {
        var (db, doc) = await LoadAsync();
        _s.Sap.FailConvertWith = new DefaultException("SAP recusou a efetivação");
        await Assert.ThrowsAsync<DefaultException>(() => Service(db).RegisterNewAsync(doc, _s.Origin, Request(), "tester"));
        _s.Sap.FailDeleteWith = new InvalidOperationException("SAP fora do ar");

        await Service(db).CompensateNewAsync(doc, "tester");

        Assert.Contains(_logger.Entries, x => x.Level == LogLevel.Error && x.Message.Contains(CustomerDraftEntry.ToString()));
    }
}
