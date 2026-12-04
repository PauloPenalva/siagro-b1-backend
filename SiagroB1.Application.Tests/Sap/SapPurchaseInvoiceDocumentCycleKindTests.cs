using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 5, Task 3: o ciclo da nota de entrada no SAP parametrizado pelo tipo do documento. Com
/// <see cref="SapMarketingDocument.PurchaseCreditNote"/> o ciclo grava pedidos <c>PurchaseReturn</c>, procura o esboço
/// como devolução de compra, relê em ORPC (não em OPCH) e cancela a devolução.
/// </summary>
public class SapPurchaseInvoiceDocumentCycleKindTests
{
    private const int DraftEntry = 131700;
    private const int ReturnDocEntry = 140500;

    private static readonly SapPurchaseInvoiceCycleTexts Texts = new("não confirmou", "sem esboço", "criação incerta",
        "não gravou", "nota cancelada", "exclusão recusada", "sem nota viva", "cancelamento incerto");

    private static SapPurchaseInvoiceDocumentCycle Cycle(PurchaseInvoiceSapScenario s) =>
        new(s.Db, s.Sap, s.Log, s.Options, new SapPurchaseInvoiceReader(s.SapDb), s.Clock, NullLogger.Instance, null, Texts,
            SapMarketingDocument.PurchaseCreditNote);

    private static SapDraftRequest Draft() =>
        new(SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseCreditNote), PurchaseNfeTestSeed.Supplier, 3, "2026-12-04", -2, null,
            "SIAGRO", null, null, [new SapDraftLine("SOJA", 1m, 1500m, "01", 9)]);

    [Fact]
    public async Task CreateDraft_with_purchase_credit_note_kind_logs_purchase_return_request()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        s.Sap.NextDraft = new SapDocumentResult(DraftEntry, null, 1500m, null, null, []);
        var invoice = await s.LoadAsync();
        var cycle = Cycle(s);

        var entry = await cycle.CreateDraftAsync(cycle.TargetOf(invoice), Draft(), _ => null, "REF-RPC-1", "tester");

        Assert.Equal(DraftEntry, entry);
        var create = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CreateDraft);
        Assert.Equal(SapRequestDocumentType.PurchaseReturn, create.DocumentType);
        Assert.Equal(SapMarketingDocument.PurchaseCreditNote, cycle.TargetOf(invoice).Kind);
    }

    [Fact]
    public async Task ProbePreviousAttempt_finds_draft_as_purchase_credit_note_and_rereads_in_orpc()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "REF-RPC-2", "tester",
            SapRequestDocumentType.PurchaseReturn);
        s.Sap.PurchaseCreditNoteDraftByReference = new SapDocumentResult(DraftEntry, null, 1500m, null, null, []);
        s.Sap.PurchaseCreditNoteByReference = new SapDocumentResult(ReturnDocEntry, 8001, 1500m, null, null, []);
        // Mesmo DocEntry nas duas tabelas: em OPCH cancelada, em ORPC viva — só a releitura em ORPC acha a nota viva.
        s.AddNote(ReturnDocEntry, 5999, canceled: "Y");
        s.SapDb.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote
        {
            DocEntry = ReturnDocEntry, DocNum = 8001, DocDate = new DateTime(2026, 12, 4),
            CardCode = PurchaseNfeTestSeed.Supplier, Canceled = "N", DraftKey = DraftEntry, DocTotal = 1500m,
        });
        await s.SapDb.SaveChangesAsync();

        var attempt = await Cycle(s).ProbePreviousAttemptAsync(await s.LoadAsync());

        Assert.NotNull(attempt);
        Assert.Equal(["REF-RPC-2"], s.Sap.PurchaseCreditNoteDraftLookups);
        Assert.Equal(DraftEntry, attempt.DraftEntry);
        Assert.Equal(ReturnDocEntry, attempt.LiveNote?.DocEntry);
        Assert.Equal(8001, attempt.LiveNote?.DocNum);
    }

    [Fact]
    public async Task CancelNote_cancels_purchase_credit_note_and_logs_purchase_return()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await s.UpdateAsync(i => i.SapDocEntry = ReturnDocEntry);

        await Cycle(s).CancelNoteAsync(await s.LoadAsync(), "tester");

        Assert.Equal([ReturnDocEntry], s.Sap.CancelledPurchaseCreditNotes);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        var cancel = Assert.Single(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
        Assert.Equal(SapRequestDocumentType.PurchaseReturn, cancel.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, cancel.Status);
    }
}
