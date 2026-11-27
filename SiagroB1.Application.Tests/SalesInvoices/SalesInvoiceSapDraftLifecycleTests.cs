using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using Recorder = SiagroB1.Application.Tests.ShipmentLoads.SapDraftBillingScenario.RecordingUnitOfWork;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Esboço do SAP acompanhando o documento de saída depois do faturamento (GAC-1226 parte B, B10): estornar,
/// cancelar e excluir apagam o esboço; reconfirmar cria outro; com a nota já criada no SAP (SapDraftEntry +
/// SapDocEntry) o Siagro recusa tudo, em qualquer NfeStatus, e só o caminho da sincronização (CancelAfterNfeAsync)
/// passa. Atomicidade provada pelo protocolo da transação (o InMemory não desfaz nada).
/// </summary>
public class SalesInvoiceSapDraftLifecycleTests : IDisposable
{
    private const int SapInvoiceEntry = 310026;
    private const int NewDraftEntry = 131417;
    private const string Refusal = "O SAP recusou: -1116 - Documento em uso por outro usuário";

    private const string SapIssuedMessage =
        "A nota fiscal deste documento já existe no SAP: cancele a nota no SAP e o Siagro acompanha pela sincronização.";

    private readonly SapDraftBillingScenario _s = new();

    public void Dispose() => _s.Dispose();

    /// <summary>Carga faturada em filial ligada: documento Confirmado com o esboço 131416.</summary>
    private async Task<SalesInvoice> BilledAsync(bool linkedBranch = true)
    {
        await _s.SeedAsync(linkedBranch);
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);

        var invoice = _s.Invoice();
        await _s.Billing().ExecuteAsync(invoice, "tester");

        var saved = await _s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(linkedBranch ? SapDraftBillingScenario.DraftEntry : null, saved.SapDraftEntry);
        return saved;
    }

    private SalesInvoicesReverseConfirmService Reverse(Recorder db, bool withDraft = true) => new(db,
        new SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentReleasesRecalculateShippedService(db.Context),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
        new FakeStringLocalizer<Resource>(),
        erpDraft: withDraft ? _s.DraftService(db) : null);

    private SalesInvoicesConfirmService Confirm(Recorder db)
    {
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        return new SalesInvoicesConfirmService(db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesInvoicesUsageGuardService(usages),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>(),
            TaxTestServices.Gate(db, "SAPB1"),
            erpDraft: _s.DraftService(db));
    }

    private SalesInvoicesCancelService Cancel(Recorder db) => new(db,
        new SalesShipmentReleasesRecalculateShippedService(db.Context),
        new SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesCancelService>.Instance,
        erpDraft: _s.DraftService(db));

    private SalesInvoicesDeleteService Delete(Recorder db) => new(db,
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesDeleteService>.Instance,
        erpDraft: _s.DraftService(db));

    private async Task<SalesInvoice> ReloadAsync(Guid key) =>
        await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);

    [Fact]
    public async Task Reversing_deletes_the_draft_and_clears_the_entry()
    {
        var invoice = await BilledAsync();
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Equal(["Begin", "Commit"], db.Log);

        var deletion = (await _s.RequestsAsync()).Last();
        Assert.Equal(SapRequestOperation.DeleteDraft, deletion.Operation);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, deletion.SapDraftEntry);
    }

    [Theory]
    [InlineData("O esboço deste documento não existe mais no SAP: estorne a confirmação e confirme de novo.", false)]
    [InlineData("Documento de saída possui retorno.", true)]
    public async Task Reversing_clears_only_the_vanished_draft_pendency(string reason, bool kept)
    {
        var invoice = await BilledAsync();
        invoice.SapCancelPending = true;
        invoice.SapCancelPendingReason = reason;
        invoice.SapCancelDetectedAt = new DateTime(2026, 11, 27, 9, 0, 0);
        await _s.Db.SaveChangesAsync();
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(kept, saved.SapCancelPending);
        Assert.Equal(kept ? reason : null, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Sap_failure_deleting_the_draft_fails_the_reversal()
    {
        var invoice = await BilledAsync();
        _s.Sap.FailDeleteWith = new DefaultException(Refusal);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Refusal, e.Message);
        Assert.Equal("Rollback", db.Log.Last());
        Assert.DoesNotContain("Commit", db.Log);
        Assert.Empty(_s.Sap.DeletedDrafts);
        // O esboço continua no documento: o SAP não o apagou.
        Assert.Equal(SapDraftBillingScenario.DraftEntry, invoice.SapDraftEntry);

        var deletion = (await _s.RequestsAsync()).Last();
        Assert.Equal(SapRequestOperation.DeleteDraft, deletion.Operation);
        Assert.Equal(SapRequestStatus.Failed, deletion.Status);
        Assert.Equal(Refusal, deletion.LastError);
    }

    /// <summary>
    /// Resíduo aceito: commit que falhou depois de apagar o esboço deixa o documento Confirmado apontando para um
    /// esboço que não existe mais. Estornar de novo resolve, porque o cliente da Service Layer trata o 404 da exclusão
    /// como sucesso (a exclusão de mentira aqui completa, como o cliente real completa no 404).
    /// </summary>
    [Fact]
    public async Task Deleting_a_draft_already_gone_in_sap_is_success()
    {
        var invoice = await BilledAsync();

        // 1ª tentativa: o SAP apaga o esboço, mas o commit do Siagro falha.
        var failing = new Recorder(_s.Db, failCommit: true);
        await Assert.ThrowsAnyAsync<Exception>(() => Reverse(failing).ExecuteAsync(invoice.Key, "tester"));
        Assert.Equal(["Begin", "Commit", "Rollback"], failing.Log);
        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);

        // Estado do banco real depois do rollback: Confirmado, com o esboço que já sumiu do SAP.
        var tracked = await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
        tracked.InvoiceStatus = InvoiceStatus.Confirmed;
        tracked.SapDraftEntry = SapDraftBillingScenario.DraftEntry;
        await _s.Db.SaveChangesAsync();

        var db = new Recorder(_s.Db);
        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        // A segunda exclusão "achou" o esboço já apagado e completou; nenhum esboço foi recriado.
        Assert.Equal([SapDraftBillingScenario.DraftEntry, SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Single(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Reconfirming_a_load_document_creates_a_new_draft()
    {
        var invoice = await BilledAsync();
        await Reverse(new Recorder(_s.Db)).ExecuteAsync(invoice.Key, "tester");

        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total, NewDraftEntry);
        var db = new Recorder(_s.Db);
        await Confirm(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal(2, _s.Sap.CreatedDrafts.Count);
        Assert.Equal(_s.Sap.CreatedDrafts[0].CardCode, _s.Sap.CreatedDrafts[1].CardCode);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NewDraftEntry, saved.SapDraftEntry);

        var creation = (await _s.RequestsAsync()).Last();
        Assert.Equal(SapRequestOperation.CreateDraft, creation.Operation);
        Assert.Equal(SapRequestStatus.Succeeded, creation.Status);
        Assert.Equal(NewDraftEntry, creation.SapDraftEntry);
    }

    [Fact]
    public async Task Commit_failure_after_reconfirming_deletes_the_new_draft()
    {
        var invoice = await BilledAsync();
        await Reverse(new Recorder(_s.Db)).ExecuteAsync(invoice.Key, "tester");

        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total, NewDraftEntry);
        var db = new Recorder(_s.Db, failCommit: true);
        await Assert.ThrowsAnyAsync<Exception>(() => Confirm(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(["Begin", "Commit", "Rollback"], db.Log);
        Assert.Equal([SapDraftBillingScenario.DraftEntry, NewDraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(SapRequestStatus.Failed, (await _s.RequestsAsync()).Last().Status);
    }

    [Fact]
    public async Task Reconfirming_in_an_unlinked_branch_calls_nothing()
    {
        var invoice = await BilledAsync(linkedBranch: false);
        await Reverse(new Recorder(_s.Db)).ExecuteAsync(invoice.Key, "tester");

        var db = new Recorder(_s.Db);
        await Confirm(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await ReloadAsync(invoice.Key)).SapDraftEntry);
        Assert.Equal(0, _s.Sap.CreateAttempts);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(await _s.RequestsAsync());
    }

    [Fact]
    public async Task Cancelling_a_confirmed_document_deletes_the_draft()
    {
        var invoice = await BilledAsync();
        var db = new Recorder(_s.Db);

        await Cancel(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Null(saved.SapDraftEntry);
    }

    [Fact]
    public async Task Sap_failure_deleting_the_draft_fails_the_cancellation()
    {
        var invoice = await BilledAsync();
        _s.Sap.FailDeleteWith = new DefaultException(Refusal);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Cancel(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Refusal, e.Message);
        Assert.Equal(["Begin", "Rollback"], db.Log);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, invoice.SapDraftEntry);
    }

    [Theory]
    [InlineData(NfeStatus.None)]
    [InlineData(NfeStatus.Processing)]
    [InlineData(NfeStatus.Authorized)]
    [InlineData(NfeStatus.Rejected)]
    public async Task Document_whose_sap_invoice_exists_cannot_be_reversed_cancelled_or_deleted(NfeStatus status)
    {
        var invoice = await BilledAsync();
        invoice.SapDocEntry = SapInvoiceEntry;
        invoice.NfeStatus = status;
        await _s.Db.SaveChangesAsync();

        var reverse = new Recorder(_s.Db);
        var e1 = await Assert.ThrowsAsync<DefaultException>(() => Reverse(reverse).ExecuteAsync(invoice.Key, "tester"));
        var cancel = new Recorder(_s.Db);
        var e2 = await Assert.ThrowsAsync<DefaultException>(() => Cancel(cancel).ExecuteAsync(invoice.Key, "tester"));
        var delete = new Recorder(_s.Db);
        var e3 = await Assert.ThrowsAsync<DefaultException>(() => Delete(delete).ExecuteAsync(invoice.Key, "tester"));

        Assert.All([e1.Message, e2.Message, e3.Message], m => Assert.Equal(SapIssuedMessage, m));
        // Recusa antes de qualquer escrita: estorno e cancelamento nem abrem transação.
        Assert.Empty(reverse.Log);
        Assert.Empty(cancel.Log);
        Assert.DoesNotContain("Commit", delete.Log);
        Assert.Empty(_s.Sap.DeletedDrafts);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, saved.SapDraftEntry);
        Assert.Equal(SapInvoiceEntry, saved.SapDocEntry);
    }

    /// <summary>"Desvincular NFs do SAP" cancela em Deferred: o documento emitido pelo Siagro não sai por ali.</summary>
    [Fact]
    public async Task Unlinking_refuses_a_document_issued_by_siagro()
    {
        var invoice = await BilledAsync();
        invoice.SapDocEntry = SapInvoiceEntry;
        await _s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Cancel(new Recorder(_s.Db)).CancelForUnlinkAsync(invoice.Key, "tester"));

        Assert.Equal(SapIssuedMessage, e.Message);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
    }

    /// <summary>Cancelamento em Deferred (transação de outro) nunca fala com o SAP: documento com esboço é recusado.</summary>
    [Fact]
    public async Task Deferred_cancellation_refuses_a_document_with_a_draft()
    {
        var invoice = await BilledAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Cancel(new Recorder(_s.Db)).CancelForRefusalAsync(invoice.Key, "tester"));

        Assert.Contains("esboço", e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Cancellation_coming_from_the_nfe_path_still_passes()
    {
        var invoice = await BilledAsync();
        invoice.SapDocEntry = SapInvoiceEntry;
        invoice.NfeStatus = NfeStatus.Cancelled;
        await _s.Db.SaveChangesAsync();
        var db = new Recorder(_s.Db);

        await Cancel(db).CancelAfterNfeAsync(invoice.Key, "sync");

        Assert.Equal(["Begin", "Commit"], db.Log);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        // O esboço virou a nota no SAP: nada a apagar, e o vínculo fica como histórico.
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, saved.SapDraftEntry);
    }

    [Fact]
    public async Task Deleting_a_pending_document_with_a_leftover_draft_deletes_it()
    {
        var invoice = await BilledAsync();
        // Estado anômalo (estorno sem o serviço do esboço): Pendente ainda com esboço.
        await Reverse(new Recorder(_s.Db), withDraft: false).ExecuteAsync(invoice.Key, "tester");
        Assert.Equal(SapDraftBillingScenario.DraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        var db = new Recorder(_s.Db);

        Assert.True(await Delete(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        Assert.False(await _s.Db.Context.SalesInvoices.AnyAsync(i => i.Key == invoice.Key));
    }
}
