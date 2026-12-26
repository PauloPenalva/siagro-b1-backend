using Microsoft.EntityFrameworkCore.ChangeTracking;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Trava dos campos da nota de entrada do SAP no Documento de Entrada (GAC-1226 fatia 3): só o servidor os grava — o
/// lançamento no Confirmar, a adoção e a sincronização. O corpo do POST e do PATCH/PUT nunca, no cabeçalho nem na linha.
/// Espelho da parte SAP de <c>SalesInvoiceNfeLock</c>.
/// </summary>
public static class PurchaseInvoiceSapLock
{
    private static readonly string[] HeaderFields =
    [
        nameof(PurchaseInvoice.SapDraftEntry), nameof(PurchaseInvoice.SapDocEntry), nameof(PurchaseInvoice.SapDocNum),
        nameof(PurchaseInvoice.SapAdopted), nameof(PurchaseInvoice.SapPendingReason), nameof(PurchaseInvoice.SapPendingAt), nameof(PurchaseInvoice.SapWithheldAmount),
    ];

    private static readonly string[] LineFields = [nameof(PurchaseInvoiceItem.SapTaxCode)];

    /// <summary>Contra-nota do produtor que já tem nota no SAP: o SAP é quem corrige ou cancela, o Siagro acompanha.</summary>
    public const string CounterNoteInSapMessage =
        "A contra-nota deste documento já existe no SAP: corrija ou cancele a nota no SAP e o Siagro acompanha pela sincronização.";

    /// <summary>Devolução de compra que já tem nota no SAP (ORPC, fatia 5): mesma regra da contra-nota, texto próprio.</summary>
    public const string PurchaseReturnInSapMessage =
        "A devolução deste documento já existe no SAP: corrija ou cancele a nota no SAP e o Siagro acompanha pela sincronização.";

    /// <summary>
    /// Own + <see cref="PurchaseInvoice.SapDocEntry"/> preenchido (a contra-nota ou a devolução de compra emitida pelo SAP), em qualquer
    /// <c>NfeStatus</c>. O Terceiro da fatia 3 não passa aqui; a contra-nota sem nota no SAP segue editável.
    /// </summary>
    public static void EnsureNoCounterNoteInSap(PurchaseInvoice invoice) => EnsureNoCounterNoteInSap(invoice, invoice.SapDocEntry);

    /// <param name="storedSapDocEntry">O valor gravado (original) de <see cref="PurchaseInvoice.SapDocEntry"/>: o PATCH pode ter
    /// mexido na entidade rastreada.</param>
    public static void EnsureNoCounterNoteInSap(PurchaseInvoice invoice, object? storedSapDocEntry)
    {
        if (invoice.IssuerType == DocumentIssuerType.Own && storedSapDocEntry is not null)
            throw new DefaultException(PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice)
                ? PurchaseReturnInSapMessage
                : CounterNoteInSapMessage);
    }

    /// <summary>Documento adotado (GAC-1226 A2): o Siagro nunca cancela no SAP a nota que não lançou.</summary>
    public const string AdoptedCancelMessage =
        "Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha.";

    /// <summary>Recusa cancelar o documento adotado, ou a nota dele no SAP. Estornar é permitido: desfaz só no Siagro.</summary>
    public static void EnsureNotAdopted(PurchaseInvoice invoice)
    {
        if (invoice.SapAdopted)
            throw new DefaultException(AdoptedCancelMessage);
    }

    /// <summary>Criação: o documento nunca nasce lançado no SAP, venha o que vier no corpo.</summary>
    public static void ResetSapFields(PurchaseInvoice invoice)
    {
        ClearHeader(invoice);
        foreach (var item in invoice.Items)
            ResetSapLineFields(item);
    }

    /// <summary>Linha nova (POST da linha): o código de imposto do SAP só é lido depois do lançamento, nunca vem do corpo.</summary>
    public static void ResetSapLineFields(PurchaseInvoiceItem item) => item.SapTaxCode = null;

    /// <summary>PATCH/PUT: os campos do cabeçalho voltam ao gravado.</summary>
    public static void RestoreSapFields(EntityEntry<PurchaseInvoice> entry) => NfeLockRules.Restore(entry, HeaderFields);

    /// <summary>PATCH/PUT da linha: o código de imposto lido do SAP volta ao gravado.</summary>
    public static void RestoreSapLineFields(EntityEntry<PurchaseInvoiceItem> entry) => NfeLockRules.Restore(entry, LineFields);

    /// <summary>
    /// Estorno/cancelamento da nota no SAP: o documento deixa de apontar a nota e o esboço, perde o aviso, e as linhas
    /// perdem o imposto que veio do SAP (código, CFOP, CSTs e base/alíquota/valor de ICMS, PIS e COFINS). Quantidade,
    /// preço e o restante da linha são do Siagro e ficam.
    /// </summary>
    public static void ClearSapDocument(PurchaseInvoice invoice, IEnumerable<PurchaseInvoiceItem> lines)
    {
        ClearHeader(invoice);

        foreach (var line in lines)
        {
            line.SapTaxCode = null;
            line.Cfop = null;
            line.CstIcms = null;
            line.IcmsBase = 0m;
            line.IcmsRate = 0m;
            line.IcmsValue = 0m;
            line.CstPis = null;
            line.PisBase = 0m;
            line.PisRate = 0m;
            line.PisValue = 0m;
            line.CstCofins = null;
            line.CofinsBase = 0m;
            line.CofinsRate = 0m;
            line.CofinsValue = 0m;
        }
    }

    private static void ClearHeader(PurchaseInvoice invoice)
    {
        invoice.SapDraftEntry = null;
        invoice.SapDocEntry = null;
        invoice.SapDocNum = null;
        invoice.SapAdopted = false;
        invoice.SapPendingReason = null;
        invoice.SapPendingAt = null;
        invoice.SapWithheldAmount = null;
    }
}
