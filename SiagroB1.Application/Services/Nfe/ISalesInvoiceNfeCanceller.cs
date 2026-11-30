using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>
/// "Cancelar NF-e" do documento de saída, nos dois modos (GAC-1226): em STANDALONE o Siagro envia o evento à SEFAZ
/// (<see cref="SefazSalesInvoiceNfeCanceller"/>); em SAPB1 com a API do TaxPlus o Siagro pede o cancelamento ao add-on
/// fiscal e, com a SEFAZ confirmando, cancela a nota no SAP (<c>SapSalesInvoiceCancelService</c>).
/// </summary>
public interface ISalesInvoiceNfeCanceller
{
    Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName);
}

/// <summary>STANDALONE: só delega ao serviço de cancelamento de sempre, sem mudar nada do comportamento.</summary>
public class SefazSalesInvoiceNfeCanceller(SalesInvoicesNfeCancelService inner) : ISalesInvoiceNfeCanceller
{
    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName) =>
        inner.ExecuteAsync(key, justification, userName);
}

/// <summary>
/// SAPB1 sem a API do TaxPlus (InvOne ou nenhum add-on): o Siagro não tem como pedir o cancelamento da NF-e. A nota é
/// cancelada no SAP e a sincronização acompanha.
/// </summary>
public class UnavailableSalesInvoiceNfeCanceller : ISalesInvoiceNfeCanceller
{
    public const string Message =
        "O cancelamento pelo Siagro exige a API do TaxPlus configurada. Cancele a NF-e e a nota no SAP.";

    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName) =>
        throw new DefaultException(Message);
}
