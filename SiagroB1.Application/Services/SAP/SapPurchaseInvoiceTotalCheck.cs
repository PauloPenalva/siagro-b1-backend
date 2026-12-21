using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Conferência do total do esboço da nota de entrada contra o documento (GAC-1226 fatia 3, spec §6.2 passo 3). Utilização
/// sem cobrança (<c>OUSG.FreeChrgBP = 'Y'</c>, ex.: remessa 56) entra na linha do SAP com <c>LineTotal</c> cheio, mas fica
/// fora do <c>DocTotal</c> (sondagem §4.1). Por isso são duas comparações, ambas com a tolerância do preço em 6 casas do
/// SAP pela soma das quantidades (<see cref="SapAmountTolerance"/>):
/// <c>DocTotal</c> × soma das linhas COM cobrança, e soma dos <c>LineTotal</c> × soma de TODAS as linhas.
/// </summary>
public static class SapPurchaseInvoiceTotalCheck
{
    public const string MismatchMessage =
        "O total calculado pelo SAP ({0:C2}) difere do total do documento ({1:C2}). Documento não confirmado.";

    /// <summary>Nulo = confere. Senão, a mensagem com os dois valores.</summary>
    /// <remarks>
    /// A mensagem mostra o par que divergiu. Com todas as linhas sem cobrança (o <c>DocTotal</c> esperado é zero), o par
    /// das somas das linhas vem primeiro; nos demais casos, <c>DocTotal</c> × esperado vem primeiro. Assim a mensagem nunca
    /// mostra dois valores iguais.
    /// </remarks>
    public static string? Evaluate(SapDocumentResult draft, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        IReadOnlySet<int> freeOfChargeUsages) =>
        Evaluate(draft, orderedLines, freeOfChargeUsages, MismatchMessage, 0m);

    /// <summary>
    /// Mesma conferência com texto próprio e retenção: <paramref name="withholding"/> (o <c>WTAmount</c> do SAP) volta ao
    /// <c>DocTotal</c> antes de comparar, porque o SAP o entrega líquido da retenção (contra-nota do produtor).
    /// </summary>
    internal static string? Evaluate(SapDocumentResult draft, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        IReadOnlySet<int> freeOfChargeUsages, string mismatchMessage, decimal withholding)
    {
        var docTotal = draft.DocTotal + withholding;
        var tolerance = SapAmountTolerance.Of(orderedLines.Select(l => l.Quantity));

        var expected = orderedLines
            .Where(l => l.UsageCode is not { } usage || !freeOfChargeUsages.Contains(usage))
            .Sum(l => l.Total);
        var allLines = orderedLines.Sum(l => l.Total);
        var sapLines = draft.DocumentLines.Sum(l => l.LineTotal ?? 0m);

        var docTotalDiffers = Math.Abs(docTotal - expected) > tolerance;
        var linesDiffer = Math.Abs(sapLines - allLines) > tolerance;
        if (!docTotalDiffers && !linesDiffer) return null;

        var allFreeOfCharge = orderedLines.Count > 0
                              && orderedLines.All(l => l.UsageCode is { } usage && freeOfChargeUsages.Contains(usage));
        var showLines = linesDiffer && (allFreeOfCharge || !docTotalDiffers);

        return showLines
            ? string.Format(mismatchMessage, sapLines, allLines)
            : string.Format(mismatchMessage, docTotal, expected);
    }
}
