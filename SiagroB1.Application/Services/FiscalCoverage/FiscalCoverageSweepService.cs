using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Varredura de segurança da cobertura fiscal (GAC-1226, Review Focus 1): roda no fim de cada rodada da sincronização
/// com o SAP e estorna o vínculo vigente que sobrou em documento morto ou "Sem NF" — gravado por um caminho que não
/// passou pela sincronização (vínculo manual concorrente com o cancelamento, escrita direta no banco). Só lê os documentos
/// que têm vínculo vigente e que podem estar mortos; quem decide é <see cref="FiscalCoverageRules.StateOf"/>. Também o
/// vínculo de outra NF que cobre entrega de documento que deixou de estar confirmado
/// (<see cref="FiscalCoverageLinkSync.IsUndelivered"/>, motivo "Entrega cancelada"). Estorna pela
/// gravação normal, com o motivo de sempre. Com a cobertura desligada, nada.
/// </summary>
public class FiscalCoverageSweepService(AppDbContext context)
{
    private const int SettingsKey = 1;

    /// <returns>Quantos vínculos foram estornados.</returns>
    public async Task<int> ExecuteAsync(CancellationToken ct)
    {
        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate })
            .FirstOrDefaultAsync(ct);
        if (settings is not { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } startDate })
            return 0;

        // Chaves primeiro (DISTINCT só da chave), documentos depois: a consulta fica no índice dos vínculos.
        var keys = await context.FiscalCoverageLinks.AsNoTracking()
            // Sem linha de documento (ajuste contábil) não há NF a varrer: o JOIN nulo daria documento "vazio" e chave nula.
            .Where(l => l.Side == FiscalCoverageSide.Sale && l.Status != FiscalCoverageStatus.Reversed && l.SalesInvoiceItemKey != null)
            .Select(l => l.SalesInvoiceItem!.SalesInvoice!)
            .Where(i => i.InvoiceStatus == null
                        || i.InvoiceStatus == InvoiceStatus.Pending
                        || i.InvoiceStatus == InvoiceStatus.Cancelled
                        || i.NfeStatus == NfeStatus.Cancelled
                        || i.SapNoteCancelledAt != null
                        || i.WithoutTaxDocument
                        || i.TaxDocumentKind == TaxDocumentKind.Other)
            .Select(i => i.Key)
            .Distinct()
            .ToListAsync(ct);
        // Entregas de documento que deixou de estar confirmado com vínculo vigente de outra NF (FiscalCoverageLinkSync.IsUndelivered).
        keys.AddRange(await context.FiscalCoverageLinks.AsNoTracking()
            // Também o ajuste contábil vigente (sem linha de NF; só pela entrega): o vínculo da própria NF pode já estar estornado.
            .Where(l => l.Side == FiscalCoverageSide.Sale
                        && ((l.Status != FiscalCoverageStatus.Reversed && l.Kind == FiscalCoverageKind.Invoice)
                            || (l.Status == FiscalCoverageStatus.Active && l.Kind == FiscalCoverageKind.AccountingAdjustment)))
            .Select(l => l.DeliveryItem!.SalesInvoice!)
            .Where(i => i.InvoiceType == SalesInvoiceType.Normal
                        && (i.InvoiceStatus == null || i.InvoiceStatus == InvoiceStatus.Pending || i.InvoiceStatus == InvoiceStatus.Cancelled))
            .Select(i => i.Key)
            .Distinct()
            .ToListAsync(ct));
        keys = keys.Distinct().ToList();
        if (keys.Count == 0)
            return 0;

        var candidates = await context.SalesInvoices.AsNoTracking()
            .Where(i => keys.Contains(i.Key))
            .ToListAsync(ct);

        var dead = candidates
            .Where(i => FiscalCoverageRules.ReversesLinks(FiscalCoverageRules.StateOf(i, startDate.Date))
                        || FiscalCoverageLinkSync.IsUndelivered(i))
            .Select(i => i.Key)
            .ToList();
        if (dead.Count == 0)
            return 0;

        FiscalCoverageLinkSync.Apply(context, dead, startDate.Date, FiscalCoverageLinkSync.SystemUserName, sweep: true);
        var reversed = context.ChangeTracker.Entries<Domain.Entities.FiscalCoverageLink>()
            .Count(e => e.State == EntityState.Modified);
        await context.SaveChangesAsync(ct);
        return reversed;
    }
}
