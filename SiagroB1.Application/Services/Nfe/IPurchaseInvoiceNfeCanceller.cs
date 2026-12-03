using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>
/// "Cancelar NF-e" do Documento de Entrada, nos dois modos (GAC-1226 fatia 4): em STANDALONE o Siagro envia o evento à
/// SEFAZ (<see cref="SefazPurchaseInvoiceNfeCanceller"/>); em SAPB1 com a API do TaxPlus só a contra-nota emitida pelo SAP
/// é cancelada, pelo TaxPlus e depois a nota de entrada no SAP (<c>SapPurchaseInvoiceCancelService</c>).
/// </summary>
public interface IPurchaseInvoiceNfeCanceller
{
    Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName);
}

/// <summary>STANDALONE: só delega ao serviço de cancelamento de sempre, sem mudar nada do comportamento.</summary>
public class SefazPurchaseInvoiceNfeCanceller(PurchaseInvoicesNfeCancelService inner) : IPurchaseInvoiceNfeCanceller
{
    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName) =>
        inner.ExecuteAsync(key, justification, userName);
}

/// <summary>
/// SAPB1 sem a API do TaxPlus (InvOne ou nenhum add-on): o Siagro não tem como pedir o cancelamento da NF-e. A contra-nota
/// é cancelada no SAP e a sincronização acompanha.
/// </summary>
public class UnavailablePurchaseInvoiceNfeCanceller : IPurchaseInvoiceNfeCanceller
{
    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName) =>
        throw new DefaultException(UnavailableSalesInvoiceNfeCanceller.Message);
}
