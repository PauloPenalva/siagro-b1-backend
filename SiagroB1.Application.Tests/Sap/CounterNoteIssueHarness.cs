using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da contra-nota em SAPB1 (GAC-1226 fatia 4, Task 9): o cenário da contra-nota
/// (<see cref="CounterNoteSapScenario"/>) com a nota do produtor de 1 KG × R$ 125,00 (os valores da sondagem no SAP de
/// teste), a contra-nota gerada pelo "Gerar contra-nota" com a retenção E008,E009,E010 escolhida e o SAP programado: o
/// esboço volta <c>DocTotal</c> 122,96 e <c>WTAmount</c> 2,04; a efetivação grava a OPCH 139138 (NF 198247 série "1")
/// com a linha e a PCH5 (E008 1,65 + E009 0,25 + E010 0,14).
/// </summary>
internal sealed class CounterNoteIssueHarness
{
    public const int DraftEntry = 131500;
    public const int DocEntry = 139138;
    public const int DocNum = 7001;
    public const int Serial = 198247;
    public const int SecondDraftEntry = 131501;
    public const int SecondDocEntry = 139139;
    public const int SecondDocNum = 7002;
    public const string Withholding = "E008,E009,E010";
    public const decimal DocTotal = 122.96m;
    public const decimal WithheldTotal = 2.04m;

    private CounterNoteIssueHarness(CounterNoteSapScenario s, Guid noteKey)
    {
        S = s;
        NoteKey = noteKey;
    }

    public CounterNoteSapScenario S { get; }
    public PurchaseInvoiceSapScenario B => S.Base;
    public FakeSapServiceLayerClient Sap => B.Sap;
    public Guid NoteKey { get; }

    /// <summary>Chave da NF-e do produtor (vai em <c>U_ChaveAcesso</c> da OPCH).</summary>
    public string ProducerAccessKey { get; private set; } = string.Empty;

    /// <param name="realClock">Relógio na hora real: os pedidos são gravados com <c>DateTime.Now</c> e o tempo mínimo compara com ele.</param>
    public static async Task<CounterNoteIssueHarness> CreateAsync(bool realClock = false)
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        if (realClock)
            s.Base.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await s.UpdateProducerAsync(p => p.Items.Single().Quantity = 1m);
        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");
        s.Db.Context.ChangeTracker.Clear();

        var h = new CounterNoteIssueHarness(s, created.Key);
        await h.UpdateNoteAsync(n => n.SapWithholdingCodes = Withholding);
        h.ProducerAccessKey = (await s.LoadAsync(s.ProducerKey)).ChaveNFe!;
        h.ProgramPosting(DraftEntry, DocEntry, DocNum);
        return h;
    }

    /// <summary>
    /// A próxima criação devolve o esboço <paramref name="draftEntry"/> (<paramref name="docTotal"/> + 2,04 retidos) e a
    /// efetivação dele grava a OPCH <paramref name="docEntry"/> com a linha e a PCH5.
    /// </summary>
    public void ProgramPosting(int draftEntry, int docEntry, int docNum, decimal docTotal = DocTotal)
    {
        Sap.NextDraft = new SapDocumentResult(draftEntry, null, docTotal, null, null,
            [new SapDocumentLineResult(null, null, 125m)], WTAmount: WithheldTotal);
        Sap.PurchaseInvoiceAfterConvert = new SapDocumentResult(docEntry, docNum, DocTotal, Serial, "1", [],
            WTAmount: WithheldTotal);
        Sap.BeforeConvert = draft =>
        {
            AddNote(docEntry, docNum, draft);
            S.SapDb.SaveChanges();
        };
    }

    /// <summary>A contra-nota em OPCH (viva, da sequência 44, com a chave do produtor), a linha em PCH1/PCH4 e a PCH5.</summary>
    public void AddNote(int docEntry, int docNum, int? draftKey)
    {
        S.SapDb.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = docEntry, DocNum = docNum, DocDate = new DateTime(2026, 12, 1), CardCode = PurchaseNfeTestSeed.Supplier,
            Canceled = "N", Serial = Serial, SeriesStr = "1", Model = SapPurchaseInvoiceReader.NfeModel, DraftKey = draftKey,
            DocTotal = DocTotal, WithheldTotal = WithheldTotal, AccessKey = ProducerAccessKey,
            SequenceCode = CounterNoteSapScenario.SequenceCode,
        });
        B.AddLine(docEntry, 0, "TRIGO", 125m, quantity: 1m);
        S.SapDb.SapPurchaseInvoiceWithholdings.AddRange(
            new SapPurchaseInvoiceWithholding { AbsEntry = docEntry, LineNum = 0, WTCode = "E008", WTAmnt = 1.65m },
            new SapPurchaseInvoiceWithholding { AbsEntry = docEntry, LineNum = 1, WTCode = "E009", WTAmnt = 0.25m },
            new SapPurchaseInvoiceWithholding { AbsEntry = docEntry, LineNum = 2, WTCode = "E010", WTAmnt = 0.14m });
    }

    public SapCounterNoteIssueService Service(IUnitOfWork? db = null, SapPurchaseInvoiceReader? reader = null,
        SapCounterNoteStatusApplier? applier = null) =>
        new(db ?? B.Counting, TaxTestServices.IssuanceGate(S.Db, "SAPB1"), Sap, B.Log, B.Options,
            reader ?? new SapPurchaseInvoiceReader(S.SapDb), B.Lock, B.Clock,
            NullLogger<SapCounterNoteIssueService>.Instance, new SapInvoiceDraftKeyLookup(S.SapDb), applier);

    /// <summary>Nova requisição: nada rastreado da anterior.</summary>
    public void NewRequest() => S.Db.Context.ChangeTracker.Clear();

    public Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> IssueAsync(IUnitOfWork? db = null) =>
        Service(db).IssueAsync(NoteKey, "tester", null);

    public Task<PurchaseInvoice> NoteAsync() => S.LoadAsync(NoteKey);

    public async Task UpdateNoteAsync(Action<PurchaseInvoice> change)
    {
        var note = await S.Db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == NoteKey);
        change(note);
        await S.Db.SaveChangesAsync();
        S.Db.Context.ChangeTracker.Clear();
    }

    public async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        S.Db.Context.ChangeTracker.Clear();
        return await S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == NoteKey).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    /// <summary>
    /// O retorno da NF-e (Task 11a) com a fonte fiscal e o leitor dados, sobre a unidade de trabalho do cenário ou a
    /// <paramref name="unitOfWork"/> dada (ex.: uma com interceptor plugado).
    /// </summary>
    public SapCounterNoteStatusApplier Applier(ISapFiscalDocumentSource fiscal, SapPurchaseInvoiceReader? reader = null,
        UnitOfWork? unitOfWork = null)
    {
        var db = unitOfWork ?? S.Db;
        var erp = B.Service();
        var confirm = TaxTestServices.PurchaseConfirm(db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: erp,
            issuanceGate: TaxTestServices.IssuanceGate(db, "SAPB1"));
        return new SapCounterNoteStatusApplier(db, reader ?? new SapPurchaseInvoiceReader(S.SapDb), fiscal, B.Log,
            new PurchaseInvoiceNfeResultHandler(db, confirm, NullLogger<PurchaseInvoiceNfeResultHandler>.Instance),
            new PurchaseInvoicesCancelService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()), erp: erp),
            B.Clock, NullLogger<SapCounterNoteStatusApplier>.Instance);
    }

    /// <summary>Unidade de trabalho cuja gravação cai (a nota já está no SAP).</summary>
    public sealed class FailingSaveUnitOfWork(UnitOfWork inner) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();
        public Task SaveChangesAsync() => throw new InvalidOperationException("queda no SaveChanges");
    }
}
