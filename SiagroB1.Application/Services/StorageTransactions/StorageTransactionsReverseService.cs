using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.Royalties;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageAddresses;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.StorageTransactions;

public class StorageTransactionsReverseService(
    IUnitOfWork db,
    StorageAddressesGetBalanceService balanceService,
    ShipmentReleasesRecalculateShippedService recalcShipped,
    IStringLocalizer<Resource> resource)
{
    public async Task ExecuteAsync(Guid key, string username, TransactionCode transactionCode = TransactionCode.StorageTransaction)
    {
        var doc = await db.Context.StorageTransactions
            .FirstOrDefaultAsync(x => x.Key == key) ??
                  throw new NotFoundException(resource["EXCEPTION_00007"].Value);

        AutomaticTechnicalLossGuard.EnsureNotAutomatic(doc, "estornado");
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
                "Cancele a carga na Montagem de Carga antes de estornar o romaneio.");
        }

        // GAC-1237: perna de Expedição de Grãos (compra ou saída) só se desfaz junto com o par,
        // pelo Estornar Embarque. Vem depois do guard de carga, cuja mensagem é mais específica.
        await ShippingLegGuard.EnsureNotShippingLegAsync(db.Context, doc, "estornado");

        // Mesma proteção do cancelamento: a devolução gerada pela recusa tem ShipmentLoadKey
        // nulo de propósito e escaparia do guard acima. Estorná-la voltaria o romaneio a
        // Pending, tirando o crédito do armazém de destino sem devolver nada à carga.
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
                "não pode ser estornado por aqui.");
        }

        // GAC-1181: o romaneio pertence a um transbordo — entrada (Receipt/TransshipmentReceipt)
        // OU, desde a fase 2, saída do lote (Shipment). Estorná-lo por aqui deixaria o transbordo
        // apontando um romaneio pendente e as liberações vivas.
        if (doc.ShipmentLoadTransshipmentKey != null)
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de um transbordo. Use Estornar Transbordo na " +
                "carga.");

        // Romaneio nascido de ou substituído por uma troca de liberação (GAC-1177): o estorno
        // 12/9, a Expedição nova 7/8, e a Expedição ORIGINAL substituída (que já saiu da carga).
        // Estorná-lo por aqui destruiria o rastro da troca — quem desfaz esses romaneios é o
        // fluxo dela, nunca o caminho avulso de Romaneios.
        if (doc.ShippingReleaseChangeKey != null || doc.ReplacedByShippingReleaseChangeKey != null)
        {
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de uma troca de liberação e não pode ser estornado por aqui.");
        }

        // Troca de fornecedor/armazém na alocação: o estorno 9 e o romaneio 8 novo carregam a chave
        // da troca, e o ORIGINAL é apontado por ela. Estorná-lo por aqui destruiria o rastro da troca.
        if (doc.PurchaseTransactionChangeKey != null ||
            await db.Context.PurchaseTransactionChanges.AnyAsync(x => x.OriginalStorageTransactionKey == doc.Key))
        {
            throw new ApplicationException(
                $"O romaneio {doc.Code} faz parte de uma troca de fornecedor/armazém e não pode voltar a pendente por aqui.");
        }

        // Mesmo caso, no fluxo LEGADO: a devolução do retorno de um documento de saída sem carga
        // tem AS DUAS colunas acima nulas e escaparia dos dois guards. Quem desfaz esta entrada é
        // o estorno da confirmação da própria devolução, que sabe o que mais precisa voltar.
        if (doc.GeneratedByReturnInvoiceKey != null)
        {
            var invoiceNumber = await db.Context.SalesInvoices
                .Where(x => x.Key == doc.GeneratedByReturnInvoiceKey)
                .Select(x => x.InvoiceNumber)
                .FirstOrDefaultAsync();

            throw new ApplicationException(
                $"O romaneio {doc.Code} é a devolução gerada pelo retorno {invoiceNumber} e " +
                "não pode ser estornado por aqui.");
        }
        
        if (doc.TransactionOrigin == TransactionCode.StorageTransaction)
            transactionCode = TransactionCode.StorageTransaction;    
        
        if (doc.TransactionOrigin != transactionCode)
            throw new ApplicationException(resource["EXCEPTION_00008"].Value + doc.TransactionOrigin);
        
        if (doc.TransactionStatus == StorageTransactionsStatus.Invoiced)
            throw new ApplicationException(resource["EXCEPTION_00009"].Value);
        
        ValidateBalance(doc);

        // GAC-1226 A1, RE8: romaneio com NF vinculada (vínculo de compra vivo) não é estornado até o vínculo ser estornado. Pelo dado,
        // antes de qualquer escrita; vem antes da recusa por alocação porque diz o caminho certo (estornar o vínculo).
        if (PurchaseFiscalReconciliationRules.IsLinkable(doc.TransactionType))
            await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(db.Context, doc.Key);

        var hasAllocations = await db.Context.PurchaseContractsAllocations
            .AnyAsync(x => x.StorageTransactionKey == key);

        // GAC-1214: a alocação derivada da liberação de devolução é mantida pelo sistema; o recálculo
        // disparado pela mudança de status logo abaixo a remove, então ela não trava o estorno.
        if (hasAllocations && await PurchaseContractsReturnReleaseAllocationSync.IsDerivedAsync(db.Context, key))
            hasAllocations = false;

        if (hasAllocations)
        {
            throw new ApplicationException(
                "This storage transaction has purchase contract allocations. Please remove them before reversing.");
        }

        try
        {
            doc.TransactionStatus = StorageTransactionsStatus.Pending;
            doc.CleaningDiscount = 0;
            doc.CleaningServicePrice = 0;
            doc.DryingDiscount = 0;
            doc.DryingServicePrice = 0;
            doc.OthersDicount = 0;
            doc.ShipmentPrice = 0;
            doc.ReceiptServicePrice = 0;
            doc.NetWeight = doc.GrossWeight;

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

    private void ValidateBalance(StorageTransaction doc)
    {
        if (string.IsNullOrEmpty(doc.StorageAddressCode))
            return;

        if (doc.TransactionType == StorageTransactionType.Shipment)
            return;
        
        var balance = balanceService.GetBalance(doc.StorageAddressCode);
        if (balance < doc.NetWeight)
            throw new ApplicationException(resource["EXCEPTION_000011"].Value);
    }
}