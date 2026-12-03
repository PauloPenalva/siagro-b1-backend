using System.Globalization;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta o esboço da contra-nota do produtor (A/P invoice <c>oPurchaseInvoices</c>, GAC-1226 fatia 4, spec §7). Função
/// pura. Diferente da nota de entrada de terceiro, a nota é NOSSA: o SAP numera pela sequência da filial
/// (<c>SequenceCode</c>) e a NF-e é emitida depois pelo add-on; a chave do produtor vai em <c>U_ChaveAcesso</c> e a
/// retenção vai por linha (<c>WithholdingTaxLines</c>). Quem garante retenção escolhida e utilização é a Task 9, antes.
/// </summary>
public static class SapCounterNoteDraftBuilder
{
    public const string NoSequenceMessage = "A filial {0} está sem a sequência de nota fiscal do SAP.";

    private const int CommentsMaxLength = 254;

    private static readonly string PurchaseInvoices = SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseInvoice);

    /// <summary>
    /// <c>SIAGRO {ref} DOC {n}. REF. A NF {num} DO DIA {dd/MM/yyyy}.</c>; a referência vem primeiro e o que passar de 254
    /// caracteres perde o final.
    /// </summary>
    public static string Comments(string reference, string? invoiceNumber, string? producerNumber, DateTime producerIssueDate)
    {
        var text = SapSalesInvoiceDraftBuilder.Comments(reference, invoiceNumber, null)
                   + $". REF. A NF {producerNumber?.Trim().TrimStart('0')} DO DIA "
                   + producerIssueDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) + ".";
        return text.Length <= CommentsMaxLength ? text : text[..CommentsMaxLength];
    }

    /// <param name="note">A contra-nota (Própria).</param>
    /// <param name="orderedLines">As linhas na ordem de <see cref="SapPurchaseInvoiceDraftBuilder.Ordered"/>.</param>
    /// <param name="producer">A nota do produtor (Terceiro) que a contra-nota referencia.</param>
    /// <param name="freeOfChargeUsages">Utilizações sem cobrança: a linha não sofre retenção.</param>
    public static SapDraftRequest Build(PurchaseInvoice note, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        PurchaseInvoice producer, Branch branch, string reference, string? vehicleState, DateOnly today,
        IReadOnlySet<int> freeOfChargeUsages)
    {
        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");
        if (branch.SapNfSequenceCode is not { } sequenceCode)
            throw new DefaultException(string.Format(NoSequenceMessage, branch.Code));
        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");
        if (orderedLines.Count == 0)
            throw new DefaultException($"O documento {note.InvoiceNumber} não tem itens.");
        if (producer.IssueDate is not { } producerIssueDate)
            throw new DefaultException("A nota do produtor está sem data.");

        var accessKey = string.Concat((producer.ChaveNFe ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
        if (accessKey.Length == 0)
            throw new DefaultException(SapPurchaseInvoicePostingRules.MissingTaxDocumentMessage);

        var none = PurchaseInvoiceSapWithholding.IsNone(note.SapWithholdingCodes);
        var codes = PurchaseInvoiceSapWithholding.Codes(note.SapWithholdingCodes);

        var lines = orderedLines.Select((item, index) =>
        {
            if (string.IsNullOrWhiteSpace(item.ItemCode) || item.UsageCode is not { } usage)
                throw new DefaultException(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, index + 1));
            var liable = !none && !freeOfChargeUsages.Contains(usage);
            return SapDraftLine.PricedWithholding(item.ItemCode.Trim(), item.Quantity, item.UnitPrice,
                branch.SapWarehouseCode, usage, codes, liable);
        }).ToList();

        var docDate = SapPurchaseInvoiceDraftBuilder.Iso(today.ToDateTime(TimeOnly.MinValue));

        return new SapDraftRequest(
            DocObjectCode: PurchaseInvoices,
            CardCode: note.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: docDate,
            SequenceCode: sequenceCode,
            PaymentGroupCode: note.PaymentConditionCode,
            Comments: Comments(reference, note.InvoiceNumber, producer.TaxDocumentNumber, producerIssueDate),
            ClosingRemarks: null,
            TaxExtension: SapPurchaseInvoiceDraftBuilder.TaxExtension(note, vehicleState),
            DocumentLines: lines,
            TaxDate: SapPurchaseInvoiceDraftBuilder.Iso(producerIssueDate),
            DocDueDate: note.PaymentConditionCode is null ? docDate : null,
            UserFields: new Dictionary<string, object> { ["U_ChaveAcesso"] = accessKey });
    }
}
