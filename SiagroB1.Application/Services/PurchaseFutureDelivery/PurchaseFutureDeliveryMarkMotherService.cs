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

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// "Marcar como NF mãe" (GAC-1226 parte B, spec §6.3): o documento comum já confirmado passa a NF mãe, e os vínculos vigentes só
/// de contrato, a vínculos de NF mãe. É a única troca de papel aceita com vínculo vigente. Não grava nada no SAP e não tem
/// desfazer: para voltar atrás, estorna-se a confirmação.
/// </summary>
/// <remarks>
/// O firme de cada vínculo é pedido DEPOIS de gravado o papel, porque o sync relê o documento do banco, e fora de transação, por
/// causa da numeração. Se ele falhar, a marcação é desfeita: NF mãe sem o título ficaria sem conserto pela tela.
/// </remarks>
public class PurchaseFutureDeliveryMarkMotherService(IUnitOfWork db, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseFutureDeliveryRules rules, FinancialDocumentsFirmSyncService firmSync,
    ILogger<PurchaseFutureDeliveryMarkMotherService>? logger = null)
{
    public const string NotConfirmedMessage = "Só documento confirmado pode ser marcado como NF mãe.";
    public const string AlreadyHasRoleMessage = "Este documento já é NF mãe ou remessa de entrega futura.";
    public const string DeliveryLinksMessage = "Estorne os vínculos com entregas antes de marcar como NF mãe.";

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

        foreach (var link in links)
            link.Kind = FiscalCoverageKind.FutureDeliveryInvoice;
        await PurchaseFutureDeliveryActionRules.SaveAsync(db, invoice, userName);

        try
        {
            foreach (var link in links)
                await firmSync.EnqueueCoverageSyncAsync(link, userName);
            await PurchaseFutureDeliveryActionRules.SaveAsync(db);
        }
        catch (Exception e)
        {
            await UndoAsync(key, links.Select(l => l.Key).ToList(), e);
            throw;
        }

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

    /// <summary>Volta o papel e os vínculos ao que eram. Uma falha aqui vai para o log e não esconde a original.</summary>
    private async Task UndoAsync(Guid key, List<Guid> linkKeys, Exception cause)
    {
        logger?.LogError(cause, "Título firme da NF mãe {Key} não gerado; desfazendo a marcação.", key);
        try
        {
            // Tira do contexto os títulos que não puderam ser gravados.
            db.Context.ChangeTracker.Clear();
            var invoice = await PurchaseFutureDeliveryActionRules.LoadAsync(db, key);
            invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.None;
            foreach (var link in await db.Context.FiscalCoverageLinks.Where(l => linkKeys.Contains(l.Key)).ToListAsync())
                link.Kind = FiscalCoverageKind.Invoice;
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Marcação da NF mãe {Key} não desfeita: ela ficou sem o título firme.", key);
        }
    }
}
