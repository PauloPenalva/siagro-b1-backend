using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// "Estornar vínculo" (GAC-1226 §5.4): motivo obrigatório; não cancela a NF, devolve o saldo da linha e reabre a
/// pendência. Marca <see cref="FiscalCoverageLink.ReversedManually"/>: a sincronização não recria o vínculo enquanto a NF
/// viver. Vale para qualquer vínculo vigente, devolução inclusive. A situação é lida do banco com as travas dos documentos
/// da NF e da entrega tomadas.
/// </summary>
public class FiscalCoverageReverseLinkService(AppDbContext context, IConfiguration configuration, NfeNumberReservationService reservation)
{
    private const int MaxReasonLength = 500;

    public async Task ExecuteAsync(Guid linkKey, string? reason, string userName)
    {
        await FiscalCoverageManualGuard.SettingsAsync(context, configuration);

        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text))
            throw new DefaultException("Informe o motivo do estorno do vínculo.");
        if (text.Length > MaxReasonLength)
            throw new DefaultException($"O motivo do estorno deve ter até {MaxReasonLength} caracteres.");

        var owner = await context.FiscalCoverageLinks.AsNoTracking()
                        .Where(l => l.Key == linkKey)
                        .Select(l => new { Note = l.SalesInvoiceItem!.SalesInvoiceKey, Delivery = l.DeliveryItem!.SalesInvoiceKey })
                        .FirstOrDefaultAsync()
                    ?? throw new NotFoundException("Vínculo não encontrado.");

        // A NF e a entrega: a realocação da entrega (que move os vínculos dela) toma a mesma trava do documento da entrega.
        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation,
            new[] { owner.Note, owner.Delivery }.Where(k => k != null).Select(k => k!.Value).ToArray());

        var link = await FreshAsync(linkKey) ?? throw new NotFoundException("Vínculo não encontrado.");
        if (link.Status == FiscalCoverageStatus.Reversed)
            throw new DefaultException("Este vínculo já foi estornado.");

        link.Status = FiscalCoverageStatus.Reversed;
        link.ReversedAt = DateTime.Now;
        link.ReversedBy = userName;
        link.ReversalReason = text;
        link.ReversedManually = true;
        await context.SaveChangesAsync();
    }

    /// <summary>O vínculo como está no banco agora: o já rastreado pela requisição é recarregado, não confiado.</summary>
    private async Task<FiscalCoverageLink?> FreshAsync(Guid linkKey)
    {
        var tracked = context.ChangeTracker.Entries<FiscalCoverageLink>().FirstOrDefault(e => e.Entity.Key == linkKey);
        if (tracked is null)
            return await context.FiscalCoverageLinks.FirstOrDefaultAsync(l => l.Key == linkKey);

        await tracked.ReloadAsync();
        return tracked.State == EntityState.Detached ? null : tracked.Entity;
    }
}
