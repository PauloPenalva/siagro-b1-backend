using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Quanto da NF-e recebida (cópia do add-on, com entrada) já está coberto por vínculo de compra vivo (GAC-1226 A2):
/// nenhum vínculo = <c>None</c>; toda linha coberta até o kg dela = <c>Complete</c>; senão <c>Partial</c>. Na NF de produtor
/// contam os vínculos das linhas da contra-nota que apontam para ela; plano de cobertura não conta. Só conta o vínculo que
/// cobre entrega. A NF mãe de entrega futura tem régua própria, a das remessas dela (parte B, spec §8): sem remessa =
/// <c>None</c>; concluída = <c>Complete</c>; senão <c>Partial</c>.
/// </summary>
internal static class ReceivedDfeCoverageSituationCalculator
{
    private const decimal ToleranceKg = 0.001m;

    internal sealed record LineRow(int InvoiceRowId, Guid? LineKey, string? ItemCode, string? Unit, decimal Quantity);

    internal sealed record LinkRow(Guid? LineKey, decimal Quantity);

    internal sealed record SituationRow(int Id, int InvoiceRowId, ReceivedDfeCoverageSituation Situation,
        PurchaseFutureDeliveryRole FutureDeliveryRole);

    /// <summary>
    /// Recalcula as linhas da caixa das notas informadas (<c>PurchaseInvoice.RowId</c>) e, havendo remessa entre elas, também a da
    /// NF mãe dela, que a remessa consome. O papel na entrega futura também passa a ser o do documento, que pode mudar depois do
    /// vínculo. Só carrega (rastreadas, com o XML) as linhas em que algo muda, e as devolve. Não salva.
    /// </summary>
    public static async Task<IReadOnlyList<ReceivedDfe>> RefreshAsync(AppDbContext context, IReadOnlyCollection<int> purchaseInvoiceRowIds, CancellationToken ct)
    {
        if (purchaseInvoiceRowIds.Count == 0) return [];

        var (mothers, roles) = await FutureDeliveryAsync(context, purchaseInvoiceRowIds, ct);
        var rows = await Rows(context, purchaseInvoiceRowIds.Union(mothers.Keys).ToList()).ToListAsync(ct);
        if (rows.Count == 0) return [];

        var motherLines = (await PurchaseFutureDeliveryBalanceService.LineStatesAsync(context,
                rows.Where(r => mothers.ContainsKey(r.InvoiceRowId)).Select(r => mothers[r.InvoiceRowId]).Distinct().ToList(), ct))
            .ToLookup(l => l.MotherKey);

        var lines = (await Lines(context, purchaseInvoiceRowIds).ToListAsync(ct)).ToLookup(l => l.InvoiceRowId);
        var links = await OwnLinks(context, purchaseInvoiceRowIds).ToListAsync(ct);
        links.AddRange(await CounterNoteLinks(context, purchaseInvoiceRowIds).ToListAsync(ct));
        var covered = links.GroupBy(l => l.LineKey!.Value).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var factors = await FiscalCoverageSummaryService.KgFactorsAsync(context,
            lines.SelectMany(g => g).Select(l => (l.ItemCode ?? string.Empty, l.Unit ?? string.Empty)));

        var changed = new Dictionary<int, (ReceivedDfeCoverageSituation Situation, PurchaseFutureDeliveryRole Role)>();
        foreach (var row in rows)
        {
            var ofInvoice = lines[row.InvoiceRowId].ToList();

            var situation = mothers.TryGetValue(row.InvoiceRowId, out var motherKey) ? SituationOfMother(motherLines[motherKey].ToList())
                : !ofInvoice.Any(l => covered.ContainsKey(l.LineKey!.Value)) ? ReceivedDfeCoverageSituation.None
                : ofInvoice.All(l => IsCovered(l, factors[(l.ItemCode ?? string.Empty, l.Unit ?? string.Empty)],
                    covered.GetValueOrDefault(l.LineKey!.Value))) ? ReceivedDfeCoverageSituation.Complete
                : ReceivedDfeCoverageSituation.Partial;
            var role = roles.GetValueOrDefault(row.InvoiceRowId);
            if (situation != row.Situation || role != row.FutureDeliveryRole) changed[row.Id] = (situation, role);
        }

        if (changed.Count == 0) return [];

        var ids = changed.Keys.ToList();
        var entities = await context.ReceivedDfes.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        foreach (var entity in entities)
            (entity.CoverageSituation, entity.FutureDeliveryRole) = changed[entity.Id];
        return entities;
    }

    /// <summary>
    /// O mesmo <see cref="RefreshAsync"/> para uma nota só, já gravando, para quem acabou de gravar o documento. Nunca lança: uma
    /// falha aqui fica para a próxima rodada da cópia, que recalcula, e o que não foi gravado sai do contexto para o próximo
    /// SaveChanges de quem chamou não tentar de novo.
    /// </summary>
    public static async Task TryRefreshAndSaveAsync(IUnitOfWork db, PurchaseInvoice invoice, ILogger? logger)
    {
        IReadOnlyList<ReceivedDfe> changed = [];
        try
        {
            changed = await RefreshAsync(db.Context, [invoice.RowId], CancellationToken.None);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Situação da cobertura da NF-e recebida do documento {Key} não recalculada.", invoice.Key);
            foreach (var row in changed)
            {
                // Só a situação e o papel: o resto da linha, se alguém o alterou, não é deste método.
                var entry = db.Context.Entry(row);
                foreach (var property in new PropertyEntry[] { entry.Property(x => x.CoverageSituation), entry.Property(x => x.FutureDeliveryRole) })
                {
                    property.CurrentValue = property.OriginalValue;
                    property.IsModified = false;
                }
            }
        }
    }

    /// <summary>
    /// As NF mães entre as notas dadas e as que as remessas entre elas apontam (chave do documento por <c>RowId</c>), e o papel de
    /// cada documento de entrega futura; nota fora de <c>Roles</c> não tem papel.
    /// </summary>
    private static async Task<(Dictionary<int, Guid> Mothers, Dictionary<int, PurchaseFutureDeliveryRole> Roles)> FutureDeliveryAsync(
        AppDbContext context, IReadOnlyCollection<int> rowIds, CancellationToken ct)
    {
        var documents = await FutureDeliveryDocuments(context, rowIds).ToListAsync(ct);
        var mothers = documents.Where(d => d.Role == PurchaseFutureDeliveryRole.Mother)
            .Select(d => new MotherRow(d.RowId, d.Key)).ToList();
        var known = mothers.Select(m => m.Key).ToHashSet();
        var others = documents
            .Where(d => d is { Role: PurchaseFutureDeliveryRole.Remittance, MotherKey: { } key } && !known.Contains(key))
            .Select(d => d.MotherKey!.Value).Distinct().ToList();
        if (others.Count > 0)
            mothers.AddRange(await Mothers(context, others).ToListAsync(ct));

        var roles = documents.ToDictionary(d => d.RowId, d => d.Role);
        foreach (var mother in mothers)
            roles[mother.RowId] = PurchaseFutureDeliveryRole.Mother;

        return (mothers.ToDictionary(m => m.RowId, m => m.Key), roles);
    }

    /// <summary>O encerramento (contrato ou remessas) não entra: sem remessa é sempre <c>None</c>, e a falta é parcial com ou sem ele.</summary>
    private static ReceivedDfeCoverageSituation SituationOfMother(IReadOnlyCollection<PurchaseFutureDeliveryBalanceService.LineState> lines) =>
        PurchaseFutureDeliveryBalanceService.SituationOf(lines, closed: false) switch
        {
            PurchaseFutureDeliverySituation.NoRemittance => ReceivedDfeCoverageSituation.None,
            PurchaseFutureDeliverySituation.Complete => ReceivedDfeCoverageSituation.Complete,
            _ => ReceivedDfeCoverageSituation.Partial,
        };

    /// <summary>Sem fator para kg a linha não tem como ser conferida: o documento nunca fica completo.</summary>
    private static bool IsCovered(LineRow line, decimal? factor, decimal coveredKg) =>
        PurchaseCoverageRules.LineKg(line.Quantity, factor) is { } kg && coveredKg >= kg - ToleranceKg;

    // As consultas são separadas para o teste de tradução para SQL Server.

    /// <summary>Linhas da caixa com entrada nas notas dadas.</summary>
    internal static IQueryable<SituationRow> Rows(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.PurchaseInvoiceDocEntry != null
                                        && rowIds.Contains(x.PurchaseInvoiceDocEntry.Value))
            .Select(x => new SituationRow(x.Id, x.PurchaseInvoiceDocEntry!.Value, x.CoverageSituation, x.FutureDeliveryRole));

    internal sealed record FutureDeliveryDocument(int RowId, Guid Key, PurchaseFutureDeliveryRole Role, Guid? MotherKey);

    internal sealed record MotherRow(int RowId, Guid Key);

    /// <summary>Os documentos de entrega futura (NF mãe e remessa) entre as notas dadas.</summary>
    internal static IQueryable<FutureDeliveryDocument> FutureDeliveryDocuments(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        context.PurchaseInvoices
            .Where(i => rowIds.Contains(i.RowId) && i.FutureDeliveryRole != PurchaseFutureDeliveryRole.None)
            .Select(i => new FutureDeliveryDocument(i.RowId, i.Key, i.FutureDeliveryRole, i.PurchaseInvoiceOriginKey));

    internal static IQueryable<MotherRow> Mothers(AppDbContext context, IReadOnlyCollection<Guid> keys) =>
        context.PurchaseInvoices
            .Where(i => keys.Contains(i.Key) && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
            .Select(i => new MotherRow(i.RowId, i.Key));

    internal static IQueryable<LineRow> Lines(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from line in context.PurchaseInvoicesItems
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LineRow(invoice.RowId, line.Key, line.ItemCode, line.UnitOfMeasureCode, line.Quantity);

    /// <summary>Vínculos que cobrem entrega das linhas da própria nota.</summary>
    internal static IQueryable<LinkRow> OwnLinks(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from link in PurchaseCoverageRules.LiveDeliveryCoverage(context)
        join line in context.PurchaseInvoicesItems on link.PurchaseInvoiceItemKey equals line.Key
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LinkRow(line.Key, link.Quantity);

    /// <summary>Vínculos que cobrem entrega das linhas da contra-nota, pela linha da NF do produtor que elas referenciam.</summary>
    internal static IQueryable<LinkRow> CounterNoteLinks(AppDbContext context, IReadOnlyCollection<int> rowIds) =>
        from link in PurchaseCoverageRules.LiveDeliveryCoverage(context)
        join noteLine in context.PurchaseInvoicesItems on link.PurchaseInvoiceItemKey equals noteLine.Key
        join line in context.PurchaseInvoicesItems on noteLine.ProducerInvoiceItemKey equals line.Key
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where rowIds.Contains(invoice.RowId)
        select new LinkRow(line.Key, link.Quantity);
}
