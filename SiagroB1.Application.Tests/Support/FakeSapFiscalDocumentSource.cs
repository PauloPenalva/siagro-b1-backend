using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// Fonte fiscal do SAP programável para a nota de entrada (contra-nota, GAC-1226 fatia 4): a situação de cada OPCH por
/// DocEntry, se a fonte responde por nota de entrada e quantas vezes foi perguntada. Nota de saída: nada.
/// </summary>
public sealed class FakeSapFiscalDocumentSource : ISapFiscalDocumentSource
{
    /// <summary>Situação de cada nota de entrada, por DocEntry de OPCH (sem entrada = sem informação).</summary>
    public Dictionary<int, SapFiscalDocumentInfo> PurchaseInvoiceInfos { get; } = [];

    /// <summary>Situação de cada nota de crédito de fornecedor, por DocEntry de ORPC (sem entrada = sem informação).</summary>
    public Dictionary<int, SapFiscalDocumentInfo> PurchaseCreditNoteInfos { get; } = [];

    /// <summary>A fonte responde por nota de crédito de fornecedor (TaxPlus: true).</summary>
    public bool KnowsPurchaseCreditNotes { get; set; } = true;

    public int PurchaseCreditNoteCalls { get; private set; }

    /// <summary>A fonte responde por nota de entrada (TaxPlus: true; InvOne/nenhum: false).</summary>
    public bool KnowsPurchaseInvoices { get; set; } = true;

    /// <summary>Uma chamada por nota (TaxPlus: true).</summary>
    public bool QueriesPerDocument { get; set; } = true;

    public int PurchaseInvoiceCalls { get; private set; }

    public bool IsAvailable => true;

    public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());

    public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
            new Dictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>());

    public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> purchaseInvoices, CancellationToken ct = default)
    {
        PurchaseInvoiceCalls++;
        IReadOnlyDictionary<int, SapFiscalDocumentInfo> result = purchaseInvoices
            .Where(r => PurchaseInvoiceInfos.ContainsKey(r.DocEntry))
            .ToDictionary(r => r.DocEntry, r => PurchaseInvoiceInfos[r.DocEntry]);
        return Task.FromResult(result);
    }

    public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseCreditNotesAsync(
        IReadOnlyCollection<SapInvoiceRef> creditNotes, CancellationToken ct = default)
    {
        PurchaseCreditNoteCalls++;
        IReadOnlyDictionary<int, SapFiscalDocumentInfo> result = creditNotes
            .Where(r => PurchaseCreditNoteInfos.ContainsKey(r.DocEntry))
            .ToDictionary(r => r.DocEntry, r => PurchaseCreditNoteInfos[r.DocEntry]);
        return Task.FromResult(result);
    }
}
