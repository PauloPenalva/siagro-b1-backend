using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Quanto da NF-e recebida (cópia do add-on, com entrada) já está coberto por vínculo de compra vivo (GAC-1226 A2):
/// nenhum vínculo = <c>None</c>; toda linha coberta até o kg dela = <c>Complete</c>; senão <c>Partial</c>. Na NF de produtor
/// contam os vínculos das linhas da contra-nota que apontam para ela; plano de cobertura não conta.
/// </summary>
internal static class ReceivedDfeCoverageSituationCalculator
{
    private const decimal ToleranceKg = 0.001m;

    internal sealed record LineRow(int InvoiceRowId, Guid? LineKey, string? ItemCode, string? Unit, decimal Quantity);

    internal sealed record LinkRow(Guid? LineKey, decimal Quantity);

    internal sealed record SituationRow(int Id, int InvoiceRowId, ReceivedDfeCoverageSituation Situation);

    /// <summary>
    /// Recalcula as linhas da caixa das notas informadas (<c>PurchaseInvoice.RowId</c>). Só carrega (rastreadas, com o XML) as
    /// linhas cuja situação muda. Não salva.
    /// </summary>
    public static async Task RefreshAsync(AppDbContext context, IReadOnlyCollection<int> purchaseInvoiceRowIds, CancellationToken ct)
    {
        if (purchaseInvoiceRowIds.Count == 0) return;

        var rows = await Rows(context, purchaseInvoiceRowIds).ToListAsync(ct);
        if (rows.Count == 0) return;

        var lines = (await Lines(context, purchaseInvoiceRowIds).ToListAsync(ct)).ToLookup(l => l.InvoiceRowId);
        var links = await OwnLinks(context, purchaseInvoiceRowIds).ToListAsync(ct);
        links.AddRange(await CounterNoteLinks(context, purchaseInvoiceRowIds).ToListAsync(ct));
        var covered = links.GroupBy(l => l.LineKey!.Value).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var factors = await FiscalCoverageSummaryService.KgFactorsAsync(context,
            lines.SelectMany(g => g).Select(l => (l.ItemCode ?? string.Empty, l.Unit ?? string.Empty)));

        var changed = new Dictionary<int, ReceivedDfeCoverageSituation>();
        foreach (var row in rows)
        {
            var ofInvoice = lines[row.InvoiceRowId].ToList();

            var situation = !ofInvoice.Any(l => covered.ContainsKey(l.LineKey!.Value)) ? ReceivedDfeCoverageSituation.None
                : ofInvoice.All(l => IsCovered(l, factors[(l.ItemCode ?? string.Empty, l.Unit ?? string.Empty)],
                    covered.GetValueOrDefault(l.LineKey!.Value))) ? ReceivedDfeCoverageSituation.Complete
                : ReceivedDfeCoverageSituation.Partial;
            if (situation != row.Situation) changed[row.Id] = situation;
        }

        if (changed.Count == 0) return;

        var ids = changed.Keys.ToList();
        foreach (var entity in await context.ReceivedDfes.Where(x => ids.Contains(x.Id)).ToListAsync(ct))
            entity.CoverageSituation = changed[entity.Id];
    }

    /// <summary>Sem fator para kg a linha não tem como ser conferida: o documento nunca fica completo.</summary>
    private static bool IsCovered(LineRow line, decimal? factor, decimal coveredKg) =>
        factor is { } f && coveredKg >= Math.Round(line.Quantity * f, 3, MidpointRounding.ToEven) - ToleranceKg;

    // As consultas são separadas para o teste de tradução para SQL Server.

    internal static IQueryable<SituationRow> Rows(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.PurchaseInvoiceDocEntry != null
                                        && rowIds.Contains(x.PurchaseInvoiceDocEntry.Value))
            .Select(x => new SituationRow(x.Id, x.PurchaseInvoiceDocEntry!.Value, x.CoverageSituation));

    internal static IQueryable<LineRow> Lines(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from line in context.PurchaseInvoicesItems
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LineRow(invoice.RowId, line.Key, line.ItemCode, line.UnitOfMeasureCode, line.Quantity);

    /// <summary>Vínculos vivos das linhas da própria nota.</summary>
    internal static IQueryable<LinkRow> OwnLinks(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from link in PurchaseCoverageRules.Live(context)
        join line in context.PurchaseInvoicesItems on link.PurchaseInvoiceItemKey equals line.Key
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LinkRow(line.Key, link.Quantity);

    /// <summary>Vínculos vivos das linhas da contra-nota, pela linha da NF do produtor que elas referenciam.</summary>
    internal static IQueryable<LinkRow> CounterNoteLinks(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from link in PurchaseCoverageRules.Live(context)
        join noteLine in context.PurchaseInvoicesItems on link.PurchaseInvoiceItemKey equals noteLine.Key
        join line in context.PurchaseInvoicesItems on noteLine.ProducerInvoiceItemKey equals line.Key
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LinkRow(line.Key, link.Quantity);
}
