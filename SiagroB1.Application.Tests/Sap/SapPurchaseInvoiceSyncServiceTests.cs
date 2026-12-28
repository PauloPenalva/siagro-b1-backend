using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// A sincronização acompanha o Documento de Entrada lançado no SAP (GAC-1226 fatia 3, Task 10, spec §6.6): nota cancelada
/// no SAP com o documento Confirmado → o documento volta a Pendente com aviso (pelas regras do Estornar, sem chamar o SAP);
/// regra do Siagro que recusa → continua Confirmado com o aviso e o motivo; Pendente com nota viva de uma tentativa
/// anterior → confirmado por adoção (pelo Confirmar, com todas as conferências dele). A trava <c>nfe:{Key}</c> é de
/// sessão e não é reentrante: os testes que importam usam a trava de teste em modo <see cref="FakeNfeNumberReservationService.NonReentrant"/>.
/// </summary>
public sealed class SapPurchaseInvoiceSyncServiceTests
{
    private const string Reference = "A1B2C3D4E5F6";
    private static readonly DateTime CancelledOn = new(2026, 11, 29, 10, 30, 0);

    // ---------- montagem ----------

    /// <summary>
    /// Escopos de DI da sincronização: contexto próprio no banco do cenário, a porta SAP do cenário (mesma trava, mesmo
    /// falso da Service Layer, mesmo registro de pedidos) e o Confirmar/Estornar de sempre.
    /// </summary>
    private static ServiceProvider Provider(PurchaseInvoiceSapScenario s,
        SiagroB1.Application.Services.Nfe.NfeNumberReservationService? documentLock = null,
        SapRuralProducerNoteRule? rural = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(s.DatabaseName)));
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddScoped(_ => new SapInvoiceDraftKeyLookup(s.SapDb));
        services.AddScoped<IPurchaseInvoiceErpDocument>(sp =>
        {
            var db = sp.GetRequiredService<UnitOfWork>();
            return new SapPurchaseInvoicePostService(db, TaxTestServices.IssuanceGate(db, "SAPB1"), s.Sap, s.Log, s.Options,
                new SapPurchaseInvoiceReader(s.SapDb), PurchaseNfeTestSeed.Partners(), documentLock ?? s.Lock, s.Clock,
                NullLogger<SapPurchaseInvoicePostService>.Instance, new SapInvoiceDraftKeyLookup(s.SapDb), rural);
        });
        services.AddScoped(sp => TaxTestServices.PurchaseConfirm(sp.GetRequiredService<UnitOfWork>(), "SAPB1",
            PurchaseNfeTestSeed.Partners(), erpDocument: sp.GetRequiredService<IPurchaseInvoiceErpDocument>(),
            futureDelivery: new PurchaseFutureDeliveryRules(sp.GetRequiredService<UnitOfWork>(), TestConfiguration.Erp("SAPB1"),
                PurchaseNfeTestSeed.Partners(), rural)));
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<UnitOfWork>();
            return new PurchaseInvoicesReverseConfirmService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()),
                erp: sp.GetRequiredService<IPurchaseInvoiceErpDocument>(),
                futureDelivery: new PurchaseFutureDeliveryRules(db, TestConfiguration.Erp("SAPB1"), PurchaseNfeTestSeed.Partners(), rural));
        });
        return services.BuildServiceProvider();
    }

    private sealed class Harness(PurchaseInvoiceSapScenario s,
        SiagroB1.Application.Services.Nfe.NfeNumberReservationService? documentLock = null,
        SapRuralProducerNoteRule? rural = null)
    {
        public ServiceProvider Provider { get; } = SapPurchaseInvoiceSyncServiceTests.Provider(s, documentLock, rural);
        public InMemorySapInvoiceSyncLock CompanyLock { get; } = new();
        public CountingReader Reader { get; } = new(s.SapDb);

        public SapPurchaseInvoiceSyncService Service(IServiceScopeFactory? scopes = null, SapPurchaseInvoiceReader? reader = null,
            Microsoft.Extensions.Logging.ILogger<SapPurchaseInvoiceSyncService>? logger = null)
        {
            s.Db.Context.ChangeTracker.Clear();
            return new SapPurchaseInvoiceSyncService(new AppDbContext(TestDb.Options(s.DatabaseName)), reader ?? Reader,
                scopes ?? Provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext(), CompanyLock, s.Clock,
                logger ?? NullLogger<SapPurchaseInvoiceSyncService>.Instance, s.Log, s.Sap, s.Options);
        }

        public Task SyncAsync() => Service().SyncAllAsync(CancellationToken.None);
    }

    /// <summary>Leitor do banco do SAP que conta as leituras de OPCH pela sincronização.</summary>
    private sealed class CountingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public int Reads { get; private set; }
        public Exception? FailWith { get; set; }

        /// <summary>Roda depois de cada leitura de uma nota por DocEntry (ex.: a nota é cancelada no SAP logo depois).</summary>
        public Action<SapPurchaseInvoiceRef?>? AfterFindByDocEntry { get; set; }

        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(IReadOnlyCollection<int> docEntries,
            CancellationToken ct = default)
        {
            Reads++;
            return FailWith is not null ? throw FailWith : base.FindByDocEntriesAsync(docEntries, ct);
        }

        public override async Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default)
        {
            Reads++;
            if (FailWith is not null)
                throw FailWith;
            var note = await base.FindByDocEntryAsync(docEntry, ct);
            AfterFindByDocEntry?.Invoke(note);
            return note;
        }
    }

    /// <summary>Falha ao abrir o primeiro escopo: um problema num documento não pode parar os demais.</summary>
    private sealed class FlakyScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _calls;

        public IServiceScope CreateScope() =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("falha inesperada") : inner.CreateScope();
    }

    /// <summary>Tudo o que o falso da Service Layer já fez: a sincronização nunca pode mexer em nada disso no ramo A.</summary>
    private static (int Creates, int Converts, int Deletes, int Cancels, int Lookups, int DraftStates) SapCalls(
        PurchaseInvoiceSapScenario s) =>
        (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count, s.Sap.DeletedDrafts.Count, s.Sap.CancelledPurchaseInvoices.Count,
            s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups);

    /// <summary>A nota cancelada no SAP como no SAP de teste: <c>'Y'</c> na nota e a linha de estorno (<c>'C'</c>) com outro DocEntry.</summary>
    private static void CancelInSap(PurchaseInvoiceSapScenario s, int docEntry, DateTime? updateDate)
    {
        var note = s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == docEntry);
        note.Canceled = "Y";
        note.UpdateDate = updateDate;
        s.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry + 50000, DocNum = note.DocNum + 50000, DocDate = note.DocDate, CardCode = note.CardCode,
            Canceled = "C", Serial = note.Serial, SeriesStr = note.SeriesStr, Model = note.Model, DraftKey = null,
            DocTotal = note.DocTotal, UpdateDate = updateDate,
        });
        s.SapDb.SaveChanges();
    }

    private static string CancelledText(DateTime date) =>
        string.Format(CultureInfo.InvariantCulture, SapPurchaseInvoiceSyncService.CancelledInSapMessage, date);

    private static string KeptPrefix(DateTime date) =>
        string.Format(CultureInfo.InvariantCulture, SapPurchaseInvoiceSyncService.CancelledButKeptMessage, date, "");

    /// <summary>
    /// Tentativa anterior com a nota lançada e a gravação do Siagro que falhou (o que o Confirmar da Task 7 deixa): criação
    /// Succeeded com o esboço, efetivação Unknown com a nota e o motivo, a nota viva em OPCH pelo draftKey.
    /// </summary>
    private static async Task SeedPostedButNotSavedAsync(PurchaseInvoiceSapScenario s, TimeSpan age,
        int? draftKey = DraftEntry)
    {
        var at = DateTime.Now - age;
        s.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key,
                Operation = SapRequestOperation.CreateDraft, Reference = Reference, Status = SapRequestStatus.Succeeded,
                SapDraftEntry = DraftEntry, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = s.Key,
                Operation = SapRequestOperation.ConvertDraft, Reference = Reference, Status = SapRequestStatus.Unknown,
                SapDraftEntry = DraftEntry, SapDocEntry = DocEntry, LastError = SapPurchaseInvoicePostService.SaveFailedMessage,
                CreatedBy = "tester", CreatedAt = at.AddSeconds(1), UpdatedAt = at.AddSeconds(1),
            });
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        s.AddNote(DocEntry, DocNum, draftKey: draftKey);
        s.AddLine(DocEntry, 0, "TRIGO", 1500m);
        await s.SapDb.SaveChangesAsync();
    }

    /// <summary>Pendente, filial ligada, relógio na hora real (os pedidos são gravados com <c>DateTime.Now</c>).</summary>
    private static async Task<PurchaseInvoiceSapScenario> PendingAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        return s;
    }

    // ---------- A: Confirmado com nota no SAP ----------

    [Fact]
    public async Task Note_cancelled_in_sap_returns_the_document_to_pending_with_the_warning()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        var createReference = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CreateDraft).Reference;
        CancelInSap(s, DocEntry, CancelledOn);
        // A trava de sessão: se a sincronização a segurasse em volta do Estornar, o documento nunca andaria.
        s.Lock.NonReentrant = true;
        var before = SapCalls(s);

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Equal(((int?)null, (int?)null, (int?)null), (saved.SapDocEntry, saved.SapDraftEntry, saved.SapDocNum));
        Assert.Equal(((string?)null, (string?)null, 0m), (saved.Items.Single().SapTaxCode, saved.Items.Single().Cfop, saved.Items.Single().IcmsValue));
        // A data do aviso é a OPCH.UpdateDate da nota.
        Assert.Equal(CancelledText(CancelledOn.Date), saved.SapPendingReason);
        Assert.Null(saved.ApprovedBy);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.UpdatedBy);
        Assert.NotNull(saved.SapPendingAt);
        // A Service Layer nunca é chamada neste ramo.
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(before, SapCalls(s));
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
        // O ciclo do lançamento fica FECHADO para a sonda do Confirmar: pedido CancelInvoice Succeeded com a referência dele.
        var cancel = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry, createReference, SapInvoiceSyncService.SyncUser),
            (cancel.Status, cancel.SapDocEntry, cancel.Reference, cancel.CreatedBy));
        Assert.Equal(SapRequestDocumentType.PurchaseInvoice, cancel.DocumentType);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>Liga a cobertura fiscal de compra: sem ela as regras da entrega futura não agem.</summary>
    private static async Task EnablePurchaseCoverageAsync(PurchaseInvoiceSapScenario s)
    {
        var settings = await s.Db.Context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == 1);
        if (settings is null)
            s.Db.Context.SapIntegrationSettings.Add(settings = new SapIntegrationSettings { Key = 1 });
        (settings.FiscalCoverageEnabled, settings.PurchaseCoverageEnabled) = (true, true);
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
        await s.Db.SaveChangesAsync();
    }

    /// <summary>
    /// GAC-1226 parte B (spec 6.2): a NF mãe cancelada no SAP volta a Pendente mesmo com remessa viva, que continua
    /// apontando para ela; o mesmo estorno pedido pelo usuário é recusado.
    /// </summary>
    [Fact]
    public async Task Future_delivery_mother_cancelled_in_sap_is_followed_and_the_remittance_stays()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d => d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother);
        await EnablePurchaseCoverageAsync(s);
        var remittance = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, InvoiceNumber = "DE000900",
            InvoiceStatus = InvoiceStatus.Confirmed, FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance,
            PurchaseInvoiceOriginKey = s.Key,
        };
        s.Db.Context.PurchaseInvoices.Add(remittance);
        await s.Db.SaveChangesAsync();
        var h = new Harness(s);
        using (var scope = h.Provider.CreateScope())
            Assert.Contains("remessas vinculadas (nº DE000900)", (await Assert.ThrowsAsync<DefaultException>(() => scope.ServiceProvider
                .GetRequiredService<PurchaseInvoicesReverseConfirmService>().ExecuteAsync(s.Key, "tester"))).Message);
        CancelInSap(s, DocEntry, CancelledOn);

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, PurchaseFutureDeliveryRole.Mother), (saved.InvoiceStatus, saved.FutureDeliveryRole));
        Assert.Equal(CancelledText(CancelledOn.Date), saved.SapPendingReason);
        var kept = await s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == remittance.Key);
        Assert.Equal((InvoiceStatus.Confirmed, (Guid?)s.Key), (kept.InvoiceStatus, kept.PurchaseInvoiceOriginKey));
    }

    /// <summary>
    /// Fatia 4, Review Focus 4: o documento já Confirmado com nota no SAP continua acompanhado mesmo que o parceiro mude
    /// depois para um grupo de produtor rural na filial com contra-nota.
    /// </summary>
    [Fact]
    public async Task Confirmed_note_stays_tracked_after_the_partner_moves_to_a_rural_producer_group()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await SapRuralProducerNoteRuleTests.ConfigureAsync(s, partnerGroup: 112);
        var h = new Harness(s, rural: SapRuralProducerNoteRuleTests.Rule(s));
        CancelInSap(s, DocEntry, CancelledOn);

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(CancelledText(CancelledOn.Date), saved.SapPendingReason);
    }

    /// <summary>Item 2: depois da volta a Pendente, confirmar de novo lança OUTRA nota — nunca adota a cancelada, sem tempo mínimo.</summary>
    [Fact]
    public async Task Cancelled_in_sap_then_confirmed_again_posts_a_new_note_and_never_adopts_the_cancelled_one()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        // O que um lançamento sem tentativa anterior consulta de esboço (o primeiro Confirmar).
        var draftStatesOfAPlainPosting = s.Sap.DraftStateLookups;
        CancelInSap(s, DocEntry, CancelledOn);
        await new Harness(s).SyncAsync();
        var draftStatesBefore = s.Sap.DraftStateLookups;

        s.ProgramNextPosting(131431, 139121, 5002);
        s.Db.Context.ChangeTracker.Clear();
        await s.ConfirmAsync();

        var again = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)139121, (int?)131431), (again.InvoiceStatus, again.SapDocEntry, again.SapDraftEntry));
        Assert.Null(again.SapPendingReason);
        Assert.Equal([DraftEntry, 131431], s.Sap.ConvertedDrafts);
        Assert.Equal(2, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.DeletedDrafts);
        // A sonda nem olhou o ciclo da nota cancelada (estava fechado): o mesmo que um lançamento sem tentativa anterior.
        Assert.Equal(draftStatesOfAPlainPosting, s.Sap.DraftStateLookups - draftStatesBefore);
        var creates = (await s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.CreateDraft).ToList();
        Assert.Equal(2, creates.Count);
        Assert.Equal(creates[1].Key, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
    }

    [Fact]
    public async Task Note_cancelled_in_sap_with_closed_fiscal_month_stays_confirmed_with_the_reason()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        await s.UpdateAsync(d => d.Items.Single().MovesFiscalInventory = true);
        s.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        CancelInSap(s, DocEntry, CancelledOn);
        var requestsBefore = (await s.RequestsAsync()).Count;

        await h.SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        var first = await s.LoadAsync();
        Assert.StartsWith(KeptPrefix(CancelledOn.Date), first.SapPendingReason);
        Assert.Contains("está fechado", first.SapPendingReason);
        Assert.NotNull(first.SapPendingAt);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);

        // Segunda rodada: o mesmo texto, sem regravar (a primeira detecção fica) e sem pedido novo.
        await h.SyncAsync();
        var second = await s.LoadAsync();
        Assert.Equal((first.SapPendingReason, first.SapPendingAt), (second.SapPendingReason, second.SapPendingAt));
        Assert.Equal(requestsBefore, (await s.RequestsAsync()).Count);
        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);

        // Mês reaberto: a rodada seguinte devolve o documento a Pendente.
        s.Db.Context.FiscalStockPeriods.RemoveRange(s.Db.Context.FiscalStockPeriods);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await h.SyncAsync();

        var third = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (third.InvoiceStatus, third.SapDocEntry));
        Assert.Equal(CancelledText(CancelledOn.Date), third.SapPendingReason);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
    }

    /// <summary>
    /// Review Focus 5 (inverso): o Estornar cancelou no SAP e a gravação do Siagro falhou (Task 8,
    /// <c>CancelNotSavedAsync</c>): documento Confirmado apontando a nota cancelada, o ciclo já fechado pelo
    /// <c>CancelInvoice</c> Succeeded — com o aviso gravado ou sem ele (a gravação do aviso também pode ter falhado).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reverse_done_in_sap_but_not_saved_in_siagro_is_healed(bool warningSaved)
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var createReference = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CreateDraft).Reference;
        var cancelKey = await s.Log.OpenAsync(s.Key, SapRequestOperation.CancelInvoice, createReference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(cancelKey, SapRequestStatus.Succeeded, docEntry: DocEntry, error: "falha na gravação");
        if (warningSaved)
            await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d,
                string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, DocNum), DateTime.Now));
        CancelInSap(s, DocEntry, updateDate: null);

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry, saved.SapDocNum));
        // Sem UpdateDate na nota: a data é a do dia da detecção.
        Assert.Equal(CancelledText(s.Clock.GetLocalNow().Date), saved.SapPendingReason);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        // O ciclo já estava fechado: nenhum pedido a mais.
        Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
    }

    [Fact]
    public async Task Reversal_row_is_never_the_note()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        // Uma linha de estorno ('C') com o mesmo número e série, outro DocEntry: não é a nota do documento.
        s.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = DocEntry + 50000, DocNum = DocNum + 50000, DocDate = new DateTime(2026, 11, 30),
            CardCode = PurchaseNfeTestSeed.Supplier, Canceled = "C", Serial = int.Parse(Number), SeriesStr = "007",
            Model = SapPurchaseInvoiceReader.NfeModel, DocTotal = 1500m, UpdateDate = CancelledOn,
        });
        await s.SapDb.SaveChangesAsync();
        var locksBefore = s.Lock.LockAttempts;

        await new Harness(s).SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        Assert.Null((await s.LoadAsync()).SapPendingReason);
        // Nota viva sem nada a corrigir: nem a trava é pedida.
        Assert.Equal(locksBefore, s.Lock.LockAttempts);
        Assert.DoesNotContain(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
    }

    [Fact]
    public async Task Live_note_is_left_alone_and_stale_warning_is_cleared()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d,
            string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum), DateTime.Now));
        s.Lock.NonReentrant = true;

        await h.SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Null(saved.SapPendingAt);
        Assert.Equal(0, s.Lock.LocksHeld);

        // O aviso que não é da sincronização (duas notas vivas) fica — enquanto a outra nota continua viva no SAP (BE-I3a:
        // antes a nota 5100 nem existia em OPCH; agora o aviso sairia sem ela).
        s.AddNote(139600, 5100);
        await s.SapDb.SaveChangesAsync();
        var twoNotes = string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, Number, Series, DocNum, 5100);
        await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d, twoNotes, DateTime.Now));
        await h.SyncAsync();
        Assert.Equal(twoNotes, (await s.LoadAsync()).SapPendingReason);
    }

    [Fact]
    public async Task Missing_note_gets_NoteNotFoundMessage()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        s.SapDb.SapPurchaseInvoices.Remove(s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry));
        await s.SapDb.SaveChangesAsync();

        await h.SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        var first = await s.LoadAsync();
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum), first.SapPendingReason);

        await h.SyncAsync();
        var second = await s.LoadAsync();
        Assert.Equal((first.SapPendingReason, first.SapPendingAt), (second.SapPendingReason, second.SapPendingAt));
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
    }

    [Fact]
    public async Task Missing_tax_is_read_again_and_its_warning_cleared()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsValue) = (null, null, null, 0m);
            PurchaseInvoiceSapTracking.SetPending(d, SapPurchaseInvoicePostService.TaxReadFailedMessage, DateTime.Now);
        });

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        var line = saved.Items.Single();
        Assert.Equal(("1102-F01", "1102", "00", 180m), (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsValue));
    }

    // ---------- nota adotada do fiscal (GAC-1226 A2): linhas sem produto e sem código de imposto ----------

    /// <summary>
    /// Documento adotado (<c>SapAdopted</c>) de uma nota com a linha do produto e uma linha sem produto (frete/serviço), que o
    /// documento não tem.
    /// </summary>
    private static async Task<PurchaseInvoiceSapScenario> AdoptedWithItemlessLineAsync(string? sapTaxCode = "1102-F01",
        bool itemlessFirst = false)
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var product = s.SapDb.SapPurchaseInvoiceLines.Single(l => l.DocEntry == DocEntry);
        if (itemlessFirst)
        {
            // Produto na LineNum 1: a posição não casa, o conteúdo sim.
            var taxes = s.SapDb.SapPurchaseInvoiceLineTaxes.Where(t => t.DocEntry == DocEntry).ToList();
            s.SapDb.RemoveRange(taxes);
            s.SapDb.Remove(product);
            await s.SapDb.SaveChangesAsync();
            s.AddLine(DocEntry, 0, null!, 100m, 0m);
            s.AddLine(DocEntry, 1, "TRIGO", 1500m);
        }
        else
        {
            product.TaxCode = sapTaxCode;
            s.AddLine(DocEntry, 1, null!, 100m, 0m);
        }

        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d => d.SapAdopted = true);
        return s;
    }

    [Fact]
    public async Task Sync_follows_adopted_note_cancelled_in_sap()
    {
        var s = await PurchaseInvoicesReverseSapTests.AdoptedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        s.Lock.NonReentrant = true;
        var before = SapCalls(s);

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, false, CancelledText(CancelledOn.Date)),
            (saved.InvoiceStatus, saved.SapAdopted, saved.SapPendingReason));
        Assert.Equal(((int?)null, (int?)null, (int?)null), (saved.SapDocEntry, saved.SapDocNum, saved.SapDraftEntry));
        var line = saved.Items.Single();
        Assert.Equal(((string?)null, (string?)null, 0m), (line.SapTaxCode, line.Cfop, line.IcmsValue));
        Assert.Equal(before, SapCalls(s));
        // O Siagro não lançou a nota: não há ciclo a fechar.
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adopted_note_with_itemless_line_has_its_tax_warning_cleared(bool itemlessFirst)
    {
        var s = await AdoptedWithItemlessLineAsync(itemlessFirst: itemlessFirst);
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsValue) = (null, null, null, 0m);
            PurchaseInvoiceSapTracking.SetPending(d, SapPurchaseInvoicePostService.TaxReadFailedMessage, DateTime.Now);
        });

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        var line = saved.Items.Single();
        Assert.Equal(("1102-F01", "1102", "00", 180m), (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsValue));
    }

    [Fact]
    public async Task Clean_adopted_note_without_tax_code_gets_no_warning_and_no_lock()
    {
        var s = await AdoptedWithItemlessLineAsync(sapTaxCode: null);
        await s.UpdateAsync(d => d.Items.Single().SapTaxCode = null);
        var h = new Harness(s);
        var locks = s.Lock.LockAttempts;

        await h.SyncAsync();
        await h.SyncAsync();

        Assert.Null((await s.LoadAsync()).SapPendingReason);
        Assert.Equal(locks, s.Lock.LockAttempts);
    }

    [Fact]
    public async Task Adopted_note_without_tax_code_stays_clean_after_the_two_notes_warning_leaves()
    {
        var s = await AdoptedWithItemlessLineAsync(sapTaxCode: null);
        await s.UpdateAsync(d =>
        {
            d.Items.Single().SapTaxCode = null;
            PurchaseInvoiceSapTracking.SetPending(d, TwoLiveNotes(5500), DateTime.Now); // a 5500 já não existe no SAP
        });
        var h = new Harness(s);

        await h.SyncAsync();
        Assert.Null((await s.LoadAsync()).SapPendingReason);

        var locks = s.Lock.LockAttempts;
        await h.SyncAsync();
        Assert.Null((await s.LoadAsync()).SapPendingReason);
        Assert.Equal(locks, s.Lock.LockAttempts);
    }

    /// <summary>
    /// GAC-1226 parte B: a rodada não tira o aviso da remessa sem NF mãe e, saindo o aviso que o cobria, ele aparece.
    /// </summary>
    [Theory]
    [InlineData(null, false, true, null)] // nota sem nada a corrigir: a rodada nem relê o documento
    [InlineData(PurchaseFutureDeliveryRules.MissingMotherWarning, false, true, PurchaseFutureDeliveryRules.MissingMotherWarning)]
    [InlineData(SapPurchaseInvoicePostService.TaxReadFailedMessage, false, true, PurchaseFutureDeliveryRules.MissingMotherWarning)]
    [InlineData(SapPurchaseInvoicePostService.TaxReadFailedMessage, true, true, null)]
    // Cobertura de compra desligada: a entrega futura não existe na tela, e o aviso não teria como ser atendido.
    [InlineData(SapPurchaseInvoicePostService.TaxReadFailedMessage, false, false, null)]
    public async Task Adopted_remittance_without_mother_keeps_its_warning(string? warning, bool hasMother, bool coverageOn,
        string? expected)
    {
        var s = await AdoptedWithItemlessLineAsync();
        var settings = await s.Db.Context.Set<SapIntegrationSettings>().FirstOrDefaultAsync(x => x.Key == 1);
        if (settings is null)
            s.Db.Context.Add(settings = new SapIntegrationSettings { Key = 1 });
        (settings.FiscalCoverageEnabled, settings.PurchaseCoverageEnabled, settings.PurchaseCoverageStartDate) =
            (true, coverageOn, new DateTime(2026, 1, 1));
        await s.Db.SaveChangesAsync();
        await s.UpdateAsync(d =>
        {
            d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
            d.PurchaseInvoiceOriginKey = hasMother ? Guid.NewGuid() : null;
            d.SapPendingReason = warning;
        });

        await new Harness(s).SyncAsync();

        Assert.Equal(expected, (await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>GAC-1226 parte B: saindo o aviso que o cobria, o da NF mãe cancelada no SAP aparece; com ela confirmada, não.</summary>
    [Theory]
    [InlineData(InvoiceStatus.Pending, true, "A NF mãe desta remessa foi cancelada.")]
    [InlineData(InvoiceStatus.Pending, false, "A NF mãe desta remessa foi cancelada.")]
    [InlineData(InvoiceStatus.Confirmed, true, null)]
    public async Task Remittance_of_a_cancelled_mother_gets_its_warning_when_another_leaves(InvoiceStatus motherStatus, bool adopted,
        string? expected)
    {
        var s = await AdoptedWithItemlessLineAsync();
        var settings = await s.Db.Context.Set<SapIntegrationSettings>().FirstOrDefaultAsync(x => x.Key == 1);
        if (settings is null)
            s.Db.Context.Add(settings = new SapIntegrationSettings { Key = 1 });
        (settings.FiscalCoverageEnabled, settings.PurchaseCoverageEnabled, settings.PurchaseCoverageStartDate) =
            (true, true, new DateTime(2026, 1, 1));
        var mother = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F0001", InvoiceNumber = "DE000900", InvoiceStatus = motherStatus,
            FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother,
        };
        s.Db.Context.PurchaseInvoices.Add(mother);
        await s.Db.SaveChangesAsync();
        await s.UpdateAsync(d =>
        {
            d.SapAdopted = adopted;
            d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
            d.PurchaseInvoiceOriginKey = mother.Key;
            d.SapPendingReason = SapPurchaseInvoicePostService.TaxReadFailedMessage;
        });

        await new Harness(s).SyncAsync();

        Assert.Equal(expected, (await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>O aviso de nota não achada pode ter coberto o do imposto: quando ele sai, o imposto que falta é relido.</summary>
    [Fact]
    public async Task Adopted_note_reads_the_missing_tax_when_the_not_found_warning_leaves()
    {
        var s = await AdoptedWithItemlessLineAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop) = (null, null);
            PurchaseInvoiceSapTracking.SetPending(d,
                string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum), DateTime.Now);
        });

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(("1102-F01", "1102"), (saved.Items.Single().SapTaxCode, saved.Items.Single().Cfop));
    }

    /// <summary>
    /// O aviso saiu e o banco do SAP caiu na releitura: sem o aviso do imposto, o documento adotado nunca mais seria relido.
    /// </summary>
    [Fact]
    public async Task Adopted_note_whose_reread_fails_keeps_a_warning_until_the_tax_is_read()
    {
        var s = await AdoptedWithItemlessLineAsync();
        await s.UpdateAsync(d =>
        {
            d.Items.Single().SapTaxCode = null;
            PurchaseInvoiceSapTracking.SetPending(d,
                string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum), DateTime.Now);
        });
        var h = new Harness(s);

        await h.Service(reader: new TaxTimeoutReader(s.SapDb)).SyncAllAsync(CancellationToken.None);
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, (await s.LoadAsync()).SapPendingReason);

        await h.SyncAsync();
        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal("1102-F01", saved.Items.Single().SapTaxCode);
    }

    private sealed class TaxTimeoutReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(int docEntry,
            CancellationToken ct = default) => throw new TimeoutException("SAP lento");
    }

    /// <summary>O documento lançado pelo Siagro continua como sempre: sem código de imposto, é relido mesmo sem aviso.</summary>
    [Fact]
    public async Task Note_posted_by_siagro_without_tax_code_is_still_read_again_without_a_warning()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d => (d.Items.Single().SapTaxCode, d.Items.Single().Cfop) = (null, null));

        await new Harness(s).SyncAsync();

        var line = (await s.LoadAsync()).Items.Single();
        Assert.Equal(("1102-F01", "1102"), (line.SapTaxCode, line.Cfop));
    }

    // ---------- B: Pendente com nota viva de uma tentativa anterior ----------

    [Fact]
    public async Task Pending_document_with_live_note_is_confirmed_by_adoption()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        s.Lock.NonReentrant = true;

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry, (int?)DraftEntry, (int?)DocNum),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.SapDraftEntry, saved.SapDocNum));
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.ApprovedBy);
        Assert.Null(saved.SapPendingReason);
        Assert.Equal("1102-F01", saved.Items.Single().SapTaxCode);
        // Adoção: nada criado nem efetivado.
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(0, s.Sap.CreateAttempts);
        var conversion = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
    }

    /// <summary>
    /// GAC-1226 parte B: a nota da remessa já está viva no SAP, então a rodada (<c>adoptOnly</c>) a adota mesmo sem a NF
    /// mãe. O Confirmar do usuário no mesmo documento é recusado, sem nenhum pedido ao SAP.
    /// </summary>
    [Fact]
    public async Task Remittance_without_mother_is_adopted_by_the_round_but_not_confirmed_by_the_user()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        await EnablePurchaseCoverageAsync(s);
        await s.UpdateAsync(d => d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance);
        var h = new Harness(s, rural: new PurchaseFutureDelivery.PurchaseFutureDeliverySeed.FakeRuralProducerRule(false));

        using (var scope = h.Provider.CreateScope())
            Assert.Equal(PurchaseFutureDeliveryRules.MotherRequiredMessage, (await Assert.ThrowsAsync<DefaultException>(() =>
                scope.ServiceProvider.GetRequiredService<PurchaseInvoicesConfirmService>().ExecuteAsync(s.Key, "tester"))).Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry, PurchaseFutureDeliveryRole.Remittance, (Guid?)null),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    /// <summary>Regra do produtor rural que não leu o grupo do parceiro no SAP (fatia 4): a recusa de leitura de sempre.</summary>
    private sealed class UnreadableRuralRule(PurchaseInvoiceSapScenario s) : SapRuralProducerNoteRule(s.Counting,
        TaxTestServices.IssuanceGate(s.Db, s.Erp), new SapPurchaseInvoiceReader(s.SapDb),
        NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) =>
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
    }

    /// <summary>
    /// Fatia 4 (P4): no ramo B, a recusa de leitura do SAP da regra do produtor rural (no <c>PostsOnConfirmAsync</c>) pula o
    /// documento com um alerta — não é a falha genérica "Falha ao procurar a nota..." — e nada muda nele.
    /// </summary>
    [Fact]
    public async Task Pending_document_whose_rural_rule_cannot_read_sap_is_skipped_with_a_warning()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var logger = new TestLogger<SapPurchaseInvoiceSyncService>();

        await new Harness(s, rural: new UnreadableRuralRule(s)).Service(logger: logger).SyncAllAsync(CancellationToken.None);

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, (string?)null),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.SapPendingReason));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                                             && e.Message.Contains(SapSalesInvoiceDraftService.SapReadFailedMessage));
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Pending_document_with_live_note_and_refused_confirm_gets_a_visible_warning()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        // A nota do SAP tem a chave original; o documento foi editado depois para a chave de outro fornecedor.
        var originalKey = (await s.LoadAsync()).ChaveNFe;
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry).AccessKey = originalKey;
        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d => d.ChaveNFe = SapPurchaseInvoiceTestData.Key("39053344705", Series, Number));
        var requestsBefore = (await s.RequestsAsync()).Count;

        await h.SyncAsync();

        var first = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (first.InvoiceStatus, first.SapDocEntry));
        Assert.StartsWith(
            $"Há uma nota de entrada lançada no SAP para este documento (nota {DocNum}), mas a confirmação não foi concluída: ",
            first.SapPendingReason);
        Assert.Contains($"A nota de entrada {DocNum} já lançada no SAP", first.SapPendingReason);
        Assert.NotNull(first.SapPendingAt);
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(0, s.Sap.CreateAttempts);

        // Tentado de novo na rodada seguinte, sem encher o registro de pedidos e sem regravar o aviso.
        await h.SyncAsync();
        var second = await s.LoadAsync();
        Assert.Equal((first.SapPendingReason, first.SapPendingAt), (second.SapPendingReason, second.SapPendingAt));
        Assert.Equal(requestsBefore, (await s.RequestsAsync()).Count);
    }

    /// <summary>Review Focus 1: o pedido incerto recente (menos que o tempo mínimo) não é da rodada; passado o tempo, é.</summary>
    [Fact]
    public async Task Recent_uncertain_request_is_not_handled_by_the_round()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(2));

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(0, s.Lock.LockAttempts);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        Assert.Equal(0, h.Reader.Reads);

        ((ManualTimeProvider)s.Clock).Advance(TimeSpan.FromMinutes(10));
        await h.SyncAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync()).InvoiceStatus);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Pending_without_a_live_note_is_left_to_the_orphan_cleaner_and_a_stale_warning_cleared()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        // A nota foi cancelada no SAP (o que o aviso pedia): não há o que adotar.
        CancelInSap(s, DocEntry, CancelledOn);
        await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d,
            string.Format(SapPurchaseInvoiceSyncService.LiveNoteNotConfirmedMessage, DocNum, "motivo."), DateTime.Now));

        var h = new Harness(s);
        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (string?)null), (saved.InvoiceStatus, saved.SapPendingReason));
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Sap.CreateAttempts);

        // Sem aviso a tirar, a rodada seguinte não pede nem a trava.
        var locks = s.Lock.LockAttempts;
        await h.SyncAsync();
        Assert.Equal(locks, s.Lock.LockAttempts);
    }

    // ---------- trava, alcance e falhas ----------

    [Fact]
    public async Task Document_locked_by_a_confirm_is_skipped_this_round()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        CancelInSap(s, DocEntry, CancelledOn);
        var requestsBefore = (await s.RequestsAsync()).Count;
        s.Lock.EmissionBusy = true;

        await h.SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        Assert.Null((await s.LoadAsync()).SapPendingReason);
        Assert.Equal(requestsBefore, (await s.RequestsAsync()).Count);

        s.Lock.EmissionBusy = false;
        await h.SyncAsync();

        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task Document_confirmed_before_tracking_is_never_read()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await s.UpdateAsync(d => d.InvoiceStatus = InvoiceStatus.Confirmed);

        await h.SyncAsync();

        Assert.Equal(0, h.Reader.Reads);
        Assert.Equal(0, s.Lock.LockAttempts);
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (string?)null), (saved.InvoiceStatus, saved.SapPendingReason));
    }

    [Fact]
    public async Task One_failing_document_does_not_stop_the_others()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var other = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000124", IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Confirmed, TaxDocumentNumber = "992200",
            TaxDocumentSeries = Series, ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, "992200"),
            IssueDate = new DateTime(2026, 11, 28), PostingDate = new DateTime(2026, 11, 30), SapDocEntry = 139300,
            SapDocNum = 5300,
        };
        other.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", ItemName = "TRIGO EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 10m,
            UnitPrice = 1.5m, UsageCode = s.PurchaseUsage, SapTaxCode = "1102-F01",
        });
        s.Db.Context.PurchaseInvoices.Add(other);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        s.AddNote(139300, 5300, number: 992200);
        await s.SapDb.SaveChangesAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        CancelInSap(s, 139300, CancelledOn);
        var h = new Harness(s);

        // O primeiro documento (menor DocEntry) estoura ao abrir o escopo; o segundo segue.
        await h.Service(new FlakyScopeFactory(h.Provider.GetRequiredService<IServiceScopeFactory>()))
            .SyncAllAsync(CancellationToken.None);

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        s.Db.Context.ChangeTracker.Clear();
        var second = await s.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == other.Key);
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (second.InvoiceStatus, second.SapDocEntry));

        // A rodada seguinte cura o primeiro.
        await h.SyncAsync();
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task Sap_database_down_skips_the_confirmed_documents_without_failing_the_round()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        CancelInSap(s, DocEntry, CancelledOn);
        h.Reader.FailWith = new TimeoutException("SAP lento");

        await h.SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        Assert.Null((await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>Item 4: o aviso sai quando a situação se resolve — aqui, o documento Pendente é cancelado.</summary>
    [Fact]
    public async Task Cancelling_the_pending_document_clears_the_sap_warning()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        await new Harness(s).SyncAsync();
        Assert.NotNull((await s.LoadAsync()).SapPendingReason);

        s.Db.Context.ChangeTracker.Clear();
        await s.CancelAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Null(saved.SapPendingReason);
        Assert.Null(saved.SapPendingAt);
    }

    // ---------- "Atualizar situação" ----------

    [Fact]
    public async Task Refresh_of_a_note_cancelled_in_sap_returns_pending_with_the_warning()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        s.Lock.NonReentrant = true;

        var dto = await new Harness(s).Service().RefreshOneAsync(s.Key);

        Assert.Equal(new SiagroB1.Domain.Dtos.Sap.PurchaseInvoiceSapStatusDto("Pending", null, null,
            CancelledText(CancelledOn.Date)), dto);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Refresh_of_a_document_not_posted_by_siagro_is_refused()
    {
        var s = await PendingAsync();
        var h = new Harness(s);

        // Pendente sem ciclo aberto.
        var pending = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(s.Key));
        Assert.Equal(SapPurchaseInvoiceSyncService.NotPostedBySiagroMessage, pending.Message);

        // Confirmado antes de a filial ser ligada (sem nota no SAP).
        await s.UpdateAsync(d => d.InvoiceStatus = InvoiceStatus.Confirmed);
        var confirmed = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(s.Key));
        Assert.Equal(SapPurchaseInvoiceSyncService.NotPostedBySiagroMessage, confirmed.Message);

        // Documento que não é do tipo acompanhado (CT-e), mesmo apontando uma nota.
        await s.UpdateAsync(d => (d.TaxDocumentKind, d.SapDocEntry) = (TaxDocumentKind.Cte, DocEntry));
        var cte = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(s.Key));
        Assert.Equal(SapPurchaseInvoiceSyncService.NotPostedBySiagroMessage, cte.Message);
        Assert.Equal(0, h.Reader.Reads);
    }

    [Fact]
    public async Task Refresh_while_the_company_sync_runs_is_refused_with_the_busy_message()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        await using var running = await h.CompanyLock.TryAcquireAsync("0001");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(s.Key));

        Assert.Equal(SapInvoiceSyncService.BusyMessage, e.Message);
    }

    [Fact]
    public async Task Refresh_with_the_document_locked_is_refused_with_the_document_busy_message()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        s.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => new Harness(s).Service().RefreshOneAsync(s.Key));

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
    }

    [Fact]
    public async Task Refresh_with_the_sap_database_down_says_so()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        h.Reader.FailWith = new TimeoutException("SAP lento");

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(s.Key));

        Assert.Equal(SapInvoiceSyncService.SapUnavailableMessage, e.Message);
    }

    [Fact]
    public async Task Refresh_reads_the_missing_tax_again()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop) = (null, null);
            PurchaseInvoiceSapTracking.SetPending(d, SapPurchaseInvoicePostService.TaxReadFailedMessage, DateTime.Now);
        });

        var dto = await new Harness(s).Service().RefreshOneAsync(s.Key);

        Assert.Equal(new SiagroB1.Domain.Dtos.Sap.PurchaseInvoiceSapStatusDto("Confirmed", DocEntry, DocNum, null), dto);
        Assert.Equal(("1102-F01", "1102"), ((await s.LoadAsync()).Items.Single().SapTaxCode, (await s.LoadAsync()).Items.Single().Cfop));
    }

    [Fact]
    public async Task Refresh_adopts_the_live_note_of_a_pending_document()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        s.Lock.NonReentrant = true;

        var dto = await new Harness(s).Service().RefreshOneAsync(s.Key);

        Assert.Equal(new SiagroB1.Domain.Dtos.Sap.PurchaseInvoiceSapStatusDto("Confirmed", DocEntry, DocNum, null), dto);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    // ---------- rodada de correção 1 ----------

    /// <summary>Trava livre que, na primeira vez que é tomada, roda antes o que outra operação fez nesse instante.</summary>
    private sealed class LockThatRunsOnceFirst(Func<Task> once)
        : SiagroB1.Application.Services.Nfe.NfeNumberReservationService(null!, null!)
    {
        private bool _ran;

        public override async Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            if (!_ran)
            {
                _ran = true;
                await once();
            }

            return new Release();
        }

        private sealed class Release : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static (int Creates, int Converts, int Deletes) Postings(PurchaseInvoiceSapScenario s) =>
        (s.Sap.CreateAttempts, s.Sap.ConvertedDrafts.Count, s.Sap.DeletedDrafts.Count);

    /// <summary>K1: a nota é cancelada no SAP entre a leitura da sincronização e o Confirmar — só adoção, nada lançado.</summary>
    [Fact]
    public async Task K1_sync_never_posts_when_the_note_is_cancelled_between_its_read_and_the_confirm()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        h.Reader.AfterFindByDocEntry = note =>
        {
            if (note is not { DocEntry: DocEntry, IsLive: true })
                return;
            s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry).Canceled = "Y";
            s.SapDb.SaveChanges();
        };
        var requestsBefore = (await s.RequestsAsync()).Count;

        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        // A nota já não está viva: nenhum aviso de "nota viva" (o aviso seria falso).
        Assert.Null(saved.SapPendingReason);
        Assert.Equal((0, 0, 0), Postings(s));
        Assert.Equal(requestsBefore, (await s.RequestsAsync()).Count);
    }

    /// <summary>K1: a nota só é achável pelo DocEntry do pedido (sem draftKey, sem referência): a sonda do Confirmar não a acha e nada é lançado.</summary>
    [Fact]
    public async Task K1_sync_never_posts_when_the_confirm_probe_does_not_find_the_note_the_sync_found()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20), draftKey: null);
        var requestsBefore = (await s.RequestsAsync()).Count;

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.StartsWith(
            $"Há uma nota de entrada lançada no SAP para este documento (nota {DocNum}), mas a confirmação não foi concluída: ",
            saved.SapPendingReason);
        Assert.Contains(SapPurchaseInvoicePostService.AdoptOnlyNoLiveNoteMessage, saved.SapPendingReason);
        Assert.Equal((0, 0, 0), Postings(s));
        Assert.Equal(requestsBefore, (await s.RequestsAsync()).Count);
    }

    /// <summary>K1: o modo só adoção do Confirmar recusa sem tentativa anterior, antes de qualquer pedido ou transação.</summary>
    [Fact]
    public async Task K1_adopt_only_confirm_without_a_previous_attempt_refuses_before_any_sap_write()
    {
        var s = await PendingAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(),
                confirmDb: s.Counting).ExecuteAsync(s.Key, SapInvoiceSyncService.SyncUser, adoptOnly: true));

        Assert.Equal(SapPurchaseInvoicePostService.AdoptOnlyNoLiveNoteMessage, e.Message);
        Assert.Equal((0, 0, 0), Postings(s));
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal(0, s.Counting.Begins);
        await s.AssertNothingPostedInSiagroAsync();
    }

    /// <summary>K1: a guarda também está no PostAsync (a nota pode sumir depois do EnsureCanPostAsync).</summary>
    [Fact]
    public async Task K1_adopt_only_post_without_a_live_note_refuses_before_opening_any_request()
    {
        var s = await PendingAsync();
        var document = await s.LoadAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service().PostAsync(document, document.Items.ToList(), SapInvoiceSyncService.SyncUser, adoptOnly: true));

        Assert.Equal(SapPurchaseInvoicePostService.AdoptOnlyNoLiveNoteMessage, e.Message);
        Assert.Equal((0, 0, 0), Postings(s));
        Assert.Empty(await s.RequestsAsync());
    }

    /// <summary>K2: o ciclo é lido ANTES do estorno; um ciclo novo aberto nesse meio tempo não é fechado com a nota velha.</summary>
    [Fact]
    public async Task K2_cycle_opened_during_the_reversal_is_not_closed_by_the_sync()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var oldReference = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CreateDraft).Reference;
        CancelInSap(s, DocEntry, CancelledOn);
        var newCreate = Guid.Empty;
        var hook = new LockThatRunsOnceFirst(async () => newCreate = await s.Log.OpenAsync(s.Key,
            SapRequestOperation.CreateDraft, "FEDCBA987654", "tester", SapRequestDocumentType.PurchaseInvoice));

        await new Harness(s, hook).SyncAsync();

        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        var cancel = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
        Assert.Equal((oldReference, (int?)DocEntry), (cancel.Reference, cancel.SapDocEntry));
        Assert.Equal(newCreate, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
    }

    /// <summary>
    /// BE-I1: a rodada leu o documento Confirmado na nota N1 (cancelada no SAP); antes de chegar nele o usuário estornou e
    /// confirmou de novo (nota N2, viva). O estorno da rodada não pode pegar N2: o documento continua Confirmado em N2 e o
    /// ciclo de N2 continua aberto.
    /// </summary>
    [Fact]
    public async Task BE_I1_sync_never_reverses_a_document_that_now_points_to_another_note()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        var hook = new LockThatRunsOnceFirst(async () =>
        {
            s.Db.Context.ChangeTracker.Clear();
            await s.ReverseAsync();
            s.ProgramNextPosting(131431, 139121, 5002);
            s.Db.Context.ChangeTracker.Clear();
            await s.ConfirmAsync();
            s.Db.Context.ChangeTracker.Clear();
        });

        await new Harness(s, hook).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)139121, (int?)5002), (saved.InvoiceStatus, saved.SapDocEntry, saved.SapDocNum));
        Assert.Null(saved.SapPendingReason);
        Assert.Equal("1102", saved.Items.Single().Cfop);
        // O ciclo de N2 continua aberto e nenhum CancelInvoice da sincronização foi gravado.
        var requests = await s.RequestsAsync();
        Assert.DoesNotContain(requests, r => r.Operation == SapRequestOperation.CancelInvoice
                                             && r.CreatedBy == SapInvoiceSyncService.SyncUser);
        var open = await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice);
        Assert.Equal(131431, open?.SapDraftEntry);
    }

    /// <summary>K4: a linha de OPCH com o DocEntry do documento é de OUTRO fornecedor: não é a nota dele.</summary>
    [Fact]
    public async Task K4_note_of_another_supplier_is_treated_as_not_found_and_never_reversed()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var note = s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry);
        (note.CardCode, note.Canceled, note.UpdateDate) = ("F-OUTRO", "Y", CancelledOn);
        await s.SapDb.SaveChangesAsync();

        await new Harness(s).SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum),
            (await s.LoadAsync()).SapPendingReason);
        Assert.DoesNotContain(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
    }

    /// <summary>K4: a linha de estorno ('C') no DocEntry do documento também não é a nota dele.</summary>
    [Fact]
    public async Task K4_reversal_row_on_the_document_doc_entry_is_treated_as_not_found()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry).Canceled = "C";
        await s.SapDb.SaveChangesAsync();

        await new Harness(s).SyncAsync();

        await PurchaseInvoicesReverseSapTests.AssertStillConfirmedAsync(s);
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, DocNum),
            (await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>K5: Pendente com nota viva e a filial desligada depois: aviso visível, nada confirmado nem lançado.</summary>
    [Fact]
    public async Task K5_pending_with_live_note_and_branch_switched_off_gets_a_visible_warning()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var branch = await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.SapWarehouseCode = "";
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await h.SyncAsync();

        var first = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (first.InvoiceStatus, first.SapDocEntry));
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.BranchOffWithLiveNoteMessage, DocNum), first.SapPendingReason);
        Assert.Equal((0, 0, 0), Postings(s));

        await h.SyncAsync();
        var second = await s.LoadAsync();
        Assert.Equal((first.SapPendingReason, first.SapPendingAt), (second.SapPendingReason, second.SapPendingAt));
    }

    /// <summary>K6: o aviso "não localizada" já gravado não pede a trava de novo a cada rodada.</summary>
    [Fact]
    public async Task K6_repeated_note_not_found_takes_no_lock()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        s.SapDb.SapPurchaseInvoices.Remove(s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry));
        await s.SapDb.SaveChangesAsync();
        await h.SyncAsync();
        var locks = s.Lock.LockAttempts;

        await h.SyncAsync();

        Assert.Equal(locks, s.Lock.LockAttempts);
    }

    /// <summary>K6: "continua Confirmado" repetido só toma a trava do estorno tentado de novo, não a do aviso.</summary>
    [Fact]
    public async Task K6_repeated_kept_confirmed_takes_only_the_reversal_lock()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var h = new Harness(s);
        await s.UpdateAsync(d => d.Items.Single().MovesFiscalInventory = true);
        s.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        CancelInSap(s, DocEntry, CancelledOn);
        await h.SyncAsync();
        var locks = s.Lock.LockAttempts;

        await h.SyncAsync();

        Assert.Equal(locks + 1, s.Lock.LockAttempts);
        Assert.StartsWith(KeptPrefix(CancelledOn.Date), (await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>K6: a Service Layer fora do ar no ramo B para os demais candidatos daquela rodada.</summary>
    [Fact]
    public async Task K6_service_layer_down_stops_the_pending_branch_for_the_round()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var other = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000125", IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Pending, TaxDocumentNumber = "992300",
            TaxDocumentSeries = Series, ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, "992300"),
            IssueDate = new DateTime(2026, 11, 28), PostingDate = new DateTime(2026, 11, 30),
        };
        var at = DateTime.Now.AddMinutes(-20);
        s.Db.Context.PurchaseInvoices.Add(other);
        s.Db.Context.SapDocumentRequests.Add(new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = other.Key,
            Operation = SapRequestOperation.CreateDraft, Reference = "0123456789AB", Status = SapRequestStatus.Unknown,
            CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        s.Sap.FailFindPurchaseInvoiceWith = new HttpRequestException("sem rede");

        await new Harness(s).SyncAsync();

        // Uma tentativa só: a primeira falha de conectividade encerra o ramo B nesta rodada.
        Assert.Equal(1, s.Sap.PurchaseInvoiceLookups);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((0, 0, 0), Postings(s));
    }

    // ---------- rodada de acabamento (P6, P7) ----------

    private sealed class SapDatabaseDownException() : System.Data.Common.DbException("banco do SAP fora do ar");

    /// <summary>
    /// P6: o banco do SAP fora do ar no ramo B para os demais candidatos daquela rodada (um log só), como a Service Layer
    /// fora do ar (K6). Os dois candidatos têm nota registrada no pedido de efetivação: sem a parada, os dois leriam OPCH.
    /// </summary>
    [Fact]
    public async Task P6_sap_database_down_stops_the_pending_branch_for_the_round()
    {
        var s = await PendingAsync();
        var h = new Harness(s);
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var other = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000125", IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Pending, TaxDocumentNumber = "992300",
            TaxDocumentSeries = Series, ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, "992300"),
            IssueDate = new DateTime(2026, 11, 28), PostingDate = new DateTime(2026, 11, 30),
        };
        var at = DateTime.Now.AddMinutes(-20);
        s.Db.Context.PurchaseInvoices.Add(other);
        s.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = other.Key,
                Operation = SapRequestOperation.CreateDraft, Reference = "0123456789AB", Status = SapRequestStatus.Succeeded,
                SapDraftEntry = 131500, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = other.Key,
                Operation = SapRequestOperation.ConvertDraft, Reference = "0123456789AB", Status = SapRequestStatus.Unknown,
                SapDraftEntry = 131500, SapDocEntry = 139600, CreatedBy = "tester", CreatedAt = at.AddSeconds(1),
                UpdatedAt = at.AddSeconds(1),
            });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        h.Reader.FailWith = new SapDatabaseDownException();

        await h.SyncAsync();

        // Uma leitura só: a primeira falha do banco do SAP encerra o ramo B nesta rodada.
        Assert.Equal(1, h.Reader.Reads);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((0, 0, 0), Postings(s));
    }

    /// <summary>
    /// P7: o aviso "nota viva com a filial desligada" (K5) sai quando o usuário confirma o documento com a filial desligada
    /// (confirmação sem lançamento no SAP). Só os dois campos do aviso; nada mais do SAP muda.
    /// </summary>
    [Fact]
    public async Task P7_confirm_with_the_branch_switched_off_clears_the_live_note_warning()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var branch = await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.SapWarehouseCode = "";
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await new Harness(s).SyncAsync();
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.BranchOffWithLiveNoteMessage, DocNum),
            (await s.LoadAsync()).SapPendingReason);
        s.Db.Context.ChangeTracker.Clear();

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(((string?)null, (DateTime?)null), (saved.SapPendingReason, saved.SapPendingAt));
        Assert.Equal(((int?)null, (int?)null, (int?)null), (saved.SapDocEntry, saved.SapDocNum, saved.SapDraftEntry));
        Assert.Equal((0, 0, 0), Postings(s));
    }

    /// <summary>K7: no "Atualizar situação", a Service Layer fora do ar é "SAP indisponível".</summary>
    [Fact]
    public async Task K7_refresh_of_a_pending_document_with_the_service_layer_down_says_sap_unavailable()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        s.Sap.FailFindPurchaseInvoiceWith = new HttpRequestException("sem rede");

        var e = await Assert.ThrowsAsync<DefaultException>(() => new Harness(s).Service().RefreshOneAsync(s.Key));

        Assert.Equal(SapInvoiceSyncService.SapUnavailableMessage, e.Message);
    }

    /// <summary>K7: falha do próprio Siagro (aqui, o escopo de DI) não é disfarçada de "SAP indisponível", nos dois caminhos.</summary>
    [Fact]
    public async Task K7_refresh_does_not_disguise_a_siagro_failure_as_sap_unavailable()
    {
        var pending = await PendingAsync();
        await SeedPostedButNotSavedAsync(pending, TimeSpan.FromMinutes(20));
        var h = new Harness(pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Service(new FlakyScopeFactory(h.Provider.GetRequiredService<IServiceScopeFactory>())).RefreshOneAsync(pending.Key));

        var confirmed = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(confirmed, DocEntry, CancelledOn);
        var hc = new Harness(confirmed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            hc.Service(new FlakyScopeFactory(hc.Provider.GetRequiredService<IServiceScopeFactory>())).RefreshOneAsync(confirmed.Key));
    }

    // ---------- revisão final ----------

    private static string TwoLiveNotes(params int[] others) =>
        string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, Number, Series, DocNum, string.Join(", ", others));

    /// <summary>BE-I3(a): o aviso de duas notas vivas sai quando a outra nota é cancelada no SAP — e só então.</summary>
    [Fact]
    public async Task BE_I3_two_live_notes_warning_leaves_once_the_other_note_is_cancelled()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        s.AddNote(139500, 5500);
        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d, TwoLiveNotes(5500), DateTime.Now));
        var h = new Harness(s);

        await h.SyncAsync();
        Assert.Equal(TwoLiveNotes(5500), (await s.LoadAsync()).SapPendingReason);

        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == 139500).Canceled = "Y";
        await s.SapDb.SaveChangesAsync();
        await h.SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
    }

    /// <summary>
    /// BE-I3(b): o imposto não casou pela posição (linha removida e recriada no documento) — a releitura casa por item,
    /// quantidade e total, e o aviso sai.
    /// </summary>
    [Fact]
    public async Task BE_I3_tax_warning_leaves_when_the_lines_match_by_content_in_another_order()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        // A nota do SAP fica com o MILHO na linha 0 e o TRIGO na 1 (ordem diferente da do documento).
        var sapLines = s.SapDb.SapPurchaseInvoiceLines.Where(l => l.DocEntry == DocEntry).ToList();
        var sapTaxes = s.SapDb.SapPurchaseInvoiceLineTaxes.Where(t => t.DocEntry == DocEntry).ToList();
        s.SapDb.SapPurchaseInvoiceLines.RemoveRange(sapLines);
        s.SapDb.SapPurchaseInvoiceLineTaxes.RemoveRange(sapTaxes);
        await s.SapDb.SaveChangesAsync();
        s.AddLine(DocEntry, 0, "MILHO", 600m, quantity: 500m);
        s.AddLine(DocEntry, 1, "TRIGO", 1500m);
        await s.SapDb.SaveChangesAsync();
        // A linha nova entra pelo DbSet (Key preenchida pela navegação viraria UPDATE de linha inexistente).
        s.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = s.Key, ItemCode = "MILHO", ItemName = "MILHO EM GRAOS",
            UnitOfMeasureCode = "KG", Quantity = 500m, UnitPrice = 1.2m, UsageCode = s.PurchaseUsage,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await s.UpdateAsync(d =>
        {
            foreach (var line in d.Items)
                (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsValue) = (null, null, null, 0m);
            PurchaseInvoiceSapTracking.SetPending(d, SapPurchaseInvoicePostService.TaxReadFailedMessage, DateTime.Now);
        });

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(180m, saved.Items.Single(l => l.ItemCode == "TRIGO").IcmsValue);
        Assert.Equal(72m, saved.Items.Single(l => l.ItemCode == "MILHO").IcmsValue);
    }

    /// <summary>BE-M3: a rodada já achou a Service Layer fora — o ramo B (que adota pela Service Layer) nem tenta.</summary>
    [Fact]
    public async Task BE_M3_pending_branch_is_skipped_when_the_round_found_the_service_layer_down()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var h = new Harness(s);

        await h.Service().SyncAllAsync(CancellationToken.None, serviceLayerDown: true);

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, (string?)null), (saved.InvoiceStatus, saved.SapDocEntry, saved.SapPendingReason));
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        Assert.Equal(0, s.Sap.DraftStateLookups);
    }

    /// <summary>BE-M6: o imposto que continua sem casar não enche o log a cada rodada (Debug, não Information).</summary>
    [Fact]
    public async Task BE_M6_tax_that_still_does_not_match_logs_only_at_debug_level()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            line.ItemCode = "MILHO"; // não casa com a linha do SAP (TRIGO) nem pela posição nem pelo conteúdo
            (line.SapTaxCode, line.Cfop) = (null, null);
            PurchaseInvoiceSapTracking.SetPending(d, SapPurchaseInvoicePostService.TaxReadFailedMessage, DateTime.Now);
        });
        var logger = new TestLogger<SapPurchaseInvoiceSyncService>();

        await new Harness(s).Service(logger: logger).SyncAllAsync(CancellationToken.None);

        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, (await s.LoadAsync()).SapPendingReason);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Information);
    }

    /// <summary>
    /// BE-M5: só a recusa da própria trava conta como "ocupado"; uma recusa qualquer com o mesmo texto não é tomada como
    /// trava ocupada.
    /// </summary>
    [Fact]
    public void BE_M5_busy_is_recognised_by_its_mark_not_by_its_text()
    {
        Assert.False(SapPurchaseInvoicePostService.IsBusy(new DefaultException(SapPurchaseInvoicePostService.BusyMessage)));
        Assert.True(SapPurchaseInvoicePostService.IsBusy(SapPurchaseInvoicePostService.BusyRefusal()));
        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, SapPurchaseInvoicePostService.BusyRefusal().Message);
    }

    [Fact]
    public async Task BE_M5_document_lock_refusal_carries_the_busy_mark()
    {
        var s = await PendingAsync();
        s.Lock.NonReentrant = true;
        await using var held = await s.Service().LockAsync(s.Key);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().LockAsync(s.Key));

        Assert.True(SapPurchaseInvoicePostService.IsBusy(e));
    }

    // ---------- revisão final: testes BE-T2 e BE-T5 ----------

    /// <summary>
    /// BE-T2: a gravação do Siagro falhou depois da efetivação E o registro de pedidos não conseguiu fechar a efetivação
    /// (ela fica como aberta, Pending, sem a nota). Mesmo assim: a rodada acha a nota viva pelo esboço do ciclo e o
    /// documento é confirmado por adoção — nunca uma segunda efetivação.
    /// </summary>
    [Fact]
    public async Task BE_T2_registry_that_failed_with_the_save_still_leads_to_adoption_by_the_round()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        // O que sobra quando o fechamento do pedido de efetivação também falha: Pending, sem nota e sem erro.
        var conversion = await s.Db.Context.SapDocumentRequests.SingleAsync(r => r.Operation == SapRequestOperation.ConvertDraft);
        (conversion.Status, conversion.SapDocEntry, conversion.LastError) = (SapRequestStatus.Pending, null, null);
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        Assert.Contains(s.Key, await SapPurchaseInvoiceSyncService.PendingCandidatesQuery(s.Db.Context,
            DateTime.Now.AddMinutes(1)).ToListAsync());

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(0, s.Sap.CreateAttempts);
    }

    /// <summary>BE-T5: mês fiscal fechado com a trava não reentrante — o motivo exato e nenhuma recusa por reentrada.</summary>
    [Fact]
    public async Task BE_T5_closed_fiscal_month_with_a_non_reentrant_lock_keeps_the_exact_reason()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        await s.UpdateAsync(d => d.Items.Single().MovesFiscalInventory = true);
        s.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        CancelInSap(s, DocEntry, CancelledOn);
        s.Lock.NonReentrant = true;

        await new Harness(s).SyncAsync();

        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SapPurchaseInvoiceSyncService.CancelledButKeptMessage,
                CancelledOn.Date,
                "O estoque fiscal de 11/2026 da filial 01 está fechado. Use uma data de entrada no estoque a partir de 01/12/2026 ou peça a reabertura do mês."),
            (await s.LoadAsync()).SapPendingReason);
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
    }

    /// <summary>BE-T5: Confirmar recusado no ramo B com a trava não reentrante — o motivo exato e nenhuma recusa por reentrada.</summary>
    [Fact]
    public async Task BE_T5_refused_adoption_with_a_non_reentrant_lock_keeps_the_exact_reason()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        await s.UpdateAsync(d => d.Items.Single().Quantity = 999m);
        s.Lock.NonReentrant = true;

        await new Harness(s).SyncAsync();

        var mismatch = string.Format(SapPurchaseInvoicePostService.NoteMismatchMessage, DocNum, 992115, "007", 1500m);
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.LiveNoteNotConfirmedMessage, DocNum, mismatch),
            (await s.LoadAsync()).SapPendingReason);
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
    }

    /// <summary>BE-T5: filial desligada (K5) com a trava não reentrante — o motivo exato e nenhuma recusa por reentrada.</summary>
    [Fact]
    public async Task BE_T5_branch_switched_off_with_a_non_reentrant_lock_keeps_the_exact_reason()
    {
        var s = await PendingAsync();
        await SeedPostedButNotSavedAsync(s, TimeSpan.FromMinutes(20));
        var branch = await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.SapWarehouseCode = "";
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        s.Lock.NonReentrant = true;

        await new Harness(s).SyncAsync();

        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.BranchOffWithLiveNoteMessage, DocNum),
            (await s.LoadAsync()).SapPendingReason);
        Assert.Equal((0, 0), (s.Lock.ReentrantRefusals, s.Lock.LocksHeld));
    }

    /// <summary>BE-M1 (textos literais): o aviso da nota cancelada no SAP, como o usuário o lê.</summary>
    [Fact]
    public async Task Literal_text_of_the_note_cancelled_in_sap_warning()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);

        await new Harness(s).SyncAsync();

        Assert.Equal("A nota de entrada foi cancelada no SAP em 29/11/2026: confira e confirme de novo, ou cancele o documento.",
            (await s.LoadAsync()).SapPendingReason);
    }

    // ---------- rodada residual: RR5 e RR9 ----------

    /// <summary>
    /// RR5: o aviso de duas notas tinha sobrescrito o do imposto. Cancelada a outra nota, o aviso de duas notas sai e o
    /// imposto que falta é relido; sem casar, o aviso do imposto volta.
    /// </summary>
    [Fact]
    public async Task RR5_tax_warning_comes_back_when_the_two_notes_warning_leaves_and_the_tax_still_does_not_match()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        s.AddNote(139500, 5500);
        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            line.ItemCode = "MILHO"; // não casa com a linha do SAP (TRIGO)
            (line.SapTaxCode, line.Cfop) = (null, null);
            PurchaseInvoiceSapTracking.SetPending(d, TwoLiveNotes(5500), DateTime.Now);
        });
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == 139500).Canceled = "Y";
        await s.SapDb.SaveChangesAsync();

        await new Harness(s).SyncAsync();

        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, (await s.LoadAsync()).SapPendingReason);
    }

    [Fact]
    public async Task RR5_tax_is_read_again_when_the_two_notes_warning_leaves()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        s.AddNote(139500, 5500);
        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop, line.IcmsValue) = (null, null, 0m);
            PurchaseInvoiceSapTracking.SetPending(d, TwoLiveNotes(5500), DateTime.Now);
        });
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == 139500).Canceled = "Y";
        await s.SapDb.SaveChangesAsync();

        await new Harness(s).SyncAsync();

        var saved = await s.LoadAsync();
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(("1102-F01", 180m), (saved.Items.Single().SapTaxCode, saved.Items.Single().IcmsValue));
    }

    /// <summary>RR5: a lista das outras notas vivas mudou (uma das duas foi cancelada): o aviso é reescrito com as que restam.</summary>
    [Fact]
    public async Task RR5_two_notes_warning_is_rewritten_when_the_other_notes_change()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        s.AddNote(139500, 5500);
        s.AddNote(139600, 5600);
        await s.SapDb.SaveChangesAsync();
        await s.UpdateAsync(d => PurchaseInvoiceSapTracking.SetPending(d, TwoLiveNotes(5500, 5600), DateTime.Now));
        s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == 139600).Canceled = "Y";
        await s.SapDb.SaveChangesAsync();

        await new Harness(s).SyncAsync();

        Assert.Equal(TwoLiveNotes(5500), (await s.LoadAsync()).SapPendingReason);
    }

    /// <summary>
    /// RR9: o documento que a sincronização devolveu a Pendente (nota cancelada no SAP, ciclo fechado) com o aviso: "Atualizar
    /// situação" responde a situação atual, sem erro e sem mexer em nada.
    /// </summary>
    [Fact]
    public async Task RR9_refresh_of_a_pending_document_with_a_warning_and_no_open_cycle_answers_the_current_state()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        CancelInSap(s, DocEntry, CancelledOn);
        var h = new Harness(s);
        await h.SyncAsync();
        var before = await s.LoadAsync();
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        var reads = h.Reader.Reads;
        var requests = (await s.RequestsAsync()).Count;

        var status = await h.Service().RefreshOneAsync(s.Key);

        Assert.Equal(("Pending", (int?)null, (int?)null, CancelledText(CancelledOn.Date)),
            (status.InvoiceStatus, status.SapDocEntry, status.SapDocNum, status.SapPendingReason));
        var after = await s.LoadAsync();
        Assert.Equal((before.SapPendingReason, before.SapPendingAt, before.UpdatedAt),
            (after.SapPendingReason, after.SapPendingAt, after.UpdatedAt));
        Assert.Equal(reads, h.Reader.Reads);
        Assert.Equal(requests, (await s.RequestsAsync()).Count);
    }
}
