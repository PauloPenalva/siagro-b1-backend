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
/// nova ou com situação, NF-e, cancelamento no SAP, chave conferida ou nota do cliente alterada, e o documento do item de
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
                    break;
                case SalesContractAllocation allocation:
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
        var unresolved = new List<Guid?>();
        foreach (var itemKey in itemKeys)
        {
            if (trackedItems.TryGetValue(itemKey, out var owner))
            {
                if (owner is { } invoiceKey) invoiceKeys.Add(invoiceKey);
            }
            else unresolved.Add(itemKey);
        }
        if (unresolved.Count > 0)
            invoiceKeys.UnionWith(context.Set<SalesInvoiceItem>().AsNoTracking()
                .Where(i => unresolved.Contains(i.Key) && i.SalesInvoiceKey != null)
                .Select(i => i.SalesInvoiceKey!.Value)
                .ToList());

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
