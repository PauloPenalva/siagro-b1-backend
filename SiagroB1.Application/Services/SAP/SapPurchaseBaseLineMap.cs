using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Linha de origem do Siagro ↔ linha da nota de entrada do SAP (PCH1) que a devolução usa como base (GAC-1226 fatia 5,
/// spec §6.3). O Siagro não guarda o <c>LineNum</c>: a posição da linha em
/// <see cref="SapPurchaseInvoiceDraftBuilder.Ordered"/> é o <c>LineNum</c> com que a fatia 3/4 montou o esboço, conferida
/// pelo <c>ItemCode</c> e pela quantidade. Usada pelo saldo devolvível (<see cref="SapPurchaseReturnBalance"/>) e pelo
/// esboço da devolução.
/// </summary>
public static class SapPurchaseBaseLineMap
{
    public const string BaseLineNotFoundMessage = "A linha do item {0} não foi achada na nota de entrada {1} do SAP.";

    /// <summary>
    /// <c>LineNum</c> da PCH1 de cada linha de <paramref name="originItems"/> (linhas de <paramref name="origin"/>).
    /// Linha ausente, de outro item ou de outra quantidade (<see cref="SapPurchaseInvoiceReadBack.QuantityTolerance"/>) →
    /// <see cref="DefaultException"/> com <see cref="BaseLineNotFoundMessage"/>.
    /// </summary>
    public static IReadOnlyDictionary<Guid, int> MapBaseLines(PurchaseInvoice origin,
        IReadOnlyList<PurchaseInvoiceItem> originItems, IReadOnlyList<SapPurchaseBaseLine> sapLines)
    {
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(origin.Items);
        var result = new Dictionary<Guid, int>();

        foreach (var item in originItems)
        {
            var position = -1;
            for (var i = 0; i < ordered.Count; i++)
            {
                if (ordered[i].Key == item.Key)
                {
                    position = i;
                    break;
                }
            }

            var sapLine = position < 0 ? null : sapLines.FirstOrDefault(l => l.LineNum == position);

            if (sapLine is null || !string.Equals(sapLine.ItemCode.Trim(), item.ItemCode?.Trim(), StringComparison.Ordinal) ||
                Math.Abs(sapLine.Quantity - item.Quantity) > SapPurchaseInvoiceReadBack.QuantityTolerance)
                throw new DefaultException(string.Format(BaseLineNotFoundMessage, item.ItemCode,
                    origin.SapDocNum ?? origin.SapDocEntry));

            result[item.Key!.Value] = sapLine.LineNum;
        }

        return result;
    }
}
