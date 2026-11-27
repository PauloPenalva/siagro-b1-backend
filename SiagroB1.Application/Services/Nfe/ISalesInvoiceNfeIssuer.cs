using SiagroB1.Domain.Dtos.Nfe;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>
/// "Transmitir NF-e" do documento de saída, nos dois modos (GAC-1226 parte B): em STANDALONE o Siagro assina e envia
/// à SEFAZ (<see cref="SefazSalesInvoiceNfeIssuer"/>); em SAPB1 o Siagro efetiva o esboço em nota no SAP e o add-on
/// fiscal do SAP transmite (<c>SapSalesInvoiceIssueService</c>).
/// </summary>
public interface ISalesInvoiceNfeIssuer
{
    /// <summary>A tela precisa escolher a série da NF-e (STANDALONE). Em SAPB1 a série vem da sequência do SAP.</summary>
    bool RequiresSeries { get; }

    Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series);
}

/// <summary>STANDALONE: só delega ao serviço de emissão de sempre, sem mudar nada do comportamento.</summary>
public class SefazSalesInvoiceNfeIssuer(SalesInvoicesNfeIssueService inner) : ISalesInvoiceNfeIssuer
{
    public bool RequiresSeries => true;

    public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series) =>
        inner.ExecuteAsync(key, userName, series);
}
