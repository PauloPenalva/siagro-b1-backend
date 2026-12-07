using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Passos comuns do "Emitir NF-e" de documento de entrada emitido pelo SAP (contra-nota da fatia 4 e devolução de compra
/// da fatia 5): a trava <c>nfe:{Key}</c>, o mês do estoque fiscal e a leitura da situação logo depois da gravação.
/// </summary>
internal static class SapPurchaseNfeIssueSteps
{
    /// <summary>A trava <c>nfe:{Key}</c>; ocupada → <see cref="SapPurchaseInvoicePostService.BusyRefusal"/>.</summary>
    internal static async Task<IAsyncDisposable> LockAsync(NfeNumberReservationService emissionLock, Guid key)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            throw SapPurchaseInvoicePostService.BusyRefusal();
        }
    }

    /// <summary>O mês do estoque fiscal da data em que a nota entra (hoje na emissão nova; a data da nota na adoção).</summary>
    internal static Task EnsureStockMonthOpenAsync(IUnitOfWork db, string? branchCode, DateOnly day) =>
        new FiscalStockPeriodGuard(db).EnsureOpenIfDatedAsync(branchCode, day.ToDateTime(TimeOnly.MinValue));

    /// <summary>
    /// Ainda sob a trava: uma leitura da situação da NF-e logo depois, melhor esforço — a falha só vai para o log (a rodada
    /// lê de novo). Devolve o desfecho do documento relido.
    /// </summary>
    /// <param name="label">"contra-nota" ou "devolução", para o log.</param>
    internal static async Task<NfeIssueOutcomeDto> AfterSavedAsync(IUnitOfWork db, SapCounterNoteStatusApplier? statusApplier,
        ILogger logger, PurchaseInvoice document, string label)
    {
        if (statusApplier is not null)
        {
            try
            {
                await statusApplier.ApplyAsync(document, heldLock: true);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Situação da NF-e da {Document} {Key} não lida logo depois da emissão.", label, document.Key);
            }
        }

        db.Context.ChangeTracker.Clear();
        var saved = await db.Context.PurchaseInvoices.AsNoTracking().FirstAsync(i => i.Key == document.Key);
        return NfeIssueOutcomeDto.From(saved);
    }
}
