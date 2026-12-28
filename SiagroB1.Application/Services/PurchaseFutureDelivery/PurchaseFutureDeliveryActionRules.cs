using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>O que as ações do fiscal na entrega futura (GAC-1226 parte B) têm em comum.</summary>
internal static class PurchaseFutureDeliveryActionRules
{
    /// <summary>Só SAPB1 com a cobertura fiscal de compra ligada; senão recusa.</summary>
    public static async Task EnsureEnabledAsync(IUnitOfWork db, IConfiguration configuration) =>
        _ = await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration)
            ?? throw new DefaultException(FiscalCoverageManualGuard.DisabledMessage);

    /// <summary>O documento, rastreado, com as linhas. Chamar com a trava tomada.</summary>
    public static async Task<PurchaseInvoice> LoadAsync(IUnitOfWork db, Guid key) =>
        await db.Context.PurchaseInvoices.Include(i => i.Items).FirstOrDefaultAsync(i => i.Key == key)
        ?? throw new NotFoundException("Documento de entrada não encontrado.");

    /// <summary>Carimba quem alterou e grava.</summary>
    public static async Task SaveAsync(IUnitOfWork db, PurchaseInvoice invoice, string userName)
    {
        invoice.UpdatedAt = DateTime.Now;
        invoice.UpdatedBy = userName;
        await SaveAsync(db);
    }

    public static async Task SaveAsync(IUnitOfWork db)
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }
    }
}
