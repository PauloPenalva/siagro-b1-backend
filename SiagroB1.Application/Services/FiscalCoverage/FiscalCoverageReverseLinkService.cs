using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// "Estornar vínculo" (GAC-1226 §5.4): motivo obrigatório; não cancela a NF, devolve o saldo da linha e reabre a
/// pendência. Marca <see cref="FiscalCoverageLink.ReversedManually"/>: a sincronização não recria o vínculo enquanto a NF
/// viver. Vale para qualquer vínculo vigente, devolução inclusive. A situação é lida do banco com as travas dos documentos
/// da NF e da entrega tomadas.
/// </summary>
public class FiscalCoverageReverseLinkService(AppDbContext context, IConfiguration configuration, NfeNumberReservationService reservation,
    FinancialDocumentsFirmSyncService? firmSync = null)
{
    private const int MaxReasonLength = 500;

    public async Task ExecuteAsync(Guid linkKey, string? reason, string userName)
    {
        // O lado é dado do vínculo: o de compra tem ramo próprio; o da venda segue abaixo, como sempre foi.
        var side = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Key == linkKey)
            .Select(l => (FiscalCoverageSide?)l.Side)
            .FirstOrDefaultAsync();
        if (side == FiscalCoverageSide.Purchase)
        {
            await ReversePurchaseAsync(linkKey, reason, userName);
            return;
        }

        await FiscalCoverageManualGuard.SettingsAsync(context, configuration);

        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text))
            throw new DefaultException("Informe o motivo do estorno do vínculo.");
        if (text.Length > MaxReasonLength)
            throw new DefaultException($"O motivo do estorno deve ter até {MaxReasonLength} caracteres.");

        var owner = await context.FiscalCoverageLinks.AsNoTracking()
                        .Where(l => l.Key == linkKey && l.Side == FiscalCoverageSide.Sale)
                        .Select(l => new { Note = l.SalesInvoiceItem!.SalesInvoiceKey, Delivery = l.DeliveryItem!.SalesInvoiceKey })
                        .FirstOrDefaultAsync()
                    ?? throw new NotFoundException("Vínculo não encontrado.");

        // A NF e a entrega: a realocação da entrega (que move os vínculos dela) toma a mesma trava do documento da entrega.
        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation,
            new[] { owner.Note, owner.Delivery }.Where(k => k != null).Select(k => k!.Value).ToArray());

        var link = await FreshAsync(linkKey) ?? throw new NotFoundException("Vínculo não encontrado.");
        if (link.Status == FiscalCoverageStatus.Reversed)
            throw new DefaultException("Este vínculo já foi estornado.");

        await EnsureCustomerReturnStaysWithinNoteAsync(link);

        link.Status = FiscalCoverageStatus.Reversed;
        link.ReversedAt = DateTime.Now;
        link.ReversedBy = userName;
        link.ReversalReason = text;
        link.ReversedManually = true;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Estorno do vínculo de COMPRA (GAC-1226 A1): mesmo texto e limite de motivo da venda; trava o Documento de Entrada que
    /// carrega a cobertura antes de reler o vínculo; estorna e cancela o firme solto no mesmo <c>SaveChanges</c>
    /// (firme composto ou baixado recusa e nada é gravado). A permissão é conferida no controller.
    /// </summary>
    private async Task ReversePurchaseAsync(Guid linkKey, string? reason, string userName)
    {
        _ = await PurchaseCoverageSettings.TryReadAsync(context, configuration)
            ?? throw new DefaultException(PurchaseCoverageCreateLinkService.DisabledMessage);

        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text))
            throw new DefaultException("Informe o motivo do estorno do vínculo.");
        if (text.Length > MaxReasonLength)
            throw new DefaultException($"O motivo do estorno deve ter até {MaxReasonLength} caracteres.");

        var invoiceKey = await context.FiscalCoverageLinks.AsNoTracking()
                             .Where(l => l.Key == linkKey && l.Side == FiscalCoverageSide.Purchase)
                             .Select(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey)
                             .FirstOrDefaultAsync()
                         ?? throw new NotFoundException("Vínculo não encontrado.");

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoiceKey);

        var link = await FreshAsync(linkKey) ?? throw new NotFoundException("Vínculo não encontrado.");
        if (link.Status == FiscalCoverageStatus.Reversed)
            throw new DefaultException("Este vínculo já foi estornado.");

        // O firme primeiro: composto ou baixado recusa antes de o vínculo mudar.
        PurchaseFirmPayableRules.CancelLooseFirms(context, [link.Key], userName);
        PurchaseCoverageRules.Reverse(link, DateTime.Now, userName, text, manually: true);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }
    }

    /// <summary>
    /// Vínculo de devolução do cliente (GAC-1226 parte B): recusa o estorno que TIRA a soma com sinal dos vínculos da linha de
    /// [−teto, 0] (kg com a tolerância de 0,001); com a soma já fora, passa. Só o estorno manual passa por aqui; o do sistema (NF cancelada) não.
    /// Chamar com as travas tomadas.
    /// </summary>
    private async Task EnsureCustomerReturnStaysWithinNoteAsync(FiscalCoverageLink link)
    {
        if (link.Kind != FiscalCoverageKind.FiscalReturn || link.SalesInvoiceItemKey == null)
            return;

        var line = await context.SalesInvoicesItems.AsNoTracking().FirstOrDefaultAsync(i => i.Key == link.SalesInvoiceItemKey);
        var note = line?.SalesInvoiceKey == null
            ? null
            : await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == line.SalesInvoiceKey);
        if (line == null || note == null || !FiscalCoverageRules.IsCustomerReturn(note))
            return;

        decimal? factor = null;
        if (!line.ValueOnly)
        {
            var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == line.ItemCode);
            factor = PurchaseFiscalReconciliationRules.KgFactor(line.UnitOfMeasureCode, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(line.ItemCode, line.UnitOfMeasureCode));
        }

        var (ceilingKg, ceilingAmount) = FiscalCoverageRules.AdjustmentCeiling(line, factor);
        var current = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.SalesInvoiceItemKey == line.Key && l.Status != FiscalCoverageStatus.Reversed)
            .Select(l => new { l.Key, l.Quantity, l.Amount })
            .ToListAsync();
        var currentKg = current.Sum(l => l.Quantity);
        var currentAmount = current.Sum(l => l.Amount);
        var thisLink = current.FirstOrDefault(l => l.Key == link.Key);
        var withoutKg = currentKg - (thisLink?.Quantity ?? 0m);
        var withoutAmount = currentAmount - (thisLink?.Amount ?? 0m);

        // Só recusa o estorno que TIRA a soma da NF: dentro hoje (kg e R$) e fora sem o vínculo (kg ou R$). Com a soma já fora
        // (ex.: o sistema estornou o vínculo do outro sinal), o estorno manual passa.
        var insideNow = FiscalCoverageRules.IsWithinSignedAdjustment(ceilingKg, ceilingAmount, currentKg, currentAmount, 0m, 0m);
        var insideWithout = FiscalCoverageRules.IsWithinSignedAdjustment(ceilingKg, ceilingAmount, withoutKg, withoutAmount, 0m, 0m);
        if (insideNow && !insideWithout)
            throw new DefaultException(
                "Estornar este vínculo deixaria o rateio da devolução do cliente fora da NF: estorne antes os vínculos do outro sinal.");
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
