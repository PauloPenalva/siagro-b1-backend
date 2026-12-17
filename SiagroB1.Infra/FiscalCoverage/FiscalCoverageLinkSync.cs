using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculos automáticos da cobertura fiscal (GAC-1226 §5.3): compara, por documento de saída, os vínculos vigentes com
/// os esperados e grava a diferença no change tracker de quem está gravando. Não chama SaveChanges. Idempotente.
/// <list type="bullet">
/// <item>Documento morto (cancelado, nota cancelada no SAP, confirmação estornada): estorna todos os vigentes da tabela de
/// vínculos — as alocações já foram ou estão sendo apagadas, não servem de base.</item>
/// <item>Documento vivo: <c>Pending → Active</c> quando a NF existe; nunca volta. Cria só para o item sem vínculo vigente
/// nem estornado à mão: o kg da linha (pelo fator da conciliação de compras) e o <c>Total</c> repartidos pelo volume
/// líquido das alocações por contrato. Devolução cria <c>Return</c> negativo apontando a entrega de origem.</item>
/// </list>
/// Item que já tem vínculo vigente não é tocado: a movimentação de contrato (realocação) é outra regra (§5.3, última
/// linha da tabela), que estorna e recria pelo grupo da realocação.
/// A leitura mescla banco e change tracker (valores correntes, linhas adicionadas e apagadas), para valer no meio de
/// qualquer gravação. Consultas só por chave.
/// </summary>
public static class FiscalCoverageLinkSync
{
    public const string SystemUserName = PurchaseFirmPayableRules.SystemUserName;

    public static void Apply(DbContext context, IReadOnlyCollection<Guid> invoiceKeys, DateTime startDate, string userName)
    {
        if (invoiceKeys.Count == 0)
            return;

        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        // Quem chama de fora do interceptor pode ter mudanças ainda não detectadas; daqui em diante a leitura do tracker
        // não precisa detectar de novo (o interceptor já detectou ao percorrer as entradas).
        if (autoDetect) tracker.DetectChanges();
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            Run(context, invoiceKeys.Distinct().ToList(), startDate, string.IsNullOrWhiteSpace(userName) ? SystemUserName : userName);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    /// <summary>Sem detectar mudanças: o interceptor já percorreu o tracker nesta gravação.</summary>
    internal static void ApplyDetected(DbContext context, IReadOnlyCollection<Guid> invoiceKeys, DateTime startDate, string userName)
    {
        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            Run(context, invoiceKeys.Distinct().ToList(), startDate, userName);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private static void Run(DbContext context, List<Guid> invoiceKeys, DateTime startDate, string userName)
    {
        var invoices = LoadInvoices(context, invoiceKeys);
        if (invoices.Count == 0)
            return;

        var states = invoices.ToDictionary(i => i.Key, i => FiscalCoverageRules.StateOf(i, startDate));
        var relevant = invoices.Where(i => states[i.Key].State != CoverageDocumentState.None).ToList();
        if (relevant.Count == 0)
            return;

        var items = LoadItems(context, relevant.Select(i => i.Key).ToList());
        if (items.Count == 0)
            return;

        var itemKeys = items.Select(i => i.Key!.Value).ToList();
        var links = LoadLinks(context, itemKeys);
        var now = DateTime.Now;

        var creating = new List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State)>();
        foreach (var invoice in relevant)
        {
            var (state, reason) = states[invoice.Key];
            var invoiceItems = items.Where(i => i.SalesInvoiceKey == invoice.Key).ToList();
            var invoiceLinks = links.Where(l => invoiceItems.Any(i => i.Key == l.SalesInvoiceItemKey)).ToList();

            if (state == CoverageDocumentState.Dead)
            {
                foreach (var link in invoiceLinks.Where(l => l.Status != FiscalCoverageStatus.Reversed))
                {
                    link.Status = FiscalCoverageStatus.Reversed;
                    link.ReversedAt = now;
                    link.ReversedBy = userName;
                    link.ReversalReason = reason;
                    context.Entry(link).DetectChanges();
                }
                continue;
            }

            if (state == CoverageDocumentState.Active)
                foreach (var link in invoiceLinks.Where(l => l.Status == FiscalCoverageStatus.Pending))
                {
                    link.Status = FiscalCoverageStatus.Active;
                    context.Entry(link).DetectChanges();
                }

            if (invoice.InvoiceType is not (SalesInvoiceType.Normal or SalesInvoiceType.Return))
                continue;

            foreach (var item in invoiceItems)
            {
                var itemLinks = invoiceLinks.Where(l => l.SalesInvoiceItemKey == item.Key);
                // Vínculo estornado à mão continua fora enquanto a NF viver, mesmo depois de estornar e refazer a
                // confirmação: quem refaz é o usuário, pelo "Vincular saldo".
                if (itemLinks.Any(l => l.Status != FiscalCoverageStatus.Reversed || l.ReversedManually))
                    continue;
                creating.Add((invoice, item, state));
            }
        }

        if (creating.Count > 0)
            Create(context, creating, now, userName);
    }

    private static void Create(DbContext context,
        List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State)> creating, DateTime now, string userName)
    {
        var allocations = LoadAllocations(context, creating.Select(c => c.Item.Key!.Value).ToList());

        var planned = new List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State, List<(Guid Contract, decimal Weight)> Weights)>();
        foreach (var (invoice, item, state) in creating)
        {
            var isReturn = invoice.InvoiceType == SalesInvoiceType.Return;
            // Volume líquido por contrato: a NF normal cobre o que consome (+); a devolução, o que restaura (−).
            var weights = allocations
                .Where(a => a.SalesInvoiceItemKey == item.Key)
                .GroupBy(a => a.SalesContractKey)
                .Select(g => (Contract: g.Key, Weight: isReturn ? -g.Sum(a => a.Volume) : g.Sum(a => a.Volume)))
                .Where(w => w.Weight > 0)
                .OrderBy(w => w.Contract)
                .ToList();
            if (weights.Count == 0)
                continue;
            if (isReturn && item.SalesInvoiceItemOriginKey is null)
                continue;
            planned.Add((invoice, item, state, weights));
        }

        if (planned.Count == 0)
            return;

        var itemCodes = planned.Select(p => p.Item.ItemCode).Distinct().ToList();
        var complements = context.Set<ItemComplement>().AsNoTracking()
            .Where(c => itemCodes.Contains(c.ItemCode))
            .ToList()
            .ToDictionary(c => c.ItemCode, StringComparer.OrdinalIgnoreCase);

        var originLoads = LoadOriginLoads(context, planned
            .Where(p => p.Invoice.InvoiceType == SalesInvoiceType.Return)
            .Select(p => p.Item.SalesInvoiceItemOriginKey!.Value)
            .Distinct()
            .ToList());

        foreach (var (invoice, item, state, weights) in planned)
        {
            var factor = PurchaseFiscalReconciliationRules.KgFactor(item.UnitOfMeasureCode, complements.GetValueOrDefault(item.ItemCode))
                         ?? throw new DefaultException(
                             $"O produto {item.ItemCode} não tem conversão de {item.UnitOfMeasureCode} para kg. Cadastre o fator no complemento do produto.");

            var isReturn = invoice.InvoiceType == SalesInvoiceType.Return;
            var sign = isReturn ? -1m : 1m;
            var lineKg = Math.Round(item.Quantity * factor, 3, MidpointRounding.ToEven);
            var deliveryKey = isReturn ? item.SalesInvoiceItemOriginKey!.Value : item.Key!.Value;
            var loadKey = isReturn ? originLoads.GetValueOrDefault(deliveryKey) : invoice.ShipmentLoadKey;

            foreach (var (contractKey, quantity, amount) in FiscalCoverageRules.Split(lineKg, item.Total, weights))
            {
                context.Set<FiscalCoverageLink>().Add(new FiscalCoverageLink
                {
                    Key = Guid.NewGuid(),
                    SalesInvoiceItemKey = item.Key!.Value,
                    SalesContractKey = contractKey,
                    DeliveryItemKey = deliveryKey,
                    ShipmentLoadKey = loadKey,
                    Quantity = sign * quantity,
                    Amount = sign * amount,
                    Kind = isReturn ? FiscalCoverageKind.Return : FiscalCoverageKind.Invoice,
                    Origin = FiscalCoverageOrigin.System,
                    Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
                    CreatedAt = now,
                    CreatedBy = userName,
                });
            }
        }
    }

    /// <summary>Documentos com os valores correntes: o rastreado vence o banco; o apagado sai.</summary>
    private static List<SalesInvoice> LoadInvoices(DbContext context, List<Guid> keys)
    {
        var tracked = context.ChangeTracker.Entries<SalesInvoice>()
            .Where(e => keys.Contains(e.Entity.Key))
            .ToList();
        var result = tracked.Where(e => e.State != EntityState.Deleted).Select(e => e.Entity).ToList();

        var missing = keys.Except(tracked.Select(e => e.Entity.Key)).ToList();
        if (missing.Count > 0)
            result.AddRange(context.Set<SalesInvoice>().AsNoTracking().Where(i => missing.Contains(i.Key)).ToList());
        return result;
    }

    /// <summary>Linhas dos documentos: banco + rastreadas (correntes), sem as apagadas.</summary>
    private static List<SalesInvoiceItem> LoadItems(DbContext context, List<Guid> invoiceKeys)
    {
        var nullableKeys = invoiceKeys.Select(k => (Guid?)k).ToList();
        var byKey = context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => nullableKeys.Contains(i.SalesInvoiceKey))
            .ToList()
            .Where(i => i.Key != null)
            .ToDictionary(i => i.Key!.Value);

        foreach (var entry in context.ChangeTracker.Entries<SalesInvoiceItem>())
        {
            if (entry.Entity.Key is not { } key)
                continue;
            if (entry.State == EntityState.Deleted)
                byKey.Remove(key);
            else if (entry.Entity.SalesInvoiceKey is { } owner && invoiceKeys.Contains(owner))
                byKey[key] = entry.Entity;
            else
                byKey.Remove(key);
        }

        return byKey.Values.ToList();
    }

    /// <summary>Vínculos das linhas, rastreados (a sincronização muda a situação deles) + os adicionados nesta gravação.</summary>
    private static List<FiscalCoverageLink> LoadLinks(DbContext context, List<Guid> itemKeys)
    {
        var links = context.Set<FiscalCoverageLink>()
            .Where(l => itemKeys.Contains(l.SalesInvoiceItemKey))
            .ToList();

        var known = links.Select(l => l.Key).ToHashSet();
        foreach (var entry in context.ChangeTracker.Entries<FiscalCoverageLink>())
            if (entry.State == EntityState.Added && itemKeys.Contains(entry.Entity.SalesInvoiceItemKey) && known.Add(entry.Entity.Key))
                links.Add(entry.Entity);

        return links;
    }

    /// <summary>Alocações dos itens: banco + rastreadas (correntes), sem as apagadas.</summary>
    private static List<SalesContractAllocation> LoadAllocations(DbContext context, List<Guid> itemKeys)
    {
        var byKey = context.Set<SalesContractAllocation>().AsNoTracking()
            .Where(a => itemKeys.Contains(a.SalesInvoiceItemKey))
            .ToList()
            .ToDictionary(a => a.Key);

        foreach (var entry in context.ChangeTracker.Entries<SalesContractAllocation>())
        {
            if (entry.State == EntityState.Deleted || !itemKeys.Contains(entry.Entity.SalesInvoiceItemKey))
                byKey.Remove(entry.Entity.Key);
            else
                byKey[entry.Entity.Key] = entry.Entity;
        }

        return byKey.Values.ToList();
    }

    /// <summary>Carga do documento de origem de cada entrega devolvida.</summary>
    private static Dictionary<Guid, Guid?> LoadOriginLoads(DbContext context, List<Guid> originItemKeys)
    {
        if (originItemKeys.Count == 0)
            return [];

        var nullableKeys = originItemKeys.Select(k => (Guid?)k).ToList();
        return context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => nullableKeys.Contains(i.Key))
            .Select(i => new { Key = i.Key!.Value, i.SalesInvoice!.ShipmentLoadKey })
            .ToList()
            .ToDictionary(i => i.Key, i => i.ShipmentLoadKey);
    }
}
