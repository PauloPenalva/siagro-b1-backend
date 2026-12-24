using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Chaves dos vínculos fiscais de compra que têm (ou podem ter) firme apontando as linhas dadas, nas DUAS tabelas, em
/// qualquer situação — o firme guarda a chave do vínculo em OriginKey, e um firme de vínculo estornado ainda pode estar
/// ativo até o cancelamento:
/// <list type="bullet">
/// <item>conciliação antiga (PURCHASE_FISCAL_RECONCILIATIONS) nas linhas;</item>
/// <item>cobertura (FISCAL_COVERAGE_LINKS, Side = Purchase) nas linhas;</item>
/// <item>cobertura nas linhas de CONTRANOTA cujo ProducerInvoiceItemKey é uma das linhas: o firme do vínculo da
/// contranota aponta o documento do produtor, então quem pergunta pelas linhas do produtor (devolução contra a NF do
/// produtor, travas do cancelamento) precisa enxergá-lo.</item>
/// </list>
/// Sem linhas na tabela nova, o resultado é exatamente o da tabela antiga. Só lê chaves; LINQ traduzível.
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
                        (lineKeys.Contains(l.PurchaseInvoiceItemKey.Value) ||
                         (l.PurchaseInvoiceItem!.ProducerInvoiceItemKey != null &&
                          lineKeys.Contains(l.PurchaseInvoiceItem.ProducerInvoiceItemKey.Value))))
            .Select(l => l.Key)
            .ToListAsync();

        return [.. reconciliationKeys, .. coverageKeys];
    }
}
