using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// Trava de quem CRIA vínculo de compra: a do documento e, na remessa de entrega futura, também a da NF mãe. O estorno do
/// vínculo da mãe só toma a trava da mãe; sem ela aqui, os dois passariam ao mesmo tempo e a entrega ficaria coberta por
/// uma remessa sem título por trás. Quem chama valida contra o banco DEPOIS da trava.
/// </summary>
internal static class PurchaseCoverageDocumentLock
{
    public static async Task<IAsyncDisposable> LockAsync(AppDbContext context, NfeNumberReservationService reservation,
        params Guid[] documentKeys)
    {
        var mothers = await MothersOf(context, documentKeys).ToListAsync();
        var held = await FiscalCoverageManualGuard.LockAsync(reservation, [.. documentKeys, .. mothers]);
        try
        {
            // A mãe foi lida antes da trava: se a remessa trocou de mãe nesse meio-tempo, a trava tomada é a da antiga.
            if ((await MothersOf(context, documentKeys).ToListAsync()).Except(mothers).Any())
                throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }

        return held;
    }

    internal static IQueryable<Guid> MothersOf(AppDbContext context, IReadOnlyCollection<Guid> documentKeys) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => documentKeys.Contains(i.Key) && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance
                        && i.PurchaseInvoiceOriginKey != null)
            .Select(i => i.PurchaseInvoiceOriginKey!.Value)
            .Distinct();
}
