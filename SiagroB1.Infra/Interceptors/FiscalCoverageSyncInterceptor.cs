using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Infra.Interceptors;

/// <summary>
/// Cobertura fiscal (GAC-1226 §5.3): os vínculos automáticos acompanham, na mesma gravação, todo caminho que muda um
/// documento de saída ou a alocação de contrato dele — confirmação, faturamento da carga, recusa, NF-e autorizada,
/// nota informada, cancelamento, estorno, sincronização com o SAP, PATCH direto. Documento afetado: <c>SalesInvoice</c>
/// nova ou com situação, NF-e, cancelamento no SAP, chave conferida, nota do cliente ou "Sem NF" alterado, e o documento do item de
/// toda <c>SalesContractAllocation</c> criada, alterada ou apagada. Sem nenhum, retorna antes de qualquer consulta.
/// Só em SAPB1 com a cobertura ligada (<see cref="SapIntegrationSettings.FiscalCoverageEnabled"/>).
/// Não grava: acrescenta ao change tracker (<see cref="FiscalCoverageLinkSync"/>); uma implementação síncrona atende os
/// dois caminhos do SaveChanges, como nos outros interceptores.
/// </summary>
public class FiscalCoverageSyncInterceptor(bool isStandalone) : SaveChangesInterceptor
{
    private const int SettingsKey = 1;

    private static readonly string[] InvoiceProperties =
    [
        nameof(SalesInvoice.InvoiceStatus),
        nameof(SalesInvoice.NfeStatus),
        nameof(SalesInvoice.SapNoteCancelledAt),
        nameof(SalesInvoice.FiscalKeyVerifiedAt),
        nameof(SalesInvoice.TaxDocumentIssuedByThirdParty),
        nameof(SalesInvoice.TaxDocumentNumber),
        // "Sem NF" ligado ou desligado no documento já confirmado (SalesInvoicesSetDocumentNumberService).
        nameof(SalesInvoice.WithoutTaxDocument),
        nameof(SalesInvoice.TaxDocumentKind),
    ];

    private static readonly string[] AllocationProperties =
    [
        nameof(SalesContractAllocation.SalesInvoiceItemKey),
        nameof(SalesContractAllocation.SalesContractKey),
        nameof(SalesContractAllocation.Volume),
    ];

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null) Sync(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) Sync(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Sync(DbContext context)
    {
        if (isStandalone || context.Model.FindEntityType(typeof(FiscalCoverageLink)) is null)
            return;

        var invoiceKeys = new HashSet<Guid>();
        var users = new Dictionary<Guid, string>();
        var itemKeys = new HashSet<Guid>();
        var itemUsers = new Dictionary<Guid, string>();
        var trackedItems = new Dictionary<Guid, Guid?>();

        foreach (var entry in context.ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case SalesInvoice invoice:
                    if (UserOf(entry) is { } user) users[invoice.Key] = user;
                    if (entry.State == EntityState.Added || (entry.State == EntityState.Modified && AnyChanged(entry, InvoiceProperties)))
                        invoiceKeys.Add(invoice.Key);
                    break;
                case SalesInvoiceItem { Key: { } key } item when entry.State != EntityState.Deleted:
                    trackedItems[key] = item.SalesInvoiceKey;
                    // Total da linha da nota do SAP lido agora: o vínculo passa a valer o da nota (FiscalCoverageSapAmountService).
                    if (entry.State == EntityState.Modified && item.SalesInvoiceKey is { } owner
                        && AnyChanged(entry, [nameof(SalesInvoiceItem.SapLineTotal)]))
                        invoiceKeys.Add(owner);
                    break;
                case SalesContractAllocation allocation:
                    // Quem moveu a entrega de contrato: a realocação carimba a linha nova, não o documento.
                    if (entry.State == EntityState.Added && !string.IsNullOrWhiteSpace(allocation.ApprovedBy))
                        itemUsers[allocation.SalesInvoiceItemKey] = allocation.ApprovedBy;

                    if (entry.State is EntityState.Added or EntityState.Deleted)
                        itemKeys.Add(allocation.SalesInvoiceItemKey);
                    else if (entry.State == EntityState.Modified && AnyChanged(entry, AllocationProperties))
                    {
                        itemKeys.Add(allocation.SalesInvoiceItemKey);
                        itemKeys.Add((Guid)entry.Property(nameof(SalesContractAllocation.SalesInvoiceItemKey)).OriginalValue!);
                    }
                    break;
            }
        }

        if (invoiceKeys.Count == 0 && itemKeys.Count == 0)
            return;

        var settings = context.Set<SapIntegrationSettings>().AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate })
            .FirstOrDefault();
        if (settings is not { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } startDate })
            return;

        // Documento do item de cada alocação: o rastreado vence o banco.
        var owners = new List<(Guid Item, Guid Invoice)>();
        var unresolved = new List<Guid?>();
        foreach (var itemKey in itemKeys)
        {
            if (trackedItems.TryGetValue(itemKey, out var owner))
            {
                if (owner is { } invoiceKey) owners.Add((itemKey, invoiceKey));
            }
            else unresolved.Add(itemKey);
        }
        if (unresolved.Count > 0)
            owners.AddRange(context.Set<SalesInvoiceItem>().AsNoTracking()
                .Where(i => unresolved.Contains(i.Key) && i.SalesInvoiceKey != null)
                .Select(i => new { Item = i.Key!.Value, Invoice = i.SalesInvoiceKey!.Value })
                .AsEnumerable()
                .Select(i => (i.Item, i.Invoice)));
        foreach (var (item, invoice) in owners)
        {
            invoiceKeys.Add(invoice);
            if (itemUsers.TryGetValue(item, out var user)) users.TryAdd(invoice, user);
        }

        foreach (var group in invoiceKeys.GroupBy(k => users.GetValueOrDefault(k, FiscalCoverageLinkSync.SystemUserName)))
            FiscalCoverageLinkSync.ApplyDetected(context, group.ToList(), startDate.Date, group.Key);
    }

    private static bool AnyChanged(EntityEntry entry, string[] properties) =>
        properties.Any(name =>
        {
            var property = entry.Property(name);
            return property.IsModified && !Equals(property.OriginalValue, property.CurrentValue);
        });

    /// <summary>
    /// Quem fez: <c>CanceledBy</c>, <c>UpdatedBy</c> ou <c>ApprovedBy</c> (a confirmação) carimbado nesta gravação (no
    /// documento novo, o que veio nele); senão "Sistema". O estorno da confirmação limpa o <c>ApprovedBy</c> e fica "Sistema".
    /// </summary>
    private static string? UserOf(EntityEntry entry)
    {
        foreach (var name in new[] { nameof(SalesInvoice.CanceledBy), nameof(SalesInvoice.UpdatedBy), nameof(SalesInvoice.ApprovedBy) })
        {
            var property = entry.Property(name);
            var stamped = entry.State == EntityState.Added || (entry.State == EntityState.Modified && property.IsModified);
            if (stamped && property.CurrentValue is string user && !string.IsNullOrWhiteSpace(user))
                return user;
        }
        return null;
    }
}
