using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Infra.Queries;

/// <summary>
/// Compensação AUTOMÁTICA da devolução de venda (spec 2026-10-15, regra 9; <c>FinancialDocumentsNettingService.EnqueueAutoForSalesAsync</c>):
/// o título da devolução (natureza <see cref="FinancialDocumentNature.SalesReturn"/>) nasce na confirmação e é compensado
/// pelo encontro de contas (<see cref="FinancialSettlementOrigin.Netting"/>) contra o FIRME da linha de origem, no mesmo
/// contrato. Rodada residual R2: essa compensação é parte da própria devolução e o cancelamento dela a desfaz; não é baixa.
/// </summary>
/// <remarks>
/// O lançamento não guarda quem o criou (automático × "Compensar com firme"): vale o que o define — a ponta do título da
/// devolução cuja outra ponta é o firme da linha de origem daquela linha, no mesmo contrato, ainda não estornada. O
/// encontro com qualquer outro título continua sendo baixa.
/// </remarks>
public static class SalesReturnAutoNetting
{
    /// <param name="SettlementKey">A ponta do título da devolução (estorná-la estorna o par).</param>
    public sealed record Line(Guid SettlementKey, Guid ReturnTitleKey, decimal Amount);

    /// <summary>Pontas vivas da compensação automática nos títulos ativos de devolução do documento.</summary>
    public static async Task<List<Line>> LiveAsync(AppDbContext context, Guid salesInvoiceKey)
    {
        var titles = await context.FinancialDocuments.AsNoTracking()
            .Where(d => d.SalesInvoiceKey == salesInvoiceKey && d.Nature == FinancialDocumentNature.SalesReturn &&
                        d.OriginType == FinancialDocumentOrigin.SalesInvoice && d.Status != FinancialDocumentStatus.Canceled &&
                        d.OriginKey != null)
            .Select(d => new { d.Key, LineKey = d.OriginKey!.Value, d.SalesContractKey })
            .ToListAsync();
        if (titles.Count == 0)
            return [];

        var lineKeys = titles.Select(t => t.LineKey).ToList();
        var originOf = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key != null && lineKeys.Contains(i.Key.Value) && i.SalesInvoiceItemOriginKey != null)
            .Select(i => new { Key = i.Key!.Value, Origin = i.SalesInvoiceItemOriginKey!.Value })
            .ToDictionaryAsync(i => i.Key, i => i.Origin);

        var titleKeys = titles.Select(t => t.Key).ToList();
        var nettings = await context.FinancialSettlements.AsNoTracking()
            .Where(s => titleKeys.Contains(s.FinancialDocumentKey) && s.Origin == FinancialSettlementOrigin.Netting &&
                        s.RelatedDocumentKey != null &&
                        !context.FinancialSettlements.Any(r => r.ReversedSettlementKey == s.Key))
            .Select(s => new { s.Key, s.FinancialDocumentKey, Related = s.RelatedDocumentKey!.Value, s.Amount })
            .ToListAsync();
        if (nettings.Count == 0)
            return [];

        var relatedKeys = nettings.Select(n => n.Related).Distinct().ToList();
        var firms = await context.FinancialDocuments.AsNoTracking()
            .Where(d => relatedKeys.Contains(d.Key) && d.Nature == FinancialDocumentNature.Firm &&
                        d.OriginType == FinancialDocumentOrigin.SalesInvoice && d.OriginKey != null)
            .Select(d => new { d.Key, LineKey = d.OriginKey!.Value, d.SalesContractKey })
            .ToDictionaryAsync(d => d.Key);

        var byKey = titles.ToDictionary(t => t.Key);
        return nettings
            .Where(n => firms.TryGetValue(n.Related, out var firm)
                        && byKey[n.FinancialDocumentKey] is var title
                        && originOf.TryGetValue(title.LineKey, out var originLine)
                        && firm.LineKey == originLine
                        && firm.SalesContractKey == title.SalesContractKey)
            .Select(n => new Line(n.Key, n.FinancialDocumentKey, n.Amount))
            .ToList();
    }

    /// <summary>Valor vivo da compensação automática por título de devolução do documento (para descontar da baixa).</summary>
    public static async Task<Dictionary<Guid, decimal>> AmountsByTitleAsync(AppDbContext context, Guid salesInvoiceKey) =>
        (await LiveAsync(context, salesInvoiceKey))
            .GroupBy(l => l.ReturnTitleKey)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
}
