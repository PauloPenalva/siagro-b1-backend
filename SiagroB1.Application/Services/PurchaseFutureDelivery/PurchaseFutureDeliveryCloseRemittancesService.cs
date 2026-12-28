using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// "Encerrar remessas" e "Reabrir remessas" da NF mãe (GAC-1226 parte B, spec §8): encerrada, o que falta remeter vira pendência
/// de devolução mesmo com o contrato aberto. Não mexe em título, vínculo nem SAP, e a caixa de recebidas não muda com isso.
/// </summary>
public class PurchaseFutureDeliveryCloseRemittancesService(IUnitOfWork db, IConfiguration configuration,
    NfeNumberReservationService reservation)
{
    public const string ReasonRequiredMessage = "Informe o motivo.";
    public const string ReasonTooLongMessage = "O motivo deve ter até 500 caracteres.";
    public const string NotConfirmedMessage = "Só NF mãe confirmada pode ter as remessas encerradas.";
    public const string AlreadyClosedMessage = "As remessas desta NF mãe já estão encerradas.";
    public const string NotClosedMessage = "As remessas desta NF mãe não estão encerradas.";

    /// <summary>Tamanho da coluna <see cref="PurchaseInvoice.FutureDeliveryClosedReason"/>.</summary>
    private const int MaxReasonLength = 500;

    public async Task CloseAsync(Guid key, string? reason, string userName)
    {
        await PurchaseFutureDeliveryActionRules.EnsureEnabledAsync(db, configuration);

        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text))
            throw new DefaultException(ReasonRequiredMessage);
        if (text.Length > MaxReasonLength)
            throw new DefaultException(ReasonTooLongMessage);

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, key);

        var mother = await LoadMotherAsync(key);
        if (mother.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(NotConfirmedMessage);
        if (mother.FutureDeliveryClosedAt is not null)
            throw new DefaultException(AlreadyClosedMessage);

        mother.FutureDeliveryClosedAt = DateTime.Now;
        mother.FutureDeliveryClosedBy = userName;
        mother.FutureDeliveryClosedReason = text;
        await PurchaseFutureDeliveryActionRules.SaveAsync(db, mother, userName);
    }

    /// <summary>
    /// Não exige documento confirmado: a mãe encerrada que voltou a Pendente (cancelada no SAP) só pode ter a entrega futura
    /// alterada depois de reaberta.
    /// </summary>
    public async Task ReopenAsync(Guid key, string userName)
    {
        await PurchaseFutureDeliveryActionRules.EnsureEnabledAsync(db, configuration);

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, key);

        var mother = await LoadMotherAsync(key);
        if (mother.FutureDeliveryClosedAt is null)
            throw new DefaultException(NotClosedMessage);

        mother.FutureDeliveryClosedAt = null;
        mother.FutureDeliveryClosedBy = null;
        mother.FutureDeliveryClosedReason = null;
        await PurchaseFutureDeliveryActionRules.SaveAsync(db, mother, userName);
    }

    private async Task<PurchaseInvoice> LoadMotherAsync(Guid key)
    {
        var invoice = await PurchaseFutureDeliveryActionRules.LoadAsync(db, key);
        return invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother
            ? invoice
            : throw new DefaultException(PurchaseFutureDeliveryBalanceService.NotAMotherMessage);
    }
}
