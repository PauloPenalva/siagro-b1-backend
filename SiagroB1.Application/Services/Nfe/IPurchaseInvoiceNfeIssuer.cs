using SiagroB1.Domain.Dtos.Nfe;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>
/// "Emitir NF-e" do documento de entrada de emissão própria (a contra-nota do produtor), nos dois modos (GAC-1226 fatia 4):
/// em STANDALONE o Siagro assina e envia à SEFAZ (<see cref="SefazPurchaseInvoiceNfeIssuer"/>); em SAPB1 o Siagro efetiva
/// o esboço no SAP e o add-on fiscal transmite.
/// </summary>
public interface IPurchaseInvoiceNfeIssuer
{
    /// <summary>A tela precisa escolher a série da NF-e (STANDALONE). Em SAPB1 a sequência é a do SAP.</summary>
    bool RequiresSeries { get; }

    Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series);
}

/// <summary>STANDALONE: só delega ao serviço de emissão de sempre, sem mudar nada do comportamento.</summary>
public class SefazPurchaseInvoiceNfeIssuer(PurchaseInvoicesNfeIssueService inner) : IPurchaseInvoiceNfeIssuer
{
    public bool RequiresSeries => true;

    public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series) =>
        inner.ExecuteAsync(key, userName, series!.Value);
}
