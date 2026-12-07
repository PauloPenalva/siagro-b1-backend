using System.Globalization;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta o esboço da devolução de compra (nota de crédito de entrada, <c>oPurchaseCreditNotes</c>, GAC-1226 fatia 5,
/// spec §7). Função pura. Cada linha é BASEADA na linha da nota de entrada do SAP (OPCH) e leva a retenção da origem;
/// imposto, CFOP e chave de acesso o SAP herda da origem, e a sequência da filial numera a nota.
/// </summary>
public static class SapPurchaseReturnDraftBuilder
{
    public const int PurchaseInvoiceBaseType = 18;
    public const string NoSequenceMessage = SapCounterNoteDraftBuilder.NoSequenceMessage;
    public const string BaseLineNotFoundMessage = SapPurchaseBaseLineMap.BaseLineNotFoundMessage;

    /// <summary>A linha de origem apontada pela devolução não está no documento de origem. {0} = item, {1} = número da origem.</summary>
    public const string OriginLineNotFoundMessage = "A linha de origem do item {0} não foi achada no documento de origem {1}.";

    private const int CommentsMaxLength = 254;

    private static readonly string PurchaseCreditNotes = SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseCreditNote);

    /// <summary>
    /// <c>SIAGRO {ref} DOC {n}. REF. A NF {num} DO DIA {dd/MM/yyyy}. {motivo}</c> em uma linha, cortado em 254.
    /// </summary>
    public static string Comments(string reference, string? invoiceNumber, string? originNumber, DateTime originDate, string? reason)
    {
        var text = SapSalesInvoiceDraftBuilder.Comments(reference, invoiceNumber, null);
        var number = originNumber?.Trim().TrimStart('0');
        // Sem número da origem a frase inteira sai: nunca "REF. A NF  DO DIA".
        if (!string.IsNullOrEmpty(number))
            text += $". REF. A NF {number} DO DIA " + originDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) + ".";
        var flat = string.Join(' ', (reason ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length > 0) text += " " + flat;
        return text.Length <= CommentsMaxLength ? text : text[..CommentsMaxLength];
    }

    /// <param name="returnInvoice">A devolução (Própria); transporte e pesos vêm dela.</param>
    /// <param name="orderedLines">As linhas da devolução na ordem de <see cref="SapPurchaseInvoiceDraftBuilder.Ordered"/>.</param>
    /// <param name="origin">A nota de entrada lançada no SAP.</param>
    /// <param name="baseLines">LineNum da OPCH por chave da linha de origem (<see cref="SapPurchaseBaseLineMap"/>).</param>
    /// <remarks>A utilização de cada linha é a da linha de origem (<c>PurchaseInvoiceItemOriginKey</c> em <c>origin.Items</c>),
    /// não a da devolução; a decisão de sem cobrança/retenção usa essa mesma utilização.</remarks>
    /// <param name="originWithholdingCodes">Códigos da PCH5 da origem; vazio = sem retenção.</param>
    /// <param name="originNumber">Número e data que o texto cita (Task 9 os resolve: Terceiro ou nota do produtor).</param>
    public static SapDraftRequest Build(PurchaseInvoice returnInvoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        PurchaseInvoice origin, IReadOnlyDictionary<Guid, int> baseLines, Branch branch, string reference, string? vehicleState,
        DateOnly today, IReadOnlyList<string> originWithholdingCodes, IReadOnlySet<int> freeOfChargeUsages,
        string originNumber, DateTime originDate, string? reason = null)
    {
        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");
        if (branch.SapNfSequenceCode is not { } sequenceCode)
            throw new DefaultException(string.Format(NoSequenceMessage, branch.Code));
        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");
        if (orderedLines.Count == 0)
            throw new DefaultException($"O documento {returnInvoice.InvoiceNumber} não tem itens.");
        if (origin.SapDocEntry is not { } baseEntry)
            throw new DefaultException(SapPurchaseReturnDraftMessages.OriginNotInSap);

        var lines = orderedLines.Select((item, index) =>
        {
            if (string.IsNullOrWhiteSpace(item.ItemCode))
                throw new DefaultException(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, index + 1));
            if (item.PurchaseInvoiceItemOriginKey is not { } originKey || !baseLines.TryGetValue(originKey, out var baseLine))
                throw new DefaultException(string.Format(BaseLineNotFoundMessage, item.ItemCode, origin.SapDocNum ?? baseEntry));
            // A utilização é a da linha de ORIGEM (spec §7): o SAP herda imposto e CFOP dela, e a retenção segue o mesmo valor.
            var originLine = origin.Items.FirstOrDefault(o => o.Key == originKey)
                             ?? throw new DefaultException(string.Format(OriginLineNotFoundMessage, item.ItemCode,
                                 origin.InvoiceNumber));
            if (originLine.UsageCode is not { } usage)
                throw new DefaultException(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, index + 1));
            var liable = originWithholdingCodes.Count > 0 && !freeOfChargeUsages.Contains(usage);
            return SapDraftLine.BasedWithholding(PurchaseInvoiceBaseType, baseEntry, baseLine, item.Quantity,
                branch.SapWarehouseCode, usage, originWithholdingCodes, liable);
        }).ToList();

        var docDate = SapPurchaseInvoiceDraftBuilder.Iso(today.ToDateTime(TimeOnly.MinValue));

        return new SapDraftRequest(
            DocObjectCode: PurchaseCreditNotes,
            CardCode: origin.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: docDate,
            SequenceCode: sequenceCode,
            PaymentGroupCode: null,
            Comments: Comments(reference, returnInvoice.InvoiceNumber, originNumber, originDate, reason),
            ClosingRemarks: null,
            TaxExtension: SapPurchaseInvoiceDraftBuilder.TaxExtension(returnInvoice, vehicleState),
            DocumentLines: lines,
            DocDueDate: docDate,
            // Sempre 0: baseada numa OPCH com retenção, o SAP herdaria um desconto igual à retenção (dedução dupla).
            DiscountPercent: 0m);
    }
}

internal static class SapPurchaseReturnDraftMessages
{
    public const string OriginNotInSap = "A nota de origem não está lançada no SAP.";
}
