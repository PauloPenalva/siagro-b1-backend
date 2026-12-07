using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Documento de Entrada acompanhado no SAP B1 (GAC-1226 fatia 3) e o aviso exibido nele.
///
/// O tipo do documento é só metade da regra: a filial ligada é a outra (<c>NfeIssuanceGate.IsThirdPartyEntryActiveAsync</c>).
/// Estornar, Cancelar e a sincronização não usam esta regra — decidem por <see cref="PurchaseInvoice.SapDocEntry"/>
/// preenchido, para que um documento confirmado antes de a filial ser ligada nunca seja tocado.
/// </summary>
public static class PurchaseInvoiceSapTracking
{
    /// <summary>Tamanho da coluna <see cref="PurchaseInvoice.SapPendingReason"/>.</summary>
    public const int PendingReasonMaxLength = 500;

    /// <summary>NF-e de terceiro, tipo Normal: é a nota do fornecedor que o SAP recebe como nota de entrada (OPCH).</summary>
    public static bool IsTrackedKind(PurchaseInvoice invoice) =>
        invoice.IssuerType == DocumentIssuerType.ThirdParty
        && invoice.InvoiceType == PurchaseInvoiceType.Normal
        && invoice.TaxDocumentKind == TaxDocumentKind.Nfe;

    /// <summary>
    /// Own + Normal + Nfe + <see cref="PurchaseInvoice.ProducerInvoiceKey"/>: a contra-nota do produtor. Falta o portão da
    /// filial, que é do <c>NfeIssuanceGate</c>.
    /// </summary>
    public static bool IsCounterNoteKind(PurchaseInvoice invoice) =>
        invoice.IssuerType == DocumentIssuerType.Own
        && invoice.InvoiceType == PurchaseInvoiceType.Normal
        && invoice.TaxDocumentKind == TaxDocumentKind.Nfe
        && invoice.ProducerInvoiceKey != null;

    /// <summary>
    /// Own + Return + <see cref="PurchaseInvoice.IsNfeReturn"/> + Nfe: a devolução de compra emitida no SAP (ORPC, GAC-1226
    /// fatia 5). Falta a origem com <see cref="PurchaseInvoice.SapDocEntry"/> e o portão da filial.
    /// </summary>
    public static bool IsPurchaseReturnKind(PurchaseInvoice invoice) =>
        invoice.IssuerType == DocumentIssuerType.Own
        && invoice.InvoiceType == PurchaseInvoiceType.Return
        && invoice.IsNfeReturn
        && invoice.TaxDocumentKind == TaxDocumentKind.Nfe;

    /// <summary>A origem da devolução já está no SAP (tem <see cref="PurchaseInvoice.SapDocEntry"/>). Separada para o teste de tradução.</summary>
    internal static IQueryable<PurchaseInvoice> OriginInSapQuery(IQueryable<PurchaseInvoice> invoices, Guid originKey) =>
        invoices.Where(x => x.Key == originKey && x.SapDocEntry != null);

    /// <summary>Grava o aviso (cortado no tamanho da coluna); a hora fica a da primeira detecção.</summary>
    public static void SetPending(PurchaseInvoice invoice, string reason, DateTime now)
    {
        invoice.SapPendingReason = reason.Length > PendingReasonMaxLength ? reason[..PendingReasonMaxLength] : reason;
        invoice.SapPendingAt ??= now;
    }

    public static void ClearPending(PurchaseInvoice invoice)
    {
        invoice.SapPendingReason = null;
        invoice.SapPendingAt = null;
    }
}
