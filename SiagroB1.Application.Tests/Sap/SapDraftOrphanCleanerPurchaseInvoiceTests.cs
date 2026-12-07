using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Limpeza de órfãos com o pedido da nota de entrada de terceiro (GAC-1226 fatia 3): o esboço é procurado entre os
/// esboços <c>oPurchaseInvoices</c>, a nota em OPCH (referência e <c>draftKey</c>), o "esboço atual" e o documento em
/// <c>PurchaseInvoices</c> — nunca em <c>SalesInvoices</c>, <c>Invoices</c> ou <c>CreditNotes</c>. O pedido só é tratado
/// com a trava <c>nfe:{Key}</c> do documento (um Confirmar pode estar prestes a efetivar aquele esboço), e o esboço
/// apagado fecha o ciclo da sonda da Task 7.
/// </summary>
public sealed class SapDraftOrphanCleanerPurchaseInvoiceTests
{
    private const int DraftEntry = PurchaseInvoiceSapScenario.DraftEntry;
    private const string Reference = "A1B2C3D4E5F6";

    /// <summary>Relógio do sistema adiantado: os pedidos são gravados com <c>DateTime.Now</c>.</summary>
    private sealed class ShiftedClock(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + shift;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }

    private static SapDraftOrphanCleaner Cleaner(PurchaseInvoiceSapScenario s, bool withLock = true,
        TimeSpan? shift = null, bool withDraftKeyLookup = true)
    {
        s.Db.Context.ChangeTracker.Clear();
        return new SapDraftOrphanCleaner(s.Db.Context, s.Sap, s.Log, new ShiftedClock(shift ?? TimeSpan.Zero),
            NullLogger<SapDraftOrphanCleaner>.Instance, s.Options,
            withDraftKeyLookup ? new SapInvoiceDraftKeyLookup(s.SapDb) : null, withLock ? s.Lock : null);
    }

    private static async Task<SapDocumentRequest> AddCreateAsync(PurchaseInvoiceSapScenario s, Guid? documentKey = null,
        SapRequestStatus status = SapRequestStatus.Succeeded, int? draftEntry = DraftEntry,
        SapRequestDocumentType type = SapRequestDocumentType.PurchaseInvoice)
    {
        var request = new SapDocumentRequest
        {
            DocumentType = type, DocumentKey = documentKey ?? s.Key,
            Operation = SapRequestOperation.CreateDraft, Reference = Reference, Status = status, SapDraftEntry = draftEntry,
            CreatedBy = "tester", CreatedAt = DateTime.Now.AddMinutes(-20),
        };
        s.Db.Context.SapDocumentRequests.Add(request);
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return request;
    }

    private static async Task<List<SapDocumentRequest>> AllRequestsAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.SapDocumentRequests.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private static SapDocumentResult Document(int entry, int? docNum = null) => new(entry, docNum ?? entry, 1500m, null, null, []);

    private static void AssertNoSaleLookups(PurchaseInvoiceSapScenario s)
    {
        Assert.Equal(0, s.Sap.InvoiceLookups);
        Assert.Equal(0, s.Sap.CreditMemoLookups);
    }

    [Fact]
    public async Task Orphan_purchase_draft_is_found_among_purchase_drafts_deleted_and_closes_the_cycle()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.True(s.Sap.PurchaseInvoiceLookups >= 1);
        AssertNoSaleLookups(s);
        var deletion = Assert.Single(await AllRequestsAsync(s), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.PurchaseInvoice, deletion.DocumentType);
        Assert.Equal(create.Reference, deletion.Reference);
        Assert.Equal(s.Key, deletion.DocumentKey);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(DraftEntry, deletion.SapDraftEntry);
        // O ciclo do Confirmar está FECHADO: a próxima confirmação não sonda um esboço morto.
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        // Trava tomada e solta.
        Assert.Equal(1, s.Lock.LockAttempts);
        Assert.Equal(0, s.Lock.LocksHeld);

        // Segunda rodada: o pedido já não é candidato.
        await Cleaner(s).ExecuteAsync(CancellationToken.None);
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Draft_that_became_a_note_by_reference_is_never_deleted_and_the_request_gets_the_note()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceByReference = Document(139500, 5050);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        AssertNoSaleLookups(s);
        var row = Assert.Single(await AllRequestsAsync(s));
        Assert.Equal(create.Key, row.Key);
        Assert.Equal(139500, row.SapDocEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
    }

    [Fact]
    public async Task Draft_that_became_a_note_by_opch_draft_key_is_never_deleted_and_the_request_gets_the_note()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s, status: SapRequestStatus.Unknown, draftEntry: null);
        // Comments editado no SAP: a referência não acha a nota, mas o OPCH.draftKey liga a nota ao esboço.
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.AddNote(139500, 5050, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        AssertNoSaleLookups(s);
        var row = Assert.Single(await AllRequestsAsync(s));
        Assert.Equal(create.Key, row.Key);
        Assert.Equal(139500, row.SapDocEntry);
        // O esboço fica no pedido: é por ele (draftKey) que a sonda do Confirmar acha a nota para adotar.
        Assert.Equal(DraftEntry, row.SapDraftEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
    }

    [Fact]
    public async Task Draft_that_is_the_current_draft_of_a_purchase_document_is_not_a_candidate()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await s.UpdateAsync(d => d.SapDraftEntry = DraftEntry);
        await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        Assert.Equal(0, s.Lock.LockAttempts);
        Assert.Null(Assert.Single(await AllRequestsAsync(s)).LastError);
    }

    [Fact]
    public async Task Sale_with_the_same_draft_entry_does_not_shield_a_purchase_orphan()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        s.Db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "01", InvoiceNumber = "DS000001",
            InvoiceStatus = InvoiceStatus.Pending, SapDraftEntry = DraftEntry,
        });
        await s.Db.Context.SaveChangesAsync();
        await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        AssertNoSaleLookups(s);
    }

    [Fact]
    public async Task Busy_document_lock_skips_the_request_this_round_and_it_is_cleaned_the_next()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.Lock.EmissionBusy = true;

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        // Um Confirmar segura a trava e pode estar prestes a efetivar este esboço: nada lido, nada apagado, nada gravado.
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        var row = Assert.Single(await AllRequestsAsync(s));
        Assert.Null(row.LastError);
        Assert.Equal(SapRequestStatus.Succeeded, row.Status);

        s.Lock.EmissionBusy = false;
        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Request_of_a_deleted_document_is_also_cleaned_under_the_lock()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var missing = Guid.NewGuid();
        await AddCreateAsync(s, documentKey: missing);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal(1, s.Lock.LockAttempts);
        Assert.Equal(0, s.Lock.LocksHeld);
        AssertNoSaleLookups(s);
    }

    [Fact]
    public async Task Draft_that_became_a_note_during_the_delete_keeps_the_cycle_open_for_adoption()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        // A efetivação terminou no SAP antes do DELETE (404 = sucesso para o cliente): a nota aparece depois.
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(139500, 5050, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var rows = await AllRequestsAsync(s);
        var deletion = Assert.Single(rows, r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.NotEqual(SapRequestStatus.Succeeded, deletion.Status);
        var row = Assert.Single(rows, r => r.Key == create.Key);
        Assert.Equal(139500, row.SapDocEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
        // Ciclo aberto: o Confirmar/sincronização acham a nota e a adotam; a limpeza nunca recria nada.
        Assert.Equal(create.Key, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
        Assert.Empty(s.Sap.CreatedDrafts);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Failed_check_after_the_delete_keeps_the_cycle_open_and_the_request_a_candidate()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.Sap.AfterDelete = () => s.Sap.FailFindPurchaseInvoiceWith = new TimeoutException("SAP lento");

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var rows = await AllRequestsAsync(s);
        var deletion = Assert.Single(rows, r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Unknown, deletion.Status);
        var row = Assert.Single(rows, r => r.Key == create.Key);
        Assert.Null(row.SapDocEntry);
        Assert.Null(row.LastError);
        Assert.Equal(create.Key, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
    }

    /// <summary>
    /// Sobra da revisão da Task 6: a reconferência de duplicidade do Confirmar falha com erro de leitura do SAP ANTES de o
    /// pedido de efetivação ser aberto; o esboço fica aberto no SAP com o pedido de criação Succeeded e o documento
    /// Pendente. A limpeza o apaga e fecha o ciclo.
    /// </summary>
    [Fact]
    public async Task Draft_left_open_by_a_failed_duplicate_recheck_is_deleted_and_the_cycle_closed()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var reader = new SecondCallFailsReader(s);

        await Assert.ThrowsAnyAsync<DefaultException>(() => s.ConfirmAsync(s.Service(reader)));

        Assert.Equal(2, reader.SupplierNoteCalls);
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Empty(s.Sap.DeletedDrafts);
        var created = Assert.Single(await s.RequestsAsync());
        Assert.Equal(SapRequestOperation.CreateDraft, created.Operation);
        Assert.Equal(SapRequestStatus.Succeeded, created.Status);
        Assert.Null((await s.LoadAsync()).SapDraftEntry);
        // O SAP acha o esboço aberto pela referência.
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s, shift: TimeSpan.FromMinutes(20)).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        var deletion = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(created.Reference, deletion.Reference);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        AssertNoSaleLookups(s);
    }

    [Fact]
    public async Task Recent_purchase_request_is_left_alone()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s, shift: TimeSpan.FromMinutes(-10)).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Lock.LockAttempts);
    }

    // ---------- rodada de correção 1 ----------

    /// <summary>J1: documento confirmado e depois estornado/cancelado: o ciclo fechou por CancelInvoice Succeeded.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reversed_or_cancelled_document_is_not_a_candidate(bool reverse)
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await s.ConfirmAsync();
        if (reverse)
            await s.ReverseAsync();
        else
            await s.CancelAsync();
        var before = await s.RequestsAsync();
        Assert.Contains(before, r => r is { Operation: SapRequestOperation.CancelInvoice, Status: SapRequestStatus.Succeeded });
        Assert.Null((await s.LoadAsync()).SapDraftEntry);
        var locks = s.Lock.LockAttempts;
        var lookups = s.Sap.PurchaseInvoiceLookups;

        await Cleaner(s, shift: TimeSpan.FromMinutes(20)).ExecuteAsync(CancellationToken.None);

        Assert.Equal(locks, s.Lock.LockAttempts);
        Assert.Equal(lookups, s.Sap.PurchaseInvoiceLookups);
        Assert.Empty(s.Sap.DeletedDrafts);
        var after = await s.RequestsAsync();
        Assert.Equal(before.Select(r => (r.Key, r.Status, r.LastError, r.SapDocEntry)),
            after.Select(r => (r.Key, r.Status, r.LastError, r.SapDocEntry)));
    }

    /// <summary>J1: o ciclo fechado pela sincronização (Task 10) depois do cancelamento no SAP vale igual.</summary>
    [Fact]
    public async Task Cycle_closed_by_a_sync_cancel_invoice_request_is_not_a_candidate()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s);
        s.Db.Context.SapDocumentRequests.Add(new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key,
            Operation = SapRequestOperation.CancelInvoice, Reference = Reference, Status = SapRequestStatus.Succeeded,
            SapDocEntry = 139120, CreatedBy = "sap-sync", CreatedAt = DateTime.Now.AddMinutes(-10),
        });
        await s.Db.Context.SaveChangesAsync();
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal(0, s.Lock.LockAttempts);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    /// <summary>
    /// J2: conferência de depois do DELETE falhou (DeleteDraft Unknown). Na rodada seguinte não há esboço nem nota (também
    /// pelo draftKey): o DeleteDraft fecha Succeeded — ciclo fechado, faixa some.
    /// </summary>
    [Fact]
    public async Task Next_round_closes_the_unconfirmed_delete_when_neither_draft_nor_note_exists()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.Sap.AfterDelete = () => s.Sap.FailFindPurchaseInvoiceWith = new TimeoutException("SAP lento");
        await Cleaner(s).ExecuteAsync(CancellationToken.None);
        Assert.Equal(SapRequestStatus.Unknown,
            Assert.Single(await AllRequestsAsync(s), r => r.Operation == SapRequestOperation.DeleteDraft).Status);

        s.Sap.AfterDelete = null;
        s.Sap.FailFindPurchaseInvoiceWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = null;
        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var rows = await AllRequestsAsync(s);
        var deletion = Assert.Single(rows, r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, Assert.Single(rows, r => r.Key == create.Key).LastError);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
    }

    /// <summary>
    /// P5: sem a leitura por draftKey (<c>SapInvoiceDraftKeyLookup</c> ausente), "nada pela referência" não prova que o
    /// esboço não virou nota: o DeleteDraft Unknown não fecha e o ciclo fica para a sonda do Confirmar.
    /// </summary>
    [Fact]
    public async Task P5_without_the_draft_key_lookup_the_unconfirmed_delete_stays_unknown()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.Sap.AfterDelete = () => s.Sap.FailFindPurchaseInvoiceWith = new TimeoutException("SAP lento");
        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        s.Sap.AfterDelete = null;
        s.Sap.FailFindPurchaseInvoiceWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = null;
        await Cleaner(s, withDraftKeyLookup: false).ExecuteAsync(CancellationToken.None);

        Assert.Equal(SapRequestStatus.Unknown,
            Assert.Single(await AllRequestsAsync(s), r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>
    /// P5: nenhum esboço conhecido (criação sem resposta e a exclusão do ciclo sem esboço): não há o que conferir pelo
    /// draftKey, então o DeleteDraft Unknown não fecha.
    /// </summary>
    [Fact]
    public async Task P5_without_a_known_draft_the_unconfirmed_delete_stays_unknown()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s, status: SapRequestStatus.Unknown, draftEntry: null);
        s.Db.Context.SapDocumentRequests.Add(new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key,
            Operation = SapRequestOperation.DeleteDraft, Reference = Reference, Status = SapRequestStatus.Unknown,
            CreatedBy = "tester", CreatedAt = DateTime.Now.AddMinutes(-19),
        });
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal(SapRequestStatus.Unknown,
            Assert.Single(await AllRequestsAsync(s), r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>J2: na rodada seguinte a nota aparece só pelo draftKey: nada fecha, o pedido recebe a nota.</summary>
    [Fact]
    public async Task Next_round_finds_the_note_by_draft_key_and_keeps_the_cycle_open()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s);
        s.Sap.PurchaseInvoiceDraftByReference = Document(DraftEntry);
        s.Sap.AfterDelete = () => s.Sap.FailFindPurchaseInvoiceWith = new TimeoutException("SAP lento");
        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        s.Sap.AfterDelete = null;
        s.Sap.FailFindPurchaseInvoiceWith = null;
        s.Sap.PurchaseInvoiceDraftByReference = null;
        s.AddNote(139500, 5050, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();
        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        var rows = await AllRequestsAsync(s);
        Assert.Equal(SapRequestStatus.Unknown,
            Assert.Single(rows, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        var row = Assert.Single(rows, r => r.Key == create.Key);
        Assert.Equal(139500, row.SapDocEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
        Assert.Equal(create.Key, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
    }

    /// <summary>
    /// A lista de candidatos é lida antes da trava: o Confirmar que a segurava pode ter fechado o ciclo nesse meio tempo
    /// (aqui: criação que não aconteceu → Failed). Sob a trava o pedido é relido; deixou de ser candidato → nada feito,
    /// e o status gravado pelo Confirmar não é sobrescrito com o lido antes.
    /// </summary>
    [Fact]
    public async Task Request_closed_by_a_confirm_while_the_cleaner_waited_for_the_lock_is_left_alone()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s, status: SapRequestStatus.Unknown, draftEntry: null);
        var confirmFinishing = new LockThatRunsFirst(() =>
            s.Log.CloseAsync(create.Key, SapRequestStatus.Failed, error: "a criação não aconteceu"));

        s.Db.Context.ChangeTracker.Clear();
        await new SapDraftOrphanCleaner(s.Db.Context, s.Sap, s.Log, new ShiftedClock(TimeSpan.Zero),
            NullLogger<SapDraftOrphanCleaner>.Instance, s.Options, new SapInvoiceDraftKeyLookup(s.SapDb), confirmFinishing)
            .ExecuteAsync(CancellationToken.None);

        Assert.Equal(1, confirmFinishing.Acquired);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        var row = Assert.Single(await AllRequestsAsync(s));
        Assert.Equal(SapRequestStatus.Failed, row.Status);
        Assert.Equal("a criação não aconteceu", row.LastError);
    }

    /// <summary>Trava livre que, ao ser tomada, roda antes o que outra operação terminou de gravar.</summary>
    private sealed class LockThatRunsFirst(Func<Task> before)
        : SiagroB1.Application.Services.Nfe.NfeNumberReservationService(null!, null!)
    {
        public int Acquired { get; private set; }

        public override async Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            await before();
            Acquired++;
            return new Release();
        }

        private sealed class Release : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Primeira procura de duplicidade sem nota; a segunda (reconferência antes de efetivar) falha.</summary>
    private sealed class SecondCallFailsReader(PurchaseInvoiceSapScenario s) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public int SupplierNoteCalls { get; private set; }

        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode,
            int number, string series, CancellationToken ct = default) =>
            ++SupplierNoteCalls == 2
                ? throw new TimeoutException("SAP lento")
                : base.FindLiveBySupplierNoteAsync(cardCode, number, series, ct);
    }

    // ---------- Task 9 (ruling R3): o pedido da devolução de compra (ORPC) ----------

    [Fact]
    public async Task Orphan_purchase_return_draft_is_found_among_credit_note_drafts_deleted_and_closes_the_cycle()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await AddCreateAsync(s, type: SapRequestDocumentType.PurchaseReturn);
        s.Sap.PurchaseCreditNoteDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.Contains(Reference, s.Sap.PurchaseCreditNoteDraftLookups);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        AssertNoSaleLookups(s);
        var deletion = Assert.Single(await AllRequestsAsync(s), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal((SapRequestDocumentType.PurchaseReturn, SapRequestStatus.Succeeded, (int?)DraftEntry),
            (deletion.DocumentType, deletion.Status, deletion.SapDraftEntry));
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseReturn));
    }

    [Fact]
    public async Task Purchase_return_draft_that_became_a_credit_note_is_never_deleted()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var create = await AddCreateAsync(s, type: SapRequestDocumentType.PurchaseReturn);
        s.Sap.PurchaseCreditNoteByReference = Document(1690, 1690);
        s.Sap.PurchaseCreditNoteDraftByReference = Document(DraftEntry);

        await Cleaner(s).ExecuteAsync(CancellationToken.None);

        Assert.Empty(s.Sap.DeletedDrafts);
        var row = Assert.Single(await AllRequestsAsync(s));
        Assert.Equal((create.Key, (int?)1690), (row.Key, row.SapDocEntry));
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
    }
}
