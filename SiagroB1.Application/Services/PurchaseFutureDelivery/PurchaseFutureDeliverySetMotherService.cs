using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// "Informar NF mãe" (GAC-1226 parte B, spec §10.2): a remessa adotada do SAP pode nascer confirmada sem a NF mãe, quando ela
/// ainda não estava no Siagro. Só preenche os ponteiros do documento e das linhas e tira o aviso da falta dela: não cria
/// vínculo, não muda a situação e não grava nada no SAP. A remessa comum informa a mãe na edição, antes de confirmar.
/// </summary>
public class PurchaseFutureDeliverySetMotherService(IUnitOfWork db, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseFutureDeliveryRules rules,
    ILogger<PurchaseFutureDeliverySetMotherService>? logger = null)
{
    public const string NotAdoptedRemittanceMessage =
        "Só remessa confirmada e adotada do SAP recebe a NF mãe por esta ação.";
    public const string AlreadyHasMotherMessage = "Esta remessa já tem NF mãe informada.";

    /// <param name="motherKey">Nula (parâmetro ausente) recebe a recusa de NF mãe inválida.</param>
    public async Task ExecuteAsync(Guid key, Guid? motherKey, string userName)
    {
        await PurchaseFutureDeliveryActionRules.EnsureEnabledAsync(db, configuration);

        // A mãe também: sem a trava dela, um cancelamento no mesmo instante não veria esta remessa. As duas são lidas depois.
        await using var documentLocks = await FiscalCoverageManualGuard.LockAsync(reservation, motherKey is { } mother ? [key, mother] : [key]);

        var remittance = await PurchaseFutureDeliveryActionRules.LoadAsync(db, key);
        if (remittance is not
            {
                FutureDeliveryRole: PurchaseFutureDeliveryRole.Remittance, InvoiceStatus: InvoiceStatus.Confirmed, SapAdopted: true,
            })
            throw new DefaultException(NotAdoptedRemittanceMessage);
        if (remittance.PurchaseInvoiceOriginKey is not null)
            throw new DefaultException(AlreadyHasMotherMessage);

        remittance.PurchaseInvoiceOriginKey = motherKey;
        await rules.EnsureNoLiveCoverageWhenChangingAsync(remittance);
        await rules.EnsureMotherAsync(remittance);
        if (remittance.SapPendingReason == PurchaseFutureDeliveryRules.MissingMotherWarning)
            PurchaseInvoiceSapTracking.ClearPending(remittance);
        await PurchaseFutureDeliveryActionRules.SaveAsync(db, remittance, userName);

        // A linha da remessa e a da NF mãe, que ela passa a consumir.
        await ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, remittance, logger);
    }
}
