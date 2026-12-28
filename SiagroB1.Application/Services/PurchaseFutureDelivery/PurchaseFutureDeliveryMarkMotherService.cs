using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// "Marcar como NF mãe" (GAC-1226 parte B, spec §6.3): o documento comum já confirmado passa a NF mãe, e os vínculos vigentes só
/// de contrato, a vínculos de NF mãe. É a única troca de papel aceita com vínculo vigente. Não grava nada no SAP e não tem
/// desfazer: para voltar atrás, estorna-se a confirmação.
/// </summary>
/// <remarks>
/// Papel, vínculos e títulos firmes vão num único <c>SaveChanges</c>: se um título for recusado, nada é gravado. O número do título
/// é tirado antes, em conexão própria, como em todo firme.
/// </remarks>
public class PurchaseFutureDeliveryMarkMotherService(IUnitOfWork db, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseFutureDeliveryRules rules, FinancialDocumentsFirmSyncService firmSync,
    ILogger<PurchaseFutureDeliveryMarkMotherService>? logger = null)
{
    public const string NotConfirmedMessage = "Só documento confirmado pode ser marcado como NF mãe.";
    public const string AlreadyHasRoleMessage = "Este documento já é NF mãe ou remessa de entrega futura.";
    public const string DeliveryLinksMessage = "Estorne os vínculos com entregas antes de marcar como NF mãe.";
    /// <summary>{0} = código do contrato.</summary>
    public const string ContractNotApprovedMessage = "Reabra o contrato {0} antes de marcar como NF mãe.";

    public async Task ExecuteAsync(Guid key, string userName)
    {
        await PurchaseFutureDeliveryActionRules.EnsureEnabledAsync(db, configuration);

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, key);

        var invoice = await PurchaseFutureDeliveryActionRules.LoadAsync(db, key);
        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(NotConfirmedMessage);
        if (invoice.FutureDeliveryRole != PurchaseFutureDeliveryRole.None)
            throw new DefaultException(AlreadyHasRoleMessage);

        invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        await rules.EnsureRoleAllowedAsync(invoice);
        await EnsureNotTiedToOtherDocumentAsync(invoice);

        var links = await PurchaseFutureDeliveryRules.LiveCoverageLinks(db.Context, key).AsTracking().ToListAsync();
        // A conciliação antiga não convertida sempre tem romaneio.
        if (links.Any(l => l.StorageTransactionKey is not null)
            || await PurchaseFutureDeliveryRules.UnconvertedReconciliations(db.Context, key).AnyAsync())
            throw new DefaultException(DeliveryLinksMessage);

        if (await UnapprovedContractCodes(db.Context, key).FirstOrDefaultAsync() is { } contractCode)
            throw new DefaultException(string.Format(ContractNotApprovedMessage, contractCode));

        foreach (var link in links)
        {
            // O Kind antes do sync: ele decide pela entidade que recebe.
            link.Kind = FiscalCoverageKind.FutureDeliveryInvoice;
            await firmSync.EnqueueCoverageSyncAsync(link, userName, stagedRole: invoice.FutureDeliveryRole);
        }

        await PurchaseFutureDeliveryActionRules.SaveAsync(db, invoice, userName);

        await ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, invoice, logger);
    }

    /// <summary>
    /// O que as regras do papel não olham, porque na gravação normal é outro passo que trata: o documento Normal que aponta outro
    /// (na gravação o ponteiro sai em silêncio) e o que já tem devolução (a da NF mãe ainda não existe).
    /// </summary>
    private async Task EnsureNotTiedToOtherDocumentAsync(PurchaseInvoice invoice)
    {
        if (invoice.PurchaseInvoiceOriginKey is not null)
            throw new DefaultException(PurchaseFutureDeliveryRules.NotAllowedMessage);
        if (await PurchaseFutureDeliveryRules.LiveReturns(db.Context, invoice.Key).AnyAsync())
            throw new DefaultException(PurchaseFutureDeliveryRules.ReturnNotAvailableMessage);
    }

    /// <summary>
    /// Contratos, pelo código, com vínculo vigente do documento e fora de Aprovado: o mesmo critério do vínculo à mão
    /// (<c>PurchaseCoverageLinkRules.EnsureAsync</c>). O contrato encerrado não pode ganhar título firme em aberto.
    /// </summary>
    internal static IQueryable<string> UnapprovedContractCodes(AppDbContext context, Guid key) =>
        PurchaseFutureDeliveryRules.LiveCoverageLinks(context, key)
            .Where(l => l.PurchaseContract!.Status != ContractStatus.Approved)
            .OrderBy(l => l.PurchaseContract!.Code)
            .Select(l => l.PurchaseContract!.Code!);
}
