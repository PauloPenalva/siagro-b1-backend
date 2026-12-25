using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Marca de "conciliado" do romaneio (<c>FiscalReconciledAt/By</c>, confirmação manual da Conciliação Fiscal de Compras):
/// o romaneio que perde cobertura volta a "não conciliado". Um ponto só para todos os caminhos (revisão final I4): o
/// interceptor (cancelamentos), a tela de conciliação (gravar/remover) e o estorno manual do vínculo de compra pela NF ou
/// pelo contrato. Só enfileira no change tracker: quem chama grava. A distribuição do vínculo só de contrato não passa por
/// aqui (não carimba nem limpa nada).
/// </summary>
public static class PurchaseReconciledStamp
{
    /// <summary>Versão síncrona, para o interceptor (que atende os dois caminhos do SaveChanges).</summary>
    public static void Clear(DbContext context, IEnumerable<Guid> transactionKeys)
    {
        var keys = transactionKeys.Distinct().ToList();
        if (keys.Count == 0)
            return;

        foreach (var tx in Stamped(context, keys).ToList())
            Reset(tx);
    }

    public static async Task ClearAsync(DbContext context, IEnumerable<Guid> transactionKeys)
    {
        var keys = transactionKeys.Distinct().ToList();
        if (keys.Count == 0)
            return;

        foreach (var tx in await Stamped(context, keys).ToListAsync())
            Reset(tx);
    }

    /// <summary>Romaneios dados que têm a marca, RASTREADOS. Só LINQ traduzível (IN + IS NOT NULL).</summary>
    public static IQueryable<StorageTransaction> Stamped(DbContext context, List<Guid> keys) =>
        context.Set<StorageTransaction>().Where(t => keys.Contains(t.Key) && t.FiscalReconciledAt != null);

    private static void Reset(StorageTransaction tx)
    {
        tx.FiscalReconciledAt = null;
        tx.FiscalReconciledBy = null;
    }
}
