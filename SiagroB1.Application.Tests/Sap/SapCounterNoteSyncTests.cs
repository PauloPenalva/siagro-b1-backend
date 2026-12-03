using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Retorno da NF-e da contra-nota emitida pelo SAP (GAC-1226 fatia 4, Task 11a, spec §6.5): o ramo C da rodada da
/// sincronização de compra e o "Atualizar situação". A contra-nota já está no SAP (OPCH 139138, NF 4521 série 1) — o que a
/// emissão da Task 9 deixa: Pendente, NF-e em processamento, retenção escolhida. A trava <c>nfe:{Key}</c> de teste é
/// NÃO reentrante onde importa: a rodada a toma uma vez e confirma sem pedi-la de novo.
/// </summary>
public sealed class SapCounterNoteSyncTests
{
    private const int NoteDocEntry = 139138;
    private const int NoteDocNum = 7001;
    private const int NoteSerial = 4521;
    private const int NoteDraftEntry = 131500;
    private const string Reference = "C0A1B2C3D4E5";
    private const string Protocol = "135260011017951";
    private const string Withholding = "E008,E009,E010";
    private const string AuthorizedText = "Cód. 100 - Autorizado o uso da NF-e";
    private static readonly string AccessKey = SapPurchaseInvoiceTestData.Key("11222333000181", "1", "4521");
    private static readonly DateTime AuthorizedOn = new(2026, 12, 1, 9, 30, 0);

    // ---------- montagem ----------

    /// <summary>A contra-nota no SAP, a fonte fiscal programável e os escopos de DI da sincronização.</summary>
    private sealed class Harness
    {
        public Harness(CounterNoteSapScenario s, Guid noteKey)
        {
            S = s;
            NoteKey = noteKey;
            Provider = BuildProvider();
        }

        public CounterNoteSapScenario S { get; }
        public PurchaseInvoiceSapScenario B => S.Base;
        public Guid NoteKey { get; }

        /// <summary>Leitor do banco do SAP da rodada e do applier, que conta as leituras de OPCH por documento.</summary>
        public CountingReader Reader => _reader ??= new CountingReader(S.SapDb);
        private CountingReader? _reader;
        public FakeSapFiscalDocumentSource Fiscal { get; } = new();
        public InMemorySapInvoiceSyncLock CompanyLock { get; } = new();
        public TestLogger<SapPurchaseInvoiceSyncService> Logger { get; } = new();
        public ServiceProvider Provider { get; }

        private ServiceProvider BuildProvider()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(TestDb.Options(B.DatabaseName)));
            services.AddScoped(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
            services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
            services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
            services.AddScoped<IPurchaseInvoiceErpDocument>(sp => Erp(sp.GetRequiredService<UnitOfWork>()));
            services.AddScoped(sp => Confirm(sp.GetRequiredService<UnitOfWork>(), sp.GetRequiredService<IPurchaseInvoiceErpDocument>()));
            services.AddScoped(sp => new PurchaseInvoiceNfeResultHandler(sp.GetRequiredService<UnitOfWork>(),
                sp.GetRequiredService<PurchaseInvoicesConfirmService>(), NullLogger<PurchaseInvoiceNfeResultHandler>.Instance));
            services.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<UnitOfWork>();
                return new PurchaseInvoicesCancelService(db,
                    FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()),
                    erp: sp.GetRequiredService<IPurchaseInvoiceErpDocument>());
            });
            services.AddScoped(sp => new SapCounterNoteStatusApplier(sp.GetRequiredService<UnitOfWork>(),
                Reader, Fiscal, B.Log, sp.GetRequiredService<PurchaseInvoiceNfeResultHandler>(),
                sp.GetRequiredService<PurchaseInvoicesCancelService>(), B.Clock, NullLogger<SapCounterNoteStatusApplier>.Instance));
            services.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<UnitOfWork>();
                return new SapCounterNoteIssueService(db, TaxTestServices.IssuanceGate(db, "SAPB1"), B.Sap, B.Log, B.Options,
                    new SapPurchaseInvoiceReader(S.SapDb), B.Lock, B.Clock, NullLogger<SapCounterNoteIssueService>.Instance,
                    new SapInvoiceDraftKeyLookup(S.SapDb), sp.GetRequiredService<SapCounterNoteStatusApplier>());
            });
            return services.BuildServiceProvider();
        }

        public SapPurchaseInvoicePostService Erp(UnitOfWork db) =>
            new(db, TaxTestServices.IssuanceGate(db, "SAPB1"), B.Sap, B.Log, B.Options, new SapPurchaseInvoiceReader(S.SapDb),
                PurchaseNfeTestSeed.Partners(), B.Lock, B.Clock, NullLogger<SapPurchaseInvoicePostService>.Instance,
                new SapInvoiceDraftKeyLookup(S.SapDb));

        public static PurchaseInvoicesConfirmService Confirm(UnitOfWork db, IPurchaseInvoiceErpDocument erp) =>
            TaxTestServices.PurchaseConfirm(db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: erp,
                issuanceGate: TaxTestServices.IssuanceGate(db, "SAPB1"));

        public SapPurchaseInvoiceSyncService Service()
        {
            S.Db.Context.ChangeTracker.Clear();
            return new SapPurchaseInvoiceSyncService(new AppDbContext(TestDb.Options(B.DatabaseName)),
                Reader, Provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext(),
                CompanyLock, B.Clock, Logger, B.Log, B.Sap, B.Options);
        }

        public Task SyncAsync() => Service().SyncAllAsync(CancellationToken.None);

        public Task<PurchaseInvoice> NoteAsync() => S.LoadAsync(NoteKey);

        public void Answer(SapFiscalDocumentInfo info) => Fiscal.PurchaseInvoiceInfos[NoteDocEntry] = info;

        /// <summary>A contra-nota cancelada no SAP: <c>'Y'</c> na nota e a linha de estorno <c>'C'</c> com outro DocEntry.</summary>
        public void CancelInSap(DateTime? updateDate)
        {
            var note = S.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == NoteDocEntry);
            note.Canceled = "Y";
            note.UpdateDate = updateDate;
            S.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
            {
                DocEntry = NoteDocEntry + 1, DocNum = NoteDocNum + 1, DocDate = note.DocDate, CardCode = note.CardCode,
                Canceled = "C", Serial = note.Serial, SeriesStr = note.SeriesStr, Model = note.Model, SequenceCode = note.SequenceCode,
            });
            S.SapDb.SaveChanges();
        }

        public bool LoggedErrors => Logger.Entries.Any(e => e.Level >= LogLevel.Error);
    }

    /// <summary>Conta as leituras de OPCH: por documento (<see cref="SingleReads"/>) e em lote (<see cref="BatchReads"/>).</summary>
    private sealed class CountingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public int SingleReads { get; private set; }
        public int BatchReads { get; private set; }

        public override Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default)
        {
            SingleReads++;
            return base.FindByDocEntryAsync(docEntry, ct);
        }

        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(IReadOnlyCollection<int> docEntries,
            CancellationToken ct = default)
        {
            BatchReads++;
            return base.FindByDocEntriesAsync(docEntries, ct);
        }
    }

    /// <summary>
    /// A contra-nota gerada pelo "Gerar contra-nota" e emitida pelo SAP (o que a Task 9 grava): nota e esboço do SAP, número
    /// e série da sequência, retenção escolhida e lida, ciclo do lançamento aberto (criação e efetivação Succeeded).
    /// </summary>
    private static async Task<Harness> SeedAsync(NfeStatus nfe = NfeStatus.Processing,
        InvoiceStatus status = InvoiceStatus.Pending, Action<PurchaseInvoice>? tweak = null)
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");
        s.Db.Context.ChangeTracker.Clear();

        var note = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == created.Key);
        note.SapDraftEntry = NoteDraftEntry;
        note.SapDocEntry = NoteDocEntry;
        note.SapDocNum = NoteDocNum;
        note.TaxDocumentNumber = SapTaxDocumentFormat.Number(NoteSerial);
        note.TaxDocumentSeries = SapTaxDocumentFormat.Series("1");
        note.NfeStatus = nfe;
        note.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
        note.InvoiceStatus = status;
        note.SapWithholdingCodes = Withholding;
        note.SapWithheldAmount = 2.04m;
        if (nfe == NfeStatus.Authorized)
        {
            note.ChaveNFe = AccessKey;
            note.NfeProtocol = Protocol;
            note.NfeAuthorizedAt = new DateTime(2026, 11, 30, 10, 0, 0);
            note.NfeStatusReason = AuthorizedText;
        }
        tweak?.Invoke(note);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var at = DateTime.Now.AddHours(-1);
        s.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = created.Key,
                Operation = SapRequestOperation.CreateDraft, Reference = Reference, Status = SapRequestStatus.Succeeded,
                SapDraftEntry = NoteDraftEntry, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = created.Key,
                Operation = SapRequestOperation.ConvertDraft, Reference = Reference, Status = SapRequestStatus.Succeeded,
                SapDraftEntry = NoteDraftEntry, SapDocEntry = NoteDocEntry, CreatedBy = "tester", CreatedAt = at.AddSeconds(1),
                UpdatedAt = at.AddSeconds(1),
            });
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        s.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = NoteDocEntry, DocNum = NoteDocNum, CardCode = PurchaseNfeTestSeed.Supplier,
            SequenceCode = CounterNoteSapScenario.SequenceCode, DocDate = new DateTime(2026, 12, 1), Canceled = "N",
            Serial = NoteSerial, SeriesStr = "1", Model = SapPurchaseInvoiceReader.NfeModel, DraftKey = NoteDraftEntry,
            DocTotal = 62_500m,
        });
        await s.SapDb.SaveChangesAsync();
        return new Harness(s, created.Key);
    }

    /// <summary>Retenção E008+E009+E010 sobre R$ 62.500,00 (1,32% + 0,11% + 0,20%).</summary>
    private const decimal WithheldTotal = 1_018.75m;

    /// <summary>OPCH.DocDate da nota de emissão incerta: outro dia que o do relógio do cenário (01/12), com o mês aberto.</summary>
    private static readonly DateTime UncertainNoteDate = new(2026, 11, 30);

    /// <summary>
    /// A contra-nota cuja emissão ficou incerta (Task 9): Pendente, sem nota no SAP e NF-e não enviada no Siagro, com o ciclo
    /// aberto — criação do esboço Succeeded e efetivação Unknown, há uma hora (já assentada) — e a nota VIVA no SAP pelo
    /// <c>draftKey</c> do esboço, conferindo com o documento (fornecedor, chave do produtor, linha, total e retenção).
    /// </summary>
    private static async Task<Harness> SeedUncertainAsync()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");
        s.Db.Context.ChangeTracker.Clear();
        var note = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == created.Key);
        note.SapWithholdingCodes = Withholding;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var at = s.Base.Clock.GetLocalNow().DateTime.AddHours(-1);
        s.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = created.Key,
                Operation = SapRequestOperation.CreateDraft, Reference = Reference, Status = SapRequestStatus.Succeeded,
                SapDraftEntry = NoteDraftEntry, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseInvoice, DocumentKey = created.Key,
                Operation = SapRequestOperation.ConvertDraft, Reference = Reference, Status = SapRequestStatus.Unknown,
                SapDraftEntry = NoteDraftEntry, CreatedBy = "tester", CreatedAt = at.AddSeconds(1), UpdatedAt = at.AddSeconds(1),
            });
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var producerKey = (await s.LoadAsync(s.ProducerKey)).ChaveNFe;
        s.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = NoteDocEntry, DocNum = NoteDocNum, CardCode = PurchaseNfeTestSeed.Supplier,
            SequenceCode = CounterNoteSapScenario.SequenceCode, DocDate = UncertainNoteDate, Canceled = "N",
            Serial = NoteSerial, SeriesStr = "1", Model = SapPurchaseInvoiceReader.NfeModel, DraftKey = NoteDraftEntry,
            DocTotal = 62_500m - WithheldTotal, WithheldTotal = WithheldTotal, AccessKey = producerKey,
        });
        s.Base.AddLine(NoteDocEntry, 0, "TRIGO", 62_500m, quantity: 500m);
        s.SapDb.SapPurchaseInvoiceWithholdings.AddRange(
            new SapPurchaseInvoiceWithholding { AbsEntry = NoteDocEntry, LineNum = 0, WTCode = "E008", WTAmnt = 825m },
            new SapPurchaseInvoiceWithholding { AbsEntry = NoteDocEntry, LineNum = 1, WTCode = "E009", WTAmnt = 68.75m },
            new SapPurchaseInvoiceWithholding { AbsEntry = NoteDocEntry, LineNum = 2, WTCode = "E010", WTAmnt = 125m });
        await s.SapDb.SaveChangesAsync();
        return new Harness(s, created.Key);
    }

    private static SapFiscalDocumentInfo Authorized(string? accessKey = null) =>
        new(NoteDocEntry, accessKey ?? AccessKey, true, false, Protocol, StatusReason: AuthorizedText, AuthorizedAt: AuthorizedOn,
            CompanyScoped: true);

    private static SapFiscalDocumentInfo Rejected(string? reason, bool denied = false) =>
        new(NoteDocEntry, AccessKey, false, false, null, Rejected: true, StatusReason: reason, CompanyScoped: true,
            Denied: denied);

    private static SapFiscalDocumentInfo CancelledInAddon() =>
        new(NoteDocEntry, AccessKey, false, true, Protocol, AuthorizedAt: AuthorizedOn, CompanyScoped: true);

    private static async Task CloseStockMonthAsync(Harness h, PurchaseInvoice note, FiscalStockPeriodStatus status)
    {
        var date = FiscalStockPeriodGuard.StockDate(note)!.Value;
        var context = h.S.Db.Context;
        var period = await context.FiscalStockPeriods.FirstOrDefaultAsync(p =>
            p.BranchCode == note.BranchCode && p.Year == date.Year && p.Month == date.Month);
        if (period is null)
            context.FiscalStockPeriods.Add(new FiscalStockPeriod
                { BranchCode = note.BranchCode!, Year = date.Year, Month = date.Month, Status = status });
        else
            period.Status = status;
        // A trava do mês só confere documento com linha que movimenta o estoque fiscal.
        foreach (var line in await context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == note.Key).ToListAsync())
            line.MovesFiscalInventory = true;
        await h.S.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    // ---------- autorizada ----------

    [Fact]
    public async Task Authorized_note_fills_the_nfe_and_confirms_without_taking_the_lock_twice()
    {
        var h = await SeedAsync();
        h.B.Lock.NonReentrant = true;
        var locksBefore = h.B.Lock.LockAttempts;
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal((AccessKey, Protocol, AuthorizedText), (saved.ChaveNFe, saved.NfeProtocol, saved.NfeStatusReason));
        Assert.Equal(AuthorizedOn, saved.NfeAuthorizedAt);
        Assert.Null(saved.NfeConfirmationError);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.ApprovedBy);
        // Uma aquisição só (a da rodada), nenhuma recusa por reentrada, nada preso.
        Assert.Equal((1, 0, 0), (h.B.Lock.LockAttempts - locksBefore, h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
        Assert.False(h.LoggedErrors);
        Assert.Equal(1, h.Fiscal.PurchaseInvoiceCalls);
        // Confirmar depois da NF-e não lança nada no SAP.
        Assert.Equal(0, h.B.Sap.CreateAttempts);
        Assert.Empty(h.B.Sap.ConvertedDrafts);
    }

    /// <summary>Número e série que faltarem vêm da OPCH (Serial/SeriesStr), como na venda.</summary>
    [Fact]
    public async Task Authorized_note_fills_a_missing_number_and_series_from_the_sap_note()
    {
        var h = await SeedAsync(tweak: n => (n.TaxDocumentNumber, n.TaxDocumentSeries) = (null, null));
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal(("000004521", "001"), (saved.TaxDocumentNumber, saved.TaxDocumentSeries));
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    /// <summary>
    /// Review Focus 1: a confirmação recusada (mês fechado) deixa a NF-e Autorizada, o documento Pendente e o erro em
    /// <c>NfeConfirmationError</c>; a rodada seguinte não insiste (P2); o "Concluir confirmação" de sempre confirma depois de
    /// reabrir o mês.
    /// </summary>
    [Fact]
    public async Task Review_focus_1_refused_confirmation_keeps_the_nfe_authorized_and_completes_later()
    {
        var h = await SeedAsync();
        await CloseStockMonthAsync(h, await h.NoteAsync(), FiscalStockPeriodStatus.Closed);
        h.Answer(Authorized());

        await h.SyncAsync();

        var refused = await h.NoteAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Pending), (refused.NfeStatus, refused.InvoiceStatus));
        Assert.Contains("está fechado", refused.NfeConfirmationError);
        Assert.Equal(AccessKey, refused.ChaveNFe);

        // Com o erro gravado, a rodada não refaz a confirmação, nem com o mês já reaberto: o usuário conclui.
        await CloseStockMonthAsync(h, refused, FiscalStockPeriodStatus.Open);
        await h.SyncAsync();
        Assert.Equal(InvoiceStatus.Pending, (await h.NoteAsync()).InvoiceStatus);

        var db = h.S.Db;
        db.Context.ChangeTracker.Clear();
        var handler = new PurchaseInvoiceNfeResultHandler(db, Harness.Confirm(db, h.Erp(db)),
            NullLogger<PurchaseInvoiceNfeResultHandler>.Instance);
        await new PurchaseInvoicesNfeCompleteConfirmationService(db, handler).ExecuteAsync(h.NoteKey, "tester");

        var completed = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (string?)null), (completed.InvoiceStatus, completed.NfeConfirmationError));
    }

    /// <summary>Review Focus 1: documento com a trava tomada por outra operação — nada muda nesta rodada, sem erro no log; a seguinte trata.</summary>
    [Fact]
    public async Task Busy_document_is_left_for_the_next_round_without_an_error_log()
    {
        var h = await SeedAsync();
        h.B.Lock.NonReentrant = true;
        h.Answer(Authorized());
        var held = await h.B.Lock.AcquireEmissionLockAsync(h.NoteKey);

        await h.SyncAsync();

        var untouched = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.Processing), (untouched.InvoiceStatus, untouched.NfeStatus));
        Assert.Equal(0, h.Fiscal.PurchaseInvoiceCalls);
        Assert.False(h.LoggedErrors);

        await held.DisposeAsync();
        await h.SyncAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await h.NoteAsync()).InvoiceStatus);
    }

    /// <summary>P2: Autorizada e Pendente SEM erro gravado (queda entre gravar a autorização e confirmar) → a rodada confirma.</summary>
    [Fact]
    public async Task Authorized_pending_without_a_confirmation_error_is_confirmed_by_the_round()
    {
        var h = await SeedAsync(NfeStatus.Authorized);
        h.B.Lock.NonReentrant = true;

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    // ---------- rejeitada ----------

    [Theory]
    [InlineData("Cód. 539 - Rejeição: Duplicidade de NF-e", "Cód. 539 - Rejeição: Duplicidade de NF-e")]
    [InlineData(null, SapInvoiceSyncService.RejectedWithoutReasonMessage)]
    [InlineData("  ", SapInvoiceSyncService.RejectedWithoutReasonMessage)]
    public async Task Rejected_note_keeps_pending_with_the_reason(string? reason, string expected)
    {
        var h = await SeedAsync();
        h.Answer(Rejected(reason));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.Rejected, expected),
            (saved.InvoiceStatus, saved.NfeStatus, saved.NfeStatusReason));
        Assert.Equal(NoteDocEntry, saved.SapDocEntry);
    }

    [Fact]
    public async Task Denied_note_is_denied_with_the_reason()
    {
        var h = await SeedAsync();
        h.Answer(Rejected("Cód. 301 - Uso Denegado: Irregularidade fiscal do emitente", denied: true));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Denied, "Cód. 301 - Uso Denegado: Irregularidade fiscal do emitente"),
            (saved.NfeStatus, saved.NfeStatusReason));
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
    }

    /// <summary>Corrigida e retransmitida pelo Fiscal no SAP: a autorização depois da rejeição confirma.</summary>
    [Fact]
    public async Task Authorized_after_rejected_confirms()
    {
        var h = await SeedAsync();
        h.Answer(Rejected("Cód. 539 - Rejeição: Duplicidade de NF-e"));
        await h.SyncAsync();
        Assert.Equal(NfeStatus.Rejected, (await h.NoteAsync()).NfeStatus);

        h.Answer(Authorized());
        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
    }

    // ---------- cancelada no SAP ----------

    /// <summary>
    /// Review Focus 5: rejeitada e abandonada (OPCH <c>'Y'</c>) → Pendente limpo, com o aviso e a retenção escolhida mantida,
    /// e o ciclo do lançamento fechado (a sonda da próxima emissão não acha tentativa anterior). A Service Layer não é chamada.
    /// </summary>
    [Fact]
    public async Task Review_focus_5_rejected_note_cancelled_in_sap_returns_to_a_clean_pending()
    {
        var h = await SeedAsync(NfeStatus.Rejected, tweak: n => n.NfeStatusReason = "Cód. 539 - Rejeição");
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Equal(((int?)null, (int?)null, (int?)null), (saved.SapDocEntry, saved.SapDocNum, saved.SapDraftEntry));
        Assert.Equal(((string?)null, (string?)null), (saved.TaxDocumentNumber, saved.TaxDocumentSeries));
        Assert.Equal((NfeStatus.None, (string?)null), (saved.NfeStatus, saved.NfeStatusReason));
        Assert.Equal("A contra-nota foi cancelada no SAP em 01/12/2026.", saved.SapPendingReason);
        Assert.Equal(Withholding, saved.SapWithholdingCodes);
        Assert.Null(saved.SapWithheldAmount);

        Assert.Null(await h.B.Log.LastOpenCreateAsync(h.NoteKey, SapRequestDocumentType.PurchaseInvoice));
        Assert.Null(await h.Erp(h.S.Db).ProbePreviousAttemptAsync(saved));
        var closing = (await h.S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == h.NoteKey && r.Operation == SapRequestOperation.CancelInvoice).ToListAsync()).Single();
        Assert.Equal((SapRequestStatus.Succeeded, Reference, (int?)NoteDocEntry, SapPurchaseInvoiceSyncService.CancelledOutsideNote),
            (closing.Status, closing.Reference, closing.SapDocEntry, closing.LastError));
        Assert.Empty(h.B.Sap.CancelledPurchaseInvoices);
    }

    /// <summary>
    /// Review Focus 5 (resto): depois do Pendente limpo, o próximo "Emitir NF-e" cria OUTRO esboço, com referência nova — a
    /// nota cancelada nunca é sondada nem adotada.
    /// </summary>
    [Fact]
    public async Task Review_focus_5_after_the_clean_pending_the_next_issue_creates_another_draft_with_a_new_reference()
    {
        var h = await SeedAsync(NfeStatus.Rejected, tweak: n => n.NfeStatusReason = "Cód. 539 - Rejeição");
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));
        await h.SyncAsync();
        Assert.Equal((NfeStatus.None, (int?)null), ((await h.NoteAsync()).NfeStatus, (await h.NoteAsync()).SapDocEntry));

        const int newDraft = NoteDraftEntry + 10;
        const int newDocEntry = NoteDocEntry + 10;
        h.B.Sap.NextDraft = new SapDocumentResult(newDraft, null, 62_500m - WithheldTotal, null, null,
            [new SapDocumentLineResult(null, null, 62_500m)], WTAmount: WithheldTotal);
        h.B.Sap.PurchaseInvoiceAfterConvert = new SapDocumentResult(newDocEntry, NoteDocNum + 10, 62_500m - WithheldTotal,
            NoteSerial + 1, "1", [], WTAmount: WithheldTotal);
        h.B.Sap.BeforeConvert = draft =>
        {
            h.S.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
            {
                DocEntry = newDocEntry, DocNum = NoteDocNum + 10, CardCode = PurchaseNfeTestSeed.Supplier,
                SequenceCode = CounterNoteSapScenario.SequenceCode, DocDate = new DateTime(2026, 12, 1), Canceled = "N",
                Serial = NoteSerial + 1, SeriesStr = "1", Model = SapPurchaseInvoiceReader.NfeModel, DraftKey = draft,
                DocTotal = 62_500m - WithheldTotal, WithheldTotal = WithheldTotal,
            });
            h.B.AddLine(newDocEntry, 0, "TRIGO", 62_500m, quantity: 500m);
            h.S.SapDb.SaveChanges();
        };

        h.S.Db.Context.ChangeTracker.Clear();
        using (var scope = h.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SapCounterNoteIssueService>().IssueAsync(h.NoteKey, "tester", null);

        Assert.Equal((1, 1), (h.B.Sap.CreateAttempts, h.B.Sap.ConvertedDrafts.Count));
        Assert.Equal([newDraft], h.B.Sap.ConvertedDrafts);
        var creates = await h.S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == h.NoteKey && r.Operation == SapRequestOperation.CreateDraft).ToListAsync();
        Assert.Equal(2, creates.Count);
        var fresh = creates.Single(r => r.Reference != Reference);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)newDraft), (fresh.Status, fresh.SapDraftEntry));
        var saved = await h.NoteAsync();
        Assert.Equal(((int?)newDocEntry, (int?)newDraft, NfeStatus.Processing),
            (saved.SapDocEntry, saved.SapDraftEntry, saved.NfeStatus));
    }

    /// <summary>Sem <c>OPCH.UpdateDate</c>, a data do aviso é a do dia da detecção.</summary>
    [Fact]
    public async Task Cancelled_in_sap_without_update_date_uses_today()
    {
        var h = await SeedAsync(NfeStatus.Rejected);
        h.CancelInSap(null);

        await h.SyncAsync();

        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SapCounterNoteStatusApplier.CancelledInSapMessage,
            h.B.Clock.GetLocalNow().Date), (await h.NoteAsync()).SapPendingReason);
    }

    [Fact]
    public async Task Authorized_note_cancelled_outside_cancels_the_document()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        h.B.Lock.NonReentrant = true; // o cancelamento depois da NF-e não pede a trava de novo
        h.Answer(CancelledInAddon());

        await h.SyncAsync();

        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal(SapInvoiceSyncService.CancelledInSapReason, saved.NfeCancellationReason);
        Assert.NotNull(saved.NfeCancelledAt);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.CanceledBy);
    }

    /// <summary>
    /// Task 14: com o "Cancelar NF-e" do Siagro em aberto (NF-e já cancelada, nota do SAP ainda devida), o add-on mostra a
    /// NF-e cancelada, mas a rodada da contra-nota não cancela o documento por outro caminho: a OPCH ficaria viva. Quem
    /// conclui é a continuação do pedido (<see cref="SapPurchaseInvoiceCancelService.ContinueInRoundAsync"/>).
    /// </summary>
    [Fact]
    public async Task Authorized_note_with_an_open_siagro_cancellation_is_left_to_the_cancellation()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        var request = await h.B.Log.OpenAsync(h.NoteKey, SapRequestOperation.CancelNfe, SapDocumentRequestLog.NewReference(),
            "tester", SapRequestDocumentType.PurchaseInvoice);
        await h.B.Log.CloseAsync(request, SapRequestStatus.Succeeded);
        h.Answer(CancelledInAddon());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Confirmed), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Empty(h.B.Sap.CancelledPurchaseInvoices);
    }

    /// <summary>Título baixado: o cancelamento recusa, nada é gravado e o documento continua com o aviso do motivo (sem regravar).</summary>
    [Fact]
    public async Task Authorized_note_cancelled_outside_with_a_settled_title_keeps_the_document_with_the_reason()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        h.B.Lock.NonReentrant = true;
        var note = await h.NoteAsync();
        h.S.Db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "CP000777", CardCode = note.CardCode!, BranchCode = note.BranchCode,
            PurchaseInvoiceKey = note.Key, NetAmount = 100m, SettledAmount = 40m, Status = FinancialDocumentStatus.PartiallySettled,
            Direction = FinancialDirection.Payable, DocumentDate = new DateTime(2026, 12, 1), DueDate = new DateTime(2026, 12, 31),
        });
        await h.S.Db.SaveChangesAsync();
        h.S.Db.Context.ChangeTracker.Clear();
        var refusal = await Assert.ThrowsAnyAsync<Exception>(() =>
            InvoiceSettledFinancialGuard.EnsurePurchaseHasNoSettlementAsync(h.S.Db.Context, note.Key, note.InvoiceNumber));
        h.Answer(CancelledInAddon());

        await h.SyncAsync();

        var kept = await h.NoteAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Confirmed), (kept.NfeStatus, kept.InvoiceStatus));
        Assert.Equal(refusal.Message, kept.SapPendingReason);
        var since = kept.SapPendingAt;

        h.B.Clock.Advance(TimeSpan.FromHours(1));
        await h.SyncAsync();
        Assert.Equal((refusal.Message, since), ((await h.NoteAsync()).SapPendingReason, (await h.NoteAsync()).SapPendingAt));
    }

    /// <summary>A contra-nota Confirmada com a OPCH cancelada nunca passa pelo ramo A da fatia 3 (Estornar): segue o cancelamento da NF-e.</summary>
    [Fact]
    public async Task Confirmed_counter_note_cancelled_in_sap_never_goes_through_slice_3_branch_a()
    {
        // Autorizada há muito (fora da janela do add-on): a OPCH cancelada é vista assim mesmo, pela leitura em lote.
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed,
            n => n.NfeAuthorizedAt = new DateTime(2026, 10, 1));
        h.B.Lock.NonReentrant = true;
        h.CancelInSap(new DateTime(2026, 12, 1));
        await using (var context = new AppDbContext(TestDb.Options(h.B.DatabaseName)))
            Assert.Empty(await SapPurchaseInvoiceSyncService.ConfirmedCandidatesQuery(context).ToListAsync());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(0, h.Fiscal.PurchaseInvoiceCalls);
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    /// <summary>Ruling: a denegada cuja OPCH o Fiscal cancela também volta a Pendente limpo (spec §6.5, sem NF-e autorizada).</summary>
    [Fact]
    public async Task Denied_note_cancelled_in_sap_returns_to_a_clean_pending()
    {
        var h = await SeedAsync(NfeStatus.Denied, tweak: n => n.NfeStatusReason = "Cód. 301 - Uso Denegado");
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, NfeStatus.None),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.NfeStatus));
        Assert.Equal("A contra-nota foi cancelada no SAP em 01/12/2026.", saved.SapPendingReason);
        Assert.Null(await h.B.Log.LastOpenCreateAsync(h.NoteKey, SapRequestDocumentType.PurchaseInvoice));
    }

    /// <summary>
    /// Revisão final (minor 3): a OPCH cancelada com a NF-e em processamento (ou rejeitada) no Siagro, mas autorizada — ou
    /// já cancelada — no add-on, nunca volta a Pendente esquecendo a NF-e: grava a autorização (chave e protocolo) e segue o
    /// cancelamento.
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.Processing, false)]
    [InlineData(NfeStatus.Rejected, true)]
    public async Task Sap_note_cancelled_with_the_nfe_authorized_in_the_addon_records_it_and_follows_the_cancellation(
        NfeStatus nfe, bool cancelledInAddon)
    {
        var h = await SeedAsync(nfe);
        h.B.Lock.NonReentrant = true;
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));
        h.Answer(cancelledInAddon ? CancelledInAddon() : Authorized());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal((AccessKey, Protocol), (saved.ChaveNFe, saved.NfeProtocol));
        Assert.Equal(AuthorizedOn, saved.NfeAuthorizedAt);
        Assert.Equal((int?)NoteDocEntry, saved.SapDocEntry);
        Assert.Equal(SapInvoiceSyncService.CancelledInSapReason, saved.NfeCancellationReason);
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    /// <summary>Minor 3: o cancelamento recusado (título baixado) deixa a autorização gravada, com o motivo como aviso.</summary>
    [Fact]
    public async Task Sap_note_cancelled_with_the_nfe_authorized_and_a_refused_cancellation_keeps_the_authorization()
    {
        var h = await SeedAsync();
        var note = await h.NoteAsync();
        h.S.Db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "CP000778", CardCode = note.CardCode!, BranchCode = note.BranchCode,
            PurchaseInvoiceKey = note.Key, NetAmount = 100m, SettledAmount = 40m, Status = FinancialDocumentStatus.PartiallySettled,
            Direction = FinancialDirection.Payable, DocumentDate = new DateTime(2026, 12, 1), DueDate = new DateTime(2026, 12, 31),
        });
        await h.S.Db.SaveChangesAsync();
        h.S.Db.Context.ChangeTracker.Clear();
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));
        h.Answer(Authorized());

        await h.SyncAsync();

        var kept = await h.NoteAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Pending), (kept.NfeStatus, kept.InvoiceStatus));
        Assert.Equal((AccessKey, Protocol, (int?)NoteDocEntry), (kept.ChaveNFe, kept.NfeProtocol, kept.SapDocEntry));
        Assert.NotNull(kept.SapPendingReason);
    }

    /// <summary>Minor 3: sem resposta do add-on para a nota (nada autorizado), a OPCH cancelada volta a Pendente limpo como antes.</summary>
    [Fact]
    public async Task Sap_note_cancelled_without_an_addon_answer_still_returns_to_a_clean_pending()
    {
        var h = await SeedAsync();
        h.CancelInSap(new DateTime(2026, 12, 1, 8, 15, 0));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null, NfeStatus.None), (saved.InvoiceStatus, saved.SapDocEntry, saved.NfeStatus));
        Assert.Equal(1, h.Fiscal.PurchaseInvoiceCalls);
    }

    /// <summary>Revisão final (minor 4): o Fiscal retransmite no SAP e a NF-e é rejeitada de novo: o motivo novo substitui o antigo.</summary>
    [Fact]
    public async Task Second_rejection_with_another_reason_refreshes_the_reason()
    {
        var h = await SeedAsync(NfeStatus.Rejected, tweak: n => n.NfeStatusReason = "Cód. 539 - Rejeição: Duplicidade de NF-e");
        h.Answer(Rejected("Cód. 225 - Rejeição: Falha no Schema XML"));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Rejected, "Cód. 225 - Rejeição: Falha no Schema XML", InvoiceStatus.Pending),
            (saved.NfeStatus, saved.NfeStatusReason, saved.InvoiceStatus));
    }

    /// <summary>
    /// Important 1: a Confirmada autorizada antiga (fora da janela do add-on) com a OPCH viva não pede a trava nem é relida por
    /// documento — só entra na leitura em lote. O mesmo para a denegada com a nota viva.
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.Authorized, InvoiceStatus.Confirmed)]
    [InlineData(NfeStatus.Denied, InvoiceStatus.Pending)]
    public async Task Settled_counter_note_with_a_live_sap_note_takes_no_lock_nor_per_document_read(NfeStatus nfe,
        InvoiceStatus status)
    {
        var h = await SeedAsync(nfe, status, n => n.NfeAuthorizedAt = nfe == NfeStatus.Authorized ? new DateTime(2026, 10, 1) : null);
        h.Answer(CancelledInAddon()); // nem perguntada: fora da janela
        var locksBefore = h.B.Lock.LockAttempts;

        await h.SyncAsync();

        Assert.Equal((0, 0, 1), (h.B.Lock.LockAttempts - locksBefore, h.Reader.SingleReads, h.Reader.BatchReads));
        Assert.Equal(0, h.Fiscal.PurchaseInvoiceCalls);
        var saved = await h.NoteAsync();
        Assert.Equal((nfe, status), (saved.NfeStatus, saved.InvoiceStatus));
    }

    /// <summary>Dentro da janela a autorizada Confirmada ainda é acompanhada no add-on (trava e leitura por documento).</summary>
    [Fact]
    public async Task Recently_authorized_counter_note_is_still_followed()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        var locksBefore = h.B.Lock.LockAttempts;

        await h.SyncAsync();

        Assert.Equal((1, 1), (h.B.Lock.LockAttempts - locksBefore, h.Reader.SingleReads));
        Assert.Equal(1, h.Fiscal.PurchaseInvoiceCalls);
    }

    /// <summary>OPCH sumida: só o aviso de nota não achada (nada é limpo nem cancelado).</summary>
    [Fact]
    public async Task Missing_sap_note_only_warns()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed, n => n.NfeAuthorizedAt = new DateTime(2026, 10, 1));
        h.S.SapDb.SapPurchaseInvoices.Remove(h.S.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == NoteDocEntry));
        await h.S.SapDb.SaveChangesAsync();

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized, (int?)NoteDocEntry),
            (saved.InvoiceStatus, saved.NfeStatus, saved.SapDocEntry));
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, NoteDocNum), saved.SapPendingReason);
    }

    /// <summary>O aviso de nota não achada sai quando a OPCH volta a ser achada (como no ramo A da fatia 3).</summary>
    [Fact]
    public async Task Note_not_found_warning_is_cleared_when_the_sap_note_is_found_again()
    {
        var h = await SeedAsync(tweak: n =>
        {
            n.SapPendingReason = string.Format(SapPurchaseInvoiceSyncService.NoteNotFoundMessage, NoteDocNum);
            n.SapPendingAt = new DateTime(2026, 11, 30);
        });

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal(((string?)null, (DateTime?)null), (saved.SapPendingReason, saved.SapPendingAt));
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
    }

    // ---------- linhas que não valem e fonte sem nota de entrada ----------

    [Fact]
    public async Task Addon_line_with_the_key_of_another_note_is_ignored()
    {
        var h = await SeedAsync();
        h.Answer(Authorized(SapPurchaseInvoiceTestData.Key("11222333000181", "1", "9999")));

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.Processing), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Null(saved.ChaveNFe);
    }

    /// <summary>InvOne (não responde por nota de entrada): aviso uma vez, NF-e continua Processando, a fonte nem é perguntada.</summary>
    [Fact]
    public async Task Source_without_purchase_invoices_warns_once_and_keeps_processing()
    {
        var h = await SeedAsync();
        h.Fiscal.KnowsPurchaseInvoices = false;

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((NfeStatus.Processing, SapCounterNoteStatusApplier.StatusUnavailableMessage),
            (saved.NfeStatus, saved.SapPendingReason));
        var since = saved.SapPendingAt;

        h.B.Clock.Advance(TimeSpan.FromHours(1));
        await h.SyncAsync();

        Assert.Equal(since, (await h.NoteAsync()).SapPendingAt);
        Assert.Equal(0, h.Fiscal.PurchaseInvoiceCalls);
    }

    // ---------- emissão incerta: adoção pela rodada (Task 11b) ----------

    /// <summary>
    /// Review Focus 2: Pendente sem nota no SAP, efetivação Unknown antiga e a nota viva no SAP → a rodada a adota (sob a
    /// trava, uma vez) e, autorizada no add-on, confirma na mesma rodada. Nada é criado nem efetivado de novo.
    /// </summary>
    [Fact]
    public async Task Review_focus_2_round_adopts_the_uncertain_counter_note_and_confirms_it_in_the_same_round()
    {
        var h = await SeedUncertainAsync();
        h.B.Lock.NonReentrant = true;
        var locksBefore = h.B.Lock.LockAttempts;
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(((int?)NoteDocEntry, (int?)NoteDocNum, (int?)NoteDraftEntry),
            (saved.SapDocEntry, saved.SapDocNum, saved.SapDraftEntry));
        Assert.Equal(("000004521", "001"), (saved.TaxDocumentNumber, saved.TaxDocumentSeries));
        Assert.Equal((AccessKey, Protocol), (saved.ChaveNFe, saved.NfeProtocol));
        Assert.Equal(WithheldTotal, saved.SapWithheldAmount);
        Assert.Equal(((DateTime?)UncertainNoteDate, (DateTime?)UncertainNoteDate),
            (saved.IssueDate, saved.PostingDate));
        Assert.Null(saved.NfeConfirmationError);
        // Contagens exatas (P9): nenhum esboço criado, nenhum efetivado; uma trava, sem reentrada; uma pergunta ao add-on.
        Assert.Equal((0, 0), (h.B.Sap.CreateAttempts, h.B.Sap.ConvertedDrafts.Count));
        Assert.Equal((1, 0, 0), (h.B.Lock.LockAttempts - locksBefore, h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
        Assert.Equal(1, h.Fiscal.PurchaseInvoiceCalls);
        var conversion = (await h.S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == h.NoteKey && r.Operation == SapRequestOperation.ConvertDraft).ToListAsync()).Single();
        Assert.Equal((SapRequestStatus.Succeeded, (int?)NoteDocEntry), (conversion.Status, conversion.SapDocEntry));
        Assert.False(h.LoggedErrors);
    }

    /// <summary>Service Layer fora nesta rodada: a adoção fica para a próxima (nem a trava é pedida).</summary>
    [Fact]
    public async Task Uncertain_counter_note_waits_when_the_service_layer_is_down()
    {
        var h = await SeedUncertainAsync();
        var locksBefore = h.B.Lock.LockAttempts;

        await h.Service().SyncAllAsync(CancellationToken.None, serviceLayerDown: true);

        var saved = await h.NoteAsync();
        Assert.Equal(((int?)null, NfeStatus.None), (saved.SapDocEntry, saved.NfeStatus));
        Assert.Equal(0, h.B.Lock.LockAttempts - locksBefore);
    }

    /// <summary>
    /// Important 1 (revisão 11b): a nota viva já é de outro documento do Siagro — a rodada não adota e deixa o aviso
    /// visível no documento (a nota e o motivo); a rodada seguinte não regrava o aviso nem alerta de novo no log.
    /// </summary>
    [Fact]
    public async Task Round_never_adopts_a_note_linked_to_another_document()
    {
        var h = await SeedUncertainAsync();
        var other = await h.S.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == h.NoteKey);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000999";
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.SapDocEntry = NoteDocEntry;
        h.S.Db.Context.PurchaseInvoices.Add(other);
        await h.S.Db.SaveChangesAsync();
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal(((int?)null, NfeStatus.None, InvoiceStatus.Pending), (saved.SapDocEntry, saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal(0, h.Fiscal.PurchaseInvoiceCalls);
        Assert.False(h.LoggedErrors);
        var refusal = string.Format(SapCounterNoteIssueService.NoteOfAnotherDocumentMessage, NoteDocNum, "DE000999");
        var expected = string.Format(SapPurchaseInvoiceSyncService.CounterNoteNotAdoptedMessage, NoteDocNum, refusal);
        Assert.Equal(expected, saved.SapPendingReason);
        Assert.Equal(1, h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(refusal)));
        var since = saved.SapPendingAt;

        h.B.Clock.Advance(TimeSpan.FromHours(1));
        await h.SyncAsync();

        var again = await h.NoteAsync();
        Assert.Equal((expected, since), (again.SapPendingReason, again.SapPendingAt));
        Assert.Equal(1, h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(refusal)));
        Assert.False(h.LoggedErrors);
    }

    /// <summary>Recusa de adoção com o aviso gravado: adotada depois (o outro documento largou a nota), o aviso sai.</summary>
    [Fact]
    public async Task Refused_adoption_warning_is_cleared_when_the_note_is_adopted_later()
    {
        var h = await SeedUncertainAsync();
        var other = await h.S.Db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == h.NoteKey);
        other.Key = Guid.NewGuid();
        other.InvoiceNumber = "DE000999";
        other.SapDocEntry = NoteDocEntry;
        h.S.Db.Context.PurchaseInvoices.Add(other);
        await h.S.Db.SaveChangesAsync();
        h.S.Db.Context.ChangeTracker.Clear();
        await h.SyncAsync();
        Assert.NotNull((await h.NoteAsync()).SapPendingReason);

        var linked = await h.S.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == other.Key);
        linked.SapDocEntry = null;
        await h.S.Db.SaveChangesAsync();
        h.S.Db.Context.ChangeTracker.Clear();
        await h.SyncAsync();

        var saved = await h.NoteAsync();
        Assert.Equal(((int?)NoteDocEntry, (string?)null), (saved.SapDocEntry, saved.SapPendingReason));
    }

    /// <summary>"Atualizar situação" da contra-nota de emissão incerta: adota a nota viva (sem o tempo mínimo) e devolve a situação.</summary>
    [Fact]
    public async Task Refresh_adopts_the_uncertain_counter_note()
    {
        var h = await SeedUncertainAsync();
        h.B.Lock.NonReentrant = true;
        h.Answer(Authorized());

        var dto = await h.Service().RefreshOneAsync(h.NoteKey);

        Assert.Equal(("Confirmed", (int?)NoteDocEntry), (dto.InvoiceStatus, dto.SapDocEntry));
        Assert.Equal((0, 0), (h.B.Sap.CreateAttempts, h.B.Sap.ConvertedDrafts.Count));
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    // ---------- "Atualizar situação" ----------

    [Fact]
    public async Task Refresh_of_an_authorized_counter_note_confirms_it()
    {
        var h = await SeedAsync();
        h.B.Lock.NonReentrant = true;
        h.Answer(Authorized());

        var dto = await h.Service().RefreshOneAsync(h.NoteKey);

        Assert.Equal("Confirmed", dto.InvoiceStatus);
        Assert.Equal(NoteDocEntry, dto.SapDocEntry);
        Assert.Equal(InvoiceStatus.Confirmed, (await h.NoteAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task Refresh_of_a_busy_counter_note_is_refused_as_busy()
    {
        var h = await SeedAsync();
        h.B.Lock.NonReentrant = true;
        await using var held = await h.B.Lock.AcquireEmissionLockAsync(h.NoteKey);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(h.NoteKey));

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
    }

    [Fact]
    public async Task Refresh_of_an_own_note_without_producer_invoice_is_refused()
    {
        var h = await SeedAsync(tweak: n => n.ProducerInvoiceKey = null);

        var e = await Assert.ThrowsAsync<DefaultException>(() => h.Service().RefreshOneAsync(h.NoteKey));

        Assert.Equal(SapPurchaseInvoiceSyncService.NotPostedBySiagroMessage, e.Message);
    }
}
