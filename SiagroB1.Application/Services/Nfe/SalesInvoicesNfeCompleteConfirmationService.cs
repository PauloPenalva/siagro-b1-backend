using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>"Concluir confirmação": refaz a confirmação de um documento de saída com NF-e já autorizada.</summary>
public class SalesInvoicesNfeCompleteConfirmationService(IUnitOfWork db, SalesInvoiceNfeResultHandler resultHandler)
    : NfeCompleteConfirmationServiceBase<SalesInvoice>(new SalesInvoiceNfeStore(db), resultHandler)
{
    /// <summary>
    /// Devolução marcada para nota já Confirmada cuja contabilização na autorização da NF-e falhou (GAC-1226): o erro
    /// ficou em <c>NfeConfirmationError</c> e "Concluir confirmação" lança de novo.
    /// </summary>
    protected override bool HasPendingCompletion(SalesInvoice document) =>
        document.IsNfeReturn && document.InvoiceStatus == InvoiceStatus.Confirmed && document.NfeConfirmationError is not null;
}
