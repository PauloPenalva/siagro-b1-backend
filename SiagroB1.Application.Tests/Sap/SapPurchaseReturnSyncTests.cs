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
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Retorno da NF-e da devolução de compra emitida pelo SAP na rodada da sincronização de compra (GAC-1226 fatia 5, Task 10,
/// spec §6.5): o ramo C com a nota de crédito (ORPC 1687) lida em lote na tabela dela, a adoção da tentativa anterior pela
/// rodada e o "Atualizar situação". A contra-nota do cenário (OPCH 138876, autorizada há muito) não pede nada à rodada.
/// </summary>
public sealed class SapPurchaseReturnSyncTests
{
    private const int DocEntry = PurchaseReturnIssueHarness.DocEntry;
    private const int DraftEntry = PurchaseReturnIssueHarness.DraftEntry;
    private const string Reference = "R0A1B2C3D4E5";
    private const string Protocol = "135260011017999";
    private const string AuthorizedText = "Cód. 100 - Autorizado o uso da NF-e";
    private static readonly string AccessKey = SapPurchaseInvoiceTestData.Key("12345678000195", "1", "198257");
    private static readonly DateTime AuthorizedOn = new(2026, 12, 3, 9, 30, 0);

    private sealed class Harness
    {
        public Harness(PurchaseReturnIssueHarness r)
        {
            R = r;
            Provider = BuildProvider();
        }

        public PurchaseReturnIssueHarness R { get; }
        public PurchaseInvoiceSapScenario B => R.B;
        public Guid Key => R.ReturnKey;
        public CountingReader Reader => _reader ??= new CountingReader(R.S.SapDb);
        private CountingReader? _reader;
        public FakeSapFiscalDocumentSource Fiscal { get; } = new();
        public TestLogger<SapPurchaseInvoiceSyncService> Logger { get; } = new();
        public ServiceProvider Provider { get; }

        private ServiceProvider BuildProvider()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(TestDb.Options(B.DatabaseName)));
            services.AddScoped(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
            services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
            services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
            services.AddScoped<IPurchaseInvoiceErpDocument>(sp =>
            {
                var db = sp.GetRequiredService<UnitOfWork>();
                return new SapPurchaseInvoicePostService(db, TaxTestServices.IssuanceGate(db, "SAPB1"), B.Sap, B.Log,
                    B.Options, new SapPurchaseInvoiceReader(R.S.SapDb), PurchaseNfeTestSeed.Partners(), B.Lock, B.Clock,
                    NullLogger<SapPurchaseInvoicePostService>.Instance, new SapInvoiceDraftKeyLookup(R.S.SapDb));
            });
            services.AddScoped(sp => TaxTestServices.PurchaseConfirm(sp.GetRequiredService<UnitOfWork>(), "SAPB1",
                PurchaseNfeTestSeed.Partners(), erpDocument: sp.GetRequiredService<IPurchaseInvoiceErpDocument>(),
                issuanceGate: TaxTestServices.IssuanceGate(sp.GetRequiredService<UnitOfWork>(), "SAPB1")));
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
            services.AddScoped(sp => R.Service(sp.GetRequiredService<UnitOfWork>(), new SapPurchaseInvoiceReader(R.S.SapDb),
                sp.GetRequiredService<SapCounterNoteStatusApplier>()));
            return services.BuildServiceProvider();
        }

        public SapPurchaseInvoiceSyncService Service()
        {
            R.S.Db.Context.ChangeTracker.Clear();
            return new SapPurchaseInvoiceSyncService(new AppDbContext(TestDb.Options(B.DatabaseName)),
                Reader, Provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext(),
                new InMemorySapInvoiceSyncLock(), B.Clock, Logger, B.Log, B.Sap, B.Options);
        }

        public Task SyncAsync() => Service().SyncAllAsync(CancellationToken.None);

        public Task<PurchaseInvoice> ReturnAsync() => R.ReturnAsync();

        public void Answer(SapFiscalDocumentInfo info) => Fiscal.PurchaseCreditNoteInfos[DocEntry] = info;

        public bool LoggedErrors => Logger.Entries.Any(e => e.Level >= LogLevel.Error);
    }

    /// <summary>Conta as leituras em lote por tabela (OPCH/ORPC) e as leituras por documento.</summary>
    private sealed class CountingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public List<SapMarketingDocument> BatchReads { get; } = [];
        public int SingleReads { get; private set; }

        public override Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(SapMarketingDocument kind, int docEntry,
            CancellationToken ct = default)
        {
            SingleReads++;
            return base.FindByDocEntryAsync(kind, docEntry, ct);
        }

        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(SapMarketingDocument kind,
            IReadOnlyCollection<int> docEntries, CancellationToken ct = default)
        {
            BatchReads.Add(kind);
            return base.FindByDocEntriesAsync(kind, docEntries, ct);
        }
    }

    /// <summary>
    /// A contra-nota do cenário autorizada há muito, com a OPCH viva, e o Terceiro de origem com o imposto do SAP gravado:
    /// a rodada não trava nem relê nenhum dos dois (só a devolução conta nas travas).
    /// </summary>
    private static async Task<PurchaseReturnIssueHarness> CreateAsync()
    {
        var r = await PurchaseReturnIssueHarness.CreateAsync(realClock: true);
        await r.S.UpdateAsync(r.S.CounterNoteKey, n => n.NfeAuthorizedAt = new DateTime(2026, 1, 5));
        await r.S.UpdateAsync(r.S.ThirdPartyKey, t => t.Items.Single().SapTaxCode = "1102-F01");
        return r;
    }

    /// <summary>A devolução emitida pelo SAP (o que a Task 9 grava): ORPC 1687 viva, Pendente, NF-e em processamento.</summary>
    private static async Task<Harness> SeedIssuedAsync()
    {
        var r = await CreateAsync();
        await r.UpdateReturnAsync(d =>
        {
            d.SapDraftEntry = DraftEntry;
            d.SapDocEntry = DocEntry;
            d.SapDocNum = DocEntry;
            d.TaxDocumentNumber = SapTaxDocumentFormat.Number(PurchaseReturnIssueHarness.Serial);
            d.TaxDocumentSeries = SapTaxDocumentFormat.Series("1");
            d.NfeStatus = NfeStatus.Processing;
            d.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
            d.SapWithholdingCodes = "E009";
            d.SapWithheldAmount = PurchaseReturnIssueHarness.WithheldTotal;
        });
        await AddCycleAsync(r, SapRequestStatus.Succeeded, DocEntry);
        r.AddCreditNote(DocEntry, DraftEntry);
        await r.S.SapDb.SaveChangesAsync();
        return new Harness(r);
    }

    /// <summary>
    /// A emissão que ficou incerta: Pendente sem nota, NF-e não enviada, criação do esboço Succeeded e efetivação Unknown há
    /// uma hora (já assentada), e a ORPC 1687 VIVA no SAP pelo <c>draftKey</c> do esboço, conferindo com a devolução.
    /// </summary>
    private static async Task<Harness> SeedUncertainAsync()
    {
        var r = await CreateAsync();
        await AddCycleAsync(r, SapRequestStatus.Unknown, null);
        r.AddCreditNote(DocEntry, DraftEntry);
        await r.S.SapDb.SaveChangesAsync();
        return new Harness(r);
    }

    private static async Task AddCycleAsync(PurchaseReturnIssueHarness r, SapRequestStatus conversion, int? docEntry)
    {
        var at = DateTime.Now.AddHours(-1);
        r.S.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseReturn, DocumentKey = r.ReturnKey,
                Operation = SapRequestOperation.CreateDraft, Reference = Reference, Status = SapRequestStatus.Succeeded,
                SapDraftEntry = DraftEntry, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseReturn, DocumentKey = r.ReturnKey,
                Operation = SapRequestOperation.ConvertDraft, Reference = Reference, Status = conversion,
                SapDraftEntry = DraftEntry, SapDocEntry = docEntry, CreatedBy = "tester", CreatedAt = at.AddSeconds(1),
                UpdatedAt = at.AddSeconds(1),
            });
        await r.S.Db.Context.SaveChangesAsync();
        r.S.Db.Context.ChangeTracker.Clear();
    }

    private static SapFiscalDocumentInfo Authorized() =>
        new(DocEntry, AccessKey, true, false, Protocol, StatusReason: AuthorizedText, AuthorizedAt: AuthorizedOn,
            CompanyScoped: true);

    // ---------- com nota no SAP ----------

    [Fact]
    public async Task Authorized_return_is_confirmed_by_the_round_without_taking_the_lock_twice()
    {
        var h = await SeedIssuedAsync();
        h.B.Lock.NonReentrant = true;
        var locksBefore = h.B.Lock.LockAttempts;
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal((AccessKey, Protocol, AuthorizedOn), (saved.ChaveNFe, saved.NfeProtocol, saved.NfeAuthorizedAt));
        Assert.Equal((1, 0, 0), (h.B.Lock.LockAttempts - locksBefore, h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
        // Ramo A: OPCH do Terceiro; ramo C: uma leitura em lote por tabela (OPCH da contra-nota, ORPC da devolução).
        Assert.Equal([SapMarketingDocument.PurchaseInvoice, SapMarketingDocument.PurchaseInvoice,
                SapMarketingDocument.PurchaseCreditNote],
            h.Reader.BatchReads.Order().ToList());
        Assert.Equal((1, 0), (h.Fiscal.PurchaseCreditNoteCalls, h.Fiscal.PurchaseInvoiceCalls));
        Assert.Equal((0, 0), (h.B.Sap.CreateAttempts, h.B.Sap.ConvertedDrafts.Count));
        Assert.False(h.LoggedErrors);
    }

    [Fact]
    public async Task Busy_return_is_left_for_the_next_round()
    {
        var h = await SeedIssuedAsync();
        h.B.Lock.NonReentrant = true;
        h.Answer(Authorized());

        var held = await h.B.Lock.AcquireEmissionLockAsync(h.Key);
        await h.SyncAsync();
        Assert.Equal(InvoiceStatus.Pending, (await h.ReturnAsync()).InvoiceStatus);
        Assert.Equal(0, h.Fiscal.PurchaseCreditNoteCalls);
        await held.DisposeAsync();

        await h.SyncAsync();

        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized),
            ((await h.ReturnAsync()).InvoiceStatus, (await h.ReturnAsync()).NfeStatus));
        Assert.Equal(1, h.Fiscal.PurchaseCreditNoteCalls);
        Assert.False(h.LoggedErrors);
    }

    /// <summary>ORPC 1687 e OPCH 1687 coexistem: a devolução lê a ORPC, a contra-nota a OPCH — nunca cruzam.</summary>
    [Fact]
    public async Task Same_doc_entry_in_opch_and_orpc_each_document_reads_its_own()
    {
        var h = await SeedIssuedAsync();
        // A contra-nota passa a apontar a OPCH 1687 (viva, do produtor); a ORPC 1687 é do cerealista.
        h.R.S.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = DocEntry, DocNum = DocEntry, DocDate = new DateTime(2026, 12, 2), CardCode = PurchaseNfeTestSeed.Supplier,
            Canceled = "N", Model = SapPurchaseInvoiceReader.NfeModel, DocTotal = 125m,
        });
        await h.R.S.SapDb.SaveChangesAsync();
        await h.R.S.UpdateAsync(h.R.S.CounterNoteKey, n => n.SapDocEntry = DocEntry);
        h.B.Lock.NonReentrant = true;
        var locksBefore = h.B.Lock.LockAttempts;
        h.Answer(Authorized());

        await h.SyncAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await h.ReturnAsync()).InvoiceStatus);
        var counterNote = await h.R.S.LoadAsync(h.R.S.CounterNoteKey);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized, (string?)null),
            (counterNote.InvoiceStatus, counterNote.NfeStatus, counterNote.SapPendingReason));
        // Só a devolução pediu a trava: a contra-nota achou a OPCH dela (se lesse a ORPC, o fornecedor não bateria).
        Assert.Equal(1, h.B.Lock.LockAttempts - locksBefore);
        Assert.Equal((1, 0), (h.Fiscal.PurchaseCreditNoteCalls, h.Fiscal.PurchaseInvoiceCalls));
    }

    [Fact]
    public async Task Refresh_of_the_authorized_return_answers_confirmed()
    {
        var h = await SeedIssuedAsync();
        h.Answer(Authorized());

        var dto = await h.Service().RefreshOneAsync(h.Key);

        Assert.Equal(("Confirmed", (int?)DocEntry), (dto.InvoiceStatus, dto.SapDocEntry));
        Assert.Equal(1, h.Fiscal.PurchaseCreditNoteCalls);
    }

    /// <summary>
    /// Revisão final, item 4b: devolução assentada (Confirmada, autorizada há muito, ORPC viva) — a rodada não pede a trava
    /// nem pergunta ao add-on por ela.
    /// </summary>
    [Fact]
    public async Task Settled_return_takes_no_lock_and_makes_no_fiscal_call()
    {
        var h = await SeedIssuedAsync();
        await h.R.UpdateReturnAsync(d =>
        {
            d.InvoiceStatus = InvoiceStatus.Confirmed;
            d.NfeStatus = NfeStatus.Authorized;
            d.ChaveNFe = AccessKey;
            d.NfeProtocol = Protocol;
            d.NfeAuthorizedAt = new DateTime(2026, 1, 5);
            d.NfeStatusReason = AuthorizedText;
        });
        h.Answer(Authorized());
        var locksBefore = h.B.Lock.LockAttempts;

        await h.SyncAsync();

        Assert.Equal(0, h.B.Lock.LockAttempts - locksBefore);
        Assert.Equal((0, 0), (h.Fiscal.PurchaseCreditNoteCalls, h.Fiscal.PurchaseInvoiceCalls));
        Assert.Equal(0, h.Reader.SingleReads);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized),
            ((await h.ReturnAsync()).InvoiceStatus, (await h.ReturnAsync()).NfeStatus));
        Assert.False(h.LoggedErrors);
    }

    // ---------- emissão incerta (Review Focus 3) ----------

    [Fact]
    public async Task Uncertain_return_is_adopted_and_confirmed_in_the_same_round_without_converting()
    {
        var h = await SeedUncertainAsync();
        h.B.Lock.NonReentrant = true;
        h.Answer(Authorized());

        await h.SyncAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized, (int?)DocEntry),
            (saved.InvoiceStatus, saved.NfeStatus, saved.SapDocEntry));
        Assert.Empty(h.B.Sap.ConvertedDrafts);
        Assert.Equal(0, h.B.Sap.CreateAttempts);
        Assert.Equal((0, 0), (h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
        Assert.Equal(1, h.Fiscal.PurchaseCreditNoteCalls);
        Assert.False(h.LoggedErrors);
    }

    [Fact]
    public async Task Refused_adoption_writes_the_return_warning_once()
    {
        var h = await SeedUncertainAsync();
        var orpc = await h.R.S.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == DocEntry);
        orpc.DocTotal = 10m;
        await h.R.S.SapDb.SaveChangesAsync();

        await h.SyncAsync();
        await h.SyncAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        var prefix = string.Format(SapPurchaseInvoiceSyncService.PurchaseReturnNotAdoptedMessage, DocEntry, "");
        Assert.StartsWith(prefix, saved.SapPendingReason);
        Assert.True(saved.SapPendingReason!.Length > prefix.Length);
        // Logado uma vez só: a segunda rodada acha o mesmo texto e não alerta de novo.
        Assert.Single(h.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(prefix));
        Assert.Empty(h.B.Sap.ConvertedDrafts);
    }

    /// <summary>Revisão final, item 4a: "Atualizar situação" da devolução Pendente sem nota e com ciclo aberto adota e confirma.</summary>
    [Fact]
    public async Task Refresh_of_the_uncertain_return_adopts_and_answers_confirmed()
    {
        var h = await SeedUncertainAsync();
        h.Answer(Authorized());

        var dto = await h.Service().RefreshOneAsync(h.Key);

        Assert.Equal(("Confirmed", (int?)DocEntry), (dto.InvoiceStatus, dto.SapDocEntry));
        Assert.Empty(h.B.Sap.ConvertedDrafts);
        Assert.Equal(0, h.B.Sap.CreateAttempts);
    }

    /// <summary>Revisão final, item 4a: a recusa da adoção no "Atualizar situação" chega ao usuário e fica no documento.</summary>
    [Fact]
    public async Task Refresh_with_a_refused_adoption_reaches_the_user()
    {
        var h = await SeedUncertainAsync();
        var orpc = await h.R.S.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == DocEntry);
        orpc.DocTotal = 10m;
        await h.R.S.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAnyAsync<SiagroB1.Domain.Exceptions.DefaultException>(() => h.Service().RefreshOneAsync(h.Key));

        Assert.False(string.IsNullOrWhiteSpace(e.Message));
        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, (int?)null), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.PurchaseReturnNotAdoptedMessage, DocEntry, e.Message),
            saved.SapPendingReason);
        Assert.Empty(h.B.Sap.ConvertedDrafts);
    }

    /// <summary>A devolução nunca entra nos ramos A (Confirmado com nota) e B (Pendente com ciclo) do Terceiro.</summary>
    [Fact]
    public async Task Return_never_enters_branches_a_and_b()
    {
        var uncertain = await SeedUncertainAsync();
        var cutoff = DateTime.Now;
        await using (var db = new AppDbContext(TestDb.Options(uncertain.B.DatabaseName)))
        {
            Assert.DoesNotContain(uncertain.Key, await SapPurchaseInvoiceSyncService.PendingCandidatesQuery(db, cutoff).ToListAsync());
            Assert.Equal([uncertain.Key], await SapPurchaseInvoiceSyncService.CounterNotePendingCycleQuery(db, cutoff).ToListAsync());
        }

        var issued = await SeedIssuedAsync();
        await issued.R.UpdateReturnAsync(d => d.InvoiceStatus = InvoiceStatus.Confirmed);
        await using (var db = new AppDbContext(TestDb.Options(issued.B.DatabaseName)))
        {
            Assert.Empty(await SapPurchaseInvoiceSyncService.ConfirmedCandidatesQuery(db, issued.Key).ToListAsync());
            var row = Assert.Single(await SapPurchaseInvoiceSyncService.CounterNoteCandidatesQuery(db)
                .Where(c => c.Key == issued.Key).ToListAsync());
            Assert.Equal(SapMarketingDocument.PurchaseCreditNote, row.Kind);
        }
    }
}
