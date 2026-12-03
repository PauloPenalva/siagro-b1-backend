using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Conferência do total do esboço da contra-nota do produtor (GAC-1226 fatia 4, spec §7). A mesma regra da nota de entrada
/// (<see cref="SapPurchaseInvoiceTotalCheck"/>), mas o <c>DocTotal</c> do SAP vem líquido da retenção: soma-se o
/// <c>WTAmount</c> antes de comparar (sondagem: R$ 125,00 com E008+E009+E010 volta <c>WTAmount</c> 2,04 e
/// <c>DocTotal</c> 122,96).
/// </summary>
public static class SapCounterNoteTotalCheck
{
    public const string MismatchMessage =
        "O total calculado pelo SAP ({0:C2}) difere do total do documento ({1:C2}). NF-e não emitida.";

    /// <summary>Nulo = confere. Senão, a mensagem com os dois valores.</summary>
    public static string? Evaluate(SapDocumentResult draft, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        IReadOnlySet<int> freeOfChargeUsages) =>
        SapPurchaseInvoiceTotalCheck.Evaluate(draft, orderedLines, freeOfChargeUsages, MismatchMessage, draft.WTAmount ?? 0m);
}
