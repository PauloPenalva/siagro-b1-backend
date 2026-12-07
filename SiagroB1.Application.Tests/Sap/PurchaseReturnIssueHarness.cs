using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Emitir NF-e" da devolução de compra em SAPB1 (GAC-1226 fatia 5, Task 9): o cenário da devolução
/// (<see cref="PurchaseReturnSapScenario"/>) com a devolução de 40 KG × R$ 1,25 (R$ 50,00) criada pelo "Devolver" a
/// partir do Terceiro (ou da contra-nota) e o SAP programado: o esboço volta <c>DocTotal</c> 49,90 e <c>WTAmount</c> 0,10;
/// a efetivação grava a ORPC 1687 (NF 198257 série "1") com a linha (RPC1/RPC4) e a RPC5 (E009 0,10).
/// </summary>
internal sealed class PurchaseReturnIssueHarness
{
    public const int DraftEntry = 131600;
    public const int DocEntry = 1687;
    public const int Serial = 198257;
    public const int SecondDraftEntry = 131601;
    public const int SecondDocEntry = 1688;
    public const decimal Quantity = 40m;
    public const decimal DocTotal = 49.90m;
    public const decimal WithheldTotal = 0.10m;
    public const string Reason = "Produto fora do padrão.";

    private PurchaseReturnIssueHarness(PurchaseReturnSapScenario s, Guid returnKey)
    {
        S = s;
        ReturnKey = returnKey;
    }

    public PurchaseReturnSapScenario S { get; }
    public PurchaseInvoiceSapScenario B => S.CounterNote.Base;
    public FakeSapServiceLayerClient Sap => B.Sap;
    public Guid ReturnKey { get; }

    /// <summary>Quantidade devolvida (40 por padrão) e o total da linha (× R$ 1,25).</summary>
    public decimal ReturnQuantity { get; private init; } = Quantity;
    public decimal LineTotal => ReturnQuantity * 1.25m;
    public decimal NoteTotal => LineTotal - WithheldTotal;

    /// <param name="fromCounterNote">Devolução da contra-nota (senão, do Terceiro do cerealista).</param>
    /// <param name="realClock">Relógio na hora real: os pedidos são gravados com <c>DateTime.Now</c>.</param>
    /// <param name="quantity">Quantidade devolvida (até 100, o comprado).</param>
    public static async Task<PurchaseReturnIssueHarness> CreateAsync(bool fromCounterNote = false, bool realClock = false,
        decimal quantity = Quantity)
    {
        var s = await PurchaseReturnSapScenario.CreateAsync();
        if (realClock)
            s.CounterNote.Base.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var origin = await s.LoadAsync(fromCounterNote ? s.CounterNoteKey : s.ThirdPartyKey);
        var created = await s.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, quantity, Reason), "tester");
        s.Db.Context.ChangeTracker.Clear();

        var h = new PurchaseReturnIssueHarness(s, created.Key) { ReturnQuantity = quantity };
        h.ProgramPosting(DraftEntry, DocEntry);
        return h;
    }

    /// <summary>A próxima criação devolve o esboço <paramref name="draftEntry"/>; a efetivação dele grava a ORPC <paramref name="docEntry"/>.</summary>
    public void ProgramPosting(int draftEntry, int docEntry, decimal? docTotal = null)
    {
        Sap.NextDraft = new SapDocumentResult(draftEntry, null, docTotal ?? NoteTotal, null, null,
            [new SapDocumentLineResult(null, null, LineTotal)], WTAmount: WithheldTotal);
        Sap.PurchaseCreditNoteAfterConvert = new SapDocumentResult(docEntry, docEntry, NoteTotal, Serial, "1", [],
            WTAmount: WithheldTotal);
        Sap.BeforeConvert = draft =>
        {
            AddCreditNote(docEntry, draft);
            S.SapDb.SaveChanges();
        };
    }

    /// <summary>A ORPC viva da sequência 44 baseada na OPCH de origem, a linha em RPC1/RPC4 e a RPC5.</summary>
    public void AddCreditNote(int docEntry, int? draftKey, string cardCode = PurchaseReturnSapScenario.Cerealist)
    {
        var sap = S.SapDb;
        sap.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote
        {
            DocEntry = docEntry, DocNum = docEntry, DocDate = new DateTime(2026, 12, 1), CardCode = cardCode,
            Canceled = "N", Serial = Serial, SeriesStr = "1", Model = SapPurchaseInvoiceReader.NfeModel, DraftKey = draftKey,
            DocTotal = NoteTotal, WithheldTotal = WithheldTotal, SequenceCode = CounterNoteSapScenario.SequenceCode,
        });
        sap.SapPurchaseCreditNoteLines.Add(new SapPurchaseCreditNoteLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = PurchaseReturnSapScenario.Item, Quantity = ReturnQuantity, LineTotal = LineTotal,
            TaxCode = "5202-F01", CfopCode = "5202", CstCode = "0.00", CstPis = "50", CstCofins = "50",
            Usage = PurchaseReturnSapScenario.Usage, BaseType = 18, BaseEntry = PurchaseReturnSapScenario.ThirdPartyDocEntry,
            BaseLine = 0,
        });
        sap.SapPurchaseCreditNoteLineTaxes.AddRange(
            new SapPurchaseCreditNoteLineTax { DocEntry = docEntry, LineNum = 0, StaType = 1, StaCode = "1", TaxRate = 12m, BaseSum = LineTotal, TaxSum = decimal.Round(LineTotal * 0.12m, 2) },
            new SapPurchaseCreditNoteLineTax { DocEntry = docEntry, LineNum = 0, StaType = 2, StaCode = "2", TaxRate = 1.65m, BaseSum = LineTotal, TaxSum = decimal.Round(LineTotal * 0.0165m, 2) },
            new SapPurchaseCreditNoteLineTax { DocEntry = docEntry, LineNum = 0, StaType = 3, StaCode = "3", TaxRate = 7.6m, BaseSum = LineTotal, TaxSum = decimal.Round(LineTotal * 0.076m, 2) });
        sap.SapPurchaseCreditNoteWithholdings.Add(new SapPurchaseCreditNoteWithholding
            { AbsEntry = docEntry, LineNum = 0, WTCode = "E009", WTAmnt = WithheldTotal });
    }

    public SapPurchaseReturnIssueService Service(IUnitOfWork? db = null, SapPurchaseInvoiceReader? reader = null,
        SapCounterNoteStatusApplier? applier = null)
    {
        var realReader = reader ?? new SapPurchaseInvoiceReader(S.SapDb);
        return new SapPurchaseReturnIssueService(db ?? B.Counting, TaxTestServices.IssuanceGate(S.Db, "SAPB1"), Sap, B.Log,
            B.Options, realReader, B.Lock, B.Clock, NullLogger<SapPurchaseReturnIssueService>.Instance,
            new SapPurchaseReturnBalance(S.Db, realReader, NullLogger<SapPurchaseReturnBalance>.Instance),
            new SapInvoiceDraftKeyLookup(S.SapDb), applier);
    }

    /// <summary>O retorno da NF-e com a fonte fiscal e o leitor dados, como o da contra-nota.</summary>
    public SapCounterNoteStatusApplier Applier(ISapFiscalDocumentSource fiscal, SapPurchaseInvoiceReader? reader = null)
    {
        var db = S.Db;
        var erp = B.Service();
        var confirm = TaxTestServices.PurchaseConfirm(db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: erp,
            issuanceGate: TaxTestServices.IssuanceGate(db, "SAPB1"));
        return new SapCounterNoteStatusApplier(db, reader ?? new SapPurchaseInvoiceReader(S.SapDb), fiscal, B.Log,
            new PurchaseInvoiceNfeResultHandler(db, confirm, NullLogger<PurchaseInvoiceNfeResultHandler>.Instance),
            new PurchaseInvoicesCancelService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()), erp: erp),
            B.Clock, NullLogger<SapCounterNoteStatusApplier>.Instance);
    }

    /// <summary>Nova requisição: nada rastreado da anterior.</summary>
    public void NewRequest() => S.Db.Context.ChangeTracker.Clear();

    public Task<NfeIssueOutcomeDto> IssueAsync(IUnitOfWork? db = null, SapPurchaseInvoiceReader? reader = null) =>
        Service(db, reader).IssueAsync(ReturnKey, "tester");

    public Task<PurchaseInvoice> ReturnAsync() => S.LoadAsync(ReturnKey);

    public Task UpdateReturnAsync(Action<PurchaseInvoice> change) => S.UpdateAsync(ReturnKey, change);

    public async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        S.Db.Context.ChangeTracker.Clear();
        return await S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == ReturnKey).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    /// <summary>O esboço aberto como a busca pela referência o devolve.</summary>
    public static SapDocumentResult OpenDraft(int draftEntry) =>
        new(draftEntry, null, DocTotal, null, null, [new SapDocumentLineResult(null, null, 50m)], WTAmount: WithheldTotal);
}
