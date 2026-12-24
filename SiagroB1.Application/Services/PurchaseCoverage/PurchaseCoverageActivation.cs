using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// Situação por fato (GAC-1226 A1, desenho §7.4): o Documento de Entrada confirmado leva os vínculos de compra Pending das
/// linhas dele a Active, e cada um pede o seu firme. Decide pelo DADO, sem ler a chave da cobertura: vínculo de compra só
/// existe se a chave foi ligada; documento sem vínculo custa uma consulta e não muda nada.
///
/// ENQUEUE-ONLY: quem chama (<c>PurchaseInvoicesConfirmService.ApplyEffectsAsync</c>) grava junto com a confirmação, no
/// MESMO SaveChanges (e na mesma transação, quando lança no SAP) — a recusa do firme, a falha do SAP ou da gravação
/// desfazem a ativação junto. O firme é pedido uma vez por vínculo: o sync só é idempotente depois do SaveChanges.
/// </summary>
internal static class PurchaseCoverageActivation
{
    public static async Task EnqueueAsync(AppDbContext context, FinancialDocumentsFirmSyncService firmSync,
        PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName)
    {
        // Só o documento que a cobertura vê como ativo (confirmado e sem NF-e cancelada/denegada).
        if (PurchaseCoverageRules.StateOf(invoice).State != CoverageDocumentState.Active)
            return;

        var lineKeys = lines.Select(l => l.Key).Where(k => k.HasValue).ToList();
        if (lineKeys.Count == 0)
            return;

        // Consulta nova sobre FISCAL_COVERAGE_LINKS (Tarefa 19): Contains de lista vira IN/OPENJSON no SQL.
        var pending = await PurchaseCoverageRules.Live(context)
            .Where(l => l.Status == FiscalCoverageStatus.Pending && lineKeys.Contains(l.PurchaseInvoiceItemKey))
            .ToListAsync();

        foreach (var link in pending)
        {
            // Active ANTES do sync: ele decide pelo Status da entidade que recebe.
            link.Status = FiscalCoverageStatus.Active;
            await firmSync.EnqueueCoverageSyncAsync(link, userName);
        }
    }
}
