using System.Linq.Expressions;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>Estado da nota fiscal de uma devolução de venda. Derivado, nunca gravado.</summary>
public enum SalesReturnTaxDocumentState { NotTracked, Pending, Processing, Rejected, Issued, Informed }

/// <summary>
/// Acompanhamento da nota da devolução de venda (GAC-1226): a devolução confirma primeiro e a nota vem depois,
/// emitida pela empresa ou informada quando o cliente a emite.
/// </summary>
public static class SalesReturnTaxDocument
{
    public const string PendingLabel = "Nota pendente";

    /// <summary>
    /// Estado da nota da devolução. NotTracked: não é devolução marcada para nota (IsNfeReturn) ou está cancelada.
    /// </summary>
    public static SalesReturnTaxDocumentState StateOf(SalesInvoice invoice)
    {
        if (!invoice.IsNfeReturn || invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            return SalesReturnTaxDocumentState.NotTracked;
        if (invoice.TaxDocumentIssuedByThirdParty) return SalesReturnTaxDocumentState.Informed;
        return invoice.NfeStatus switch
        {
            NfeStatus.Authorized => SalesReturnTaxDocumentState.Issued,
            NfeStatus.Processing => SalesReturnTaxDocumentState.Processing,
            NfeStatus.Rejected or NfeStatus.Denied => SalesReturnTaxDocumentState.Rejected,
            _ => SalesReturnTaxDocumentState.Pending,
        };
    }

    /// <summary>Nota pendente: Pendente ou Rejeitada, com a devolução já confirmada.</summary>
    public static bool IsPending(SalesInvoice invoice) =>
        invoice.InvoiceStatus == InvoiceStatus.Confirmed
        && StateOf(invoice) is SalesReturnTaxDocumentState.Pending or SalesReturnTaxDocumentState.Rejected;

    /// <summary>Mesmo critério de <see cref="IsPending"/> como expressão traduzível para SQL (relatório e listas).</summary>
    public static Expression<Func<SalesInvoice, bool>> PendingExpression { get; } = i =>
        i.IsNfeReturn
        && i.InvoiceStatus == InvoiceStatus.Confirmed
        && !i.TaxDocumentIssuedByThirdParty
        && i.NfeStatus != NfeStatus.Authorized
        && i.NfeStatus != NfeStatus.Processing;
}
