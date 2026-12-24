using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Chaves dos vínculos fiscais de compra das linhas, nas DUAS tabelas: a conciliação antiga
/// (PURCHASE_FISCAL_RECONCILIATIONS) e a cobertura (FISCAL_COVERAGE_LINKS, Side = Purchase), em qualquer situação — o
/// firme guarda a chave do vínculo em OriginKey, e um firme de vínculo estornado ainda pode estar ativo até o cancelamento.
/// Só lê chaves; LINQ traduzível.
/// </summary>
public static class PurchaseCoverageLinkKeys
{
    public static async Task<List<Guid>> OfLinesAsync(DbContext context, IReadOnlyCollection<Guid> lineKeys)
    {
        if (lineKeys.Count == 0) return [];

        var reconciliationKeys = await context.Set<PurchaseFiscalReconciliation>().AsNoTracking()
            .Where(l => lineKeys.Contains(l.PurchaseInvoiceItemKey))
            .Select(l => l.Key)
            .ToListAsync();
        var coverageKeys = await context.Set<FiscalCoverageLink>().AsNoTracking()
            .Where(l => l.Side == FiscalCoverageSide.Purchase && l.PurchaseInvoiceItemKey != null &&
                        lineKeys.Contains(l.PurchaseInvoiceItemKey.Value))
            .Select(l => l.Key)
            .ToListAsync();

        return [.. reconciliationKeys, .. coverageKeys];
    }
}
