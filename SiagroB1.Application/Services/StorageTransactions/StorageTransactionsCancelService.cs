using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.Royalties;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.StorageTransactions;

public class StorageTransactionsCancelService(
    IUnitOfWork db,
    ShipmentReleasesRecalculateShippedService recalcShipped)
{
    public async Task ExecuteAsync(Guid key, string username, TransactionCode transactionCode = TransactionCode.StorageTransaction)
    {
        var doc = await db.Context.StorageTransactions
            .FirstOrDefaultAsync(x => x.Key == key) ??
                  throw new NotFoundException("Storage transaction not found.");

        AutomaticTechnicalLossGuard.EnsureNotAutomatic(doc, "cancelado");
        await RoyaltyRules.EnsureNoActiveWriteOffAsync(db.Context, doc.Key);
        await StorageDepositRules.EnsureTransactionsNotReconciledAsync(db.Context, [doc.Key]);
        await StorageCustodyGuard.EnsureTransactionsHaveNoCustodyAsync(db.Context, [doc.Key]);

        // Romaneio montado em carga não é cancelável/estornável por aqui: durante o
        // faturamento PARCIAL ele ainda está Confirmed, então um guard por status deixaria
        // passar e destruiria romaneio já faturado em parte. Por isso a condição é a presença
        // da CARGA, não o status — que é projeção da carga e oscila.
        if (doc.ShipmentLoadKey != null)
        {
            var loadCode = await db.Context.ShipmentLoads
                .Where(x => x.Key == doc.ShipmentLoadKey)
                .Select(x => x.Code)
                .FirstOrDefaultAsync();

            throw new ApplicationException(
                $"O romaneio {doc.Code} está montado na carga {loadCode}. " +
                "Cancele a carga na Montagem de Carga antes de cancelar o romaneio.");
        }

        // GAC-1237: perna de Expedição de Grãos (compra ou saída) só se desfaz junto com o par,
        // pelo Estornar Embarque. Vem depois do guard de carga, cuja mensagem é mais específica.
        await ShippingLegGuard.EnsureNotShippingLegAsync(db.Context, doc, "cancelado");

        // Devolução gerada pela RECUSA de uma carga. Ela tem ShipmentLoadKey NULO de propósito
        // (senão infla o volume embarcado da carga), então escapava do guard acima — e
        // cancelá-la por aqui derrubaria em silêncio o ReturnedToWarehouseQuantity da carga,
        // reabrindo-a para faturamento com a mercadoria já creditada em outro armazém.
        if (doc.RefusedFromShipmentLoadKey != null)
        {
            var refusedLoadCode = await db.Context.ShipmentLoads
                .Where(x => x.Key == doc.RefusedFromShipmentLoadKey)
                .Select(x => x.Code)
                .FirstOrDefaultAsync();

            // GAC-1213: o romaneio 18 também nasce da recusa, mas não devolve nada a armazém.
            var origin = doc.TransactionType == StorageTransactionType.TransitLoss
                ? "a quebra de trajeto"
                : "a devolução da recusa";

            throw new ApplicationException(
                $"O romaneio {doc.Code} é {origin} da carga {refusedLoadCode} e " +
                "não pode ser cancelado por aqui.");
        }

        // GAC-1181: o romaneio pertence a um transbordo — entrada (Receipt/TransshipmentReceipt)
        // OU, desde a fase 2, saída do lote (Shipment). Cancelá-lo por aqui deixaria o transbordo
        // apontando um romaneio cancelado e as liberações vivas.
        if (doc.ShipmentLoadTransshipmentKey != null)
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de um transbordo. Use Estornar Transbordo na " +
                "carga.");

        // Romaneio nascido de ou substituído por uma troca de liberação (GAC-1177): o estorno
        // 12/9, a Expedição nova 7/8, e a Expedição ORIGINAL substituída (que já saiu da carga).
        // Cancelá-lo por aqui destruiria o rastro da troca — quem desfaz esses romaneios é o
        // fluxo dela, nunca o caminho avulso de Romaneios.
        if (doc.ShippingReleaseChangeKey != null || doc.ReplacedByShippingReleaseChangeKey != null)
        {
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de uma troca de liberação e não pode ser cancelado por aqui.");
        }

        // Troca de fornecedor/armazém na alocação: o estorno 9 e o romaneio 8 novo carregam a chave
        // da troca, e o ORIGINAL é apontado por ela. Cancelá-lo por aqui destruiria o rastro da troca.
        if (doc.PurchaseTransactionChangeKey != null ||
            await db.Context.PurchaseTransactionChanges.AnyAsync(x => x.OriginalStorageTransactionKey == doc.Key))
        {
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de uma troca de fornecedor/armazém e não pode ser cancelado por aqui.");
        }

        // Mesmo caso, no fluxo LEGADO: a devolução gerada pelo retorno de um documento de saída
        // sem carga tem AS DUAS colunas acima nulas e escaparia dos dois guards. Cancelá-la por
        // aqui derrubaria o crédito do armazém em silêncio, e o grão ficaria sem lugar nenhum —
        // fora da nota, que está devolvida, e fora do estoque.
        if (doc.GeneratedByReturnInvoiceKey != null)
        {
            var invoiceNumber = await db.Context.SalesInvoices
                .Where(x => x.Key == doc.GeneratedByReturnInvoiceKey)
                .Select(x => x.InvoiceNumber)
                .FirstOrDefaultAsync();

            throw new ApplicationException(
                $"O romaneio {doc.Code} é a devolução gerada pelo retorno {invoiceNumber} e " +
                "não pode ser cancelado por aqui.");
        }

        if (doc.TransactionOrigin != transactionCode)
        {
            var msg =
                "This storage transaction is created by another transaction. It cannot be canceled using this method.\n" +
                "Transaction Origin: " + doc.TransactionOrigin;

            throw new ApplicationException(msg);
        }

        if (doc.TransactionStatus == StorageTransactionsStatus.Invoiced)
        {
            throw new ApplicationException("Storage transaction is invoiced. Please, cancel assinged invoice first.");
        }

        // GAC-1226 A1, RE8: romaneio com NF vinculada (vínculo de compra vivo) não é cancelado até o vínculo ser estornado. Pelo dado,
        // antes de qualquer escrita; vem antes da recusa por alocação porque diz o caminho certo (estornar o vínculo).
        if (PurchaseFiscalReconciliationRules.IsLinkable(doc.TransactionType))
            await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(db.Context, doc.Key);

        var hasAllocations = await db.Context.PurchaseContractsAllocations
            .AnyAsync(x => x.StorageTransactionKey == key);

        // GAC-1214: a alocação derivada da liberação de devolução é mantida pelo sistema; o recálculo
        // disparado pela mudança de status logo abaixo a remove, então ela não trava o cancelamento.
        if (hasAllocations && await PurchaseContractsReturnReleaseAllocationSync.IsDerivedAsync(db.Context, key))
            hasAllocations = false;

        if (hasAllocations)
        {
            throw new ApplicationException(
                "This storage transaction has purchase contract allocations. Please remove them before canceling.");
        }

        try
        {
            doc.TransactionStatus = StorageTransactionsStatus.Cancelled;
            await db.SaveChangesAsync();

            if (doc.ShipmentReleaseKey.HasValue &&
                ShipmentReleasesRecalculateShippedService.AffectsShippedQuantity(doc.TransactionType))
            {
                await recalcShipped.RecalculateAsync(doc.ShipmentReleaseKey.Value);
            }
        }
        catch (Exception e)
        {
            throw new ApplicationException(e.Message);
        }
    }
}