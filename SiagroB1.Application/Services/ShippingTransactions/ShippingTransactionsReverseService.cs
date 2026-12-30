using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.Royalties;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.ShippingTransactions;

/// <summary>
/// Estorno da Expedição de Grãos: desfaz o par Purchase/SalesShipment criado por
/// <see cref="ShippingTransactionsCreateService"/>, devolvendo o saldo ao contrato de compra e
/// à liberação de embarque. Acionado pela Montagem de Carga, sobre romaneio ainda solto.
/// </summary>
/// <remarks>
/// Era <c>ShipmentBilling/ShipmentBillingDeleteService</c>, acionado pela tela de faturamento.
/// Mudou de lugar junto com o botão: quem fatura passa a lidar com CARGAS, e o romaneio solto
/// (o que ainda dá para estornar) só existe na Montagem.
/// </remarks>
public class ShippingTransactionsReverseService(
    IUnitOfWork db,
    StorageTransactionsGetService storageTransactionsGetService,
    PurchaseContractsAllocationDeleteService  purchaseContractsAllocationDeleteService,
    ShipmentReleasesRecalculateShippedService recalcShipped,
    ILogger<ShippingTransactionsReverseService> logger)
{
    public async Task ExecuteAsync(Guid key, string username)
    {
        var shipping = await db.Context.ShippingTransactions
                           .Include(x => x.PurchaseStorageTransaction)
                           .Include(x => x.SalesStorageTransaction)
                .FirstOrDefaultAsync(x => x.SalesStorageTransactionKey == key) ??
            throw new NotFoundException(
                "Este romaneio não tem embarque a estornar: ele já foi estornado ou não nasceu da Expedição de Grãos.");

        // Troca nota: quebra/sobra de descarga ATIVA lançada no contrato de compra a partir desta
        // Expedição — o acerto do fornecedor ficaria órfão se o par fosse cancelado por baixo dele.
        // Primeiro guard de propósito: os de baixo (faturado, carga) respondem com uma mensagem
        // que não diz o que desfazer.
        if (await PurchaseDischargeGuards.HasActiveForShippingAsync(db.Context, shipping.Key))
            throw new ApplicationException(PurchaseDischargeGuards.ShippingMessage);

        if (shipping.SalesStorageTransaction is { TransactionStatus: StorageTransactionsStatus.Invoiced })
        {
            throw new ApplicationException("Sales transaction already invoiced.");
        }

        // Romaneio já DEVOLVIDO pelo retorno de um documento de saída: aquele fluxo já desfez o
        // embarque no eixo dele, e estornar por cima reverteria o mesmo volume duas vezes —
        // cancelando a perna de COMPRA e devolvendo o saldo da liberação de novo.
        // O guard de Invoiced acima não pega (o status é Returned) e o da CARGA logo abaixo
        // também não (no fluxo legado ShipmentLoadKey é nulo). Até aqui a recusa existia só no
        // controller do frontend, então a action chamada direto passava reto.
        if (shipping.SalesStorageTransaction is { TransactionStatus: StorageTransactionsStatus.Returned })
        {
            throw new ApplicationException(
                $"O romaneio {shipping.SalesStorageTransaction.Code} já foi devolvido e não pode " +
                "ser estornado. Cancele ou exclua o documento de retorno para desfazer a devolução.");
        }
        // Expedição ORIGINAL substituída por uma troca de liberação (GAC-1177): o vínculo com a
        // carga já foi desfeito (ShipmentLoadKey nulo, então o guard de carga logo abaixo não a
        // pega), e ela precisa continuar rastreável até a troca que a substituiu. Só
        // ReplacedByShippingReleaseChangeKey bloqueia aqui — a Expedição NOVA (que carrega
        // ShippingReleaseChangeKey, mas nunca ReplacedBy) continua estornável por este mesmo
        // caminho depois de desvinculada da carga, e os romaneios de estorno 12/9 não passam
        // por SHIPPING_TRANSACTIONS.
        if (shipping.SalesStorageTransaction is { ReplacedByShippingReleaseChangeKey: not null })
        {
            throw new ApplicationException(
                $"O romaneio {shipping.SalesStorageTransaction.Code} faz parte de uma troca de " +
                "liberação e não pode ser estornado por aqui.");
        }

        // Romaneio já montado em carga não volta por aqui: o estorno cancela o par e devolve os
        // saldos à origem, arrancando volume de baixo de uma carga possivelmente já faturada em
        // parte. Guard pela presença da CARGA e não pelo status: no faturamento parcial o
        // romaneio ainda está Confirmed, e o guard de Invoiced acima deixaria passar.
        if (shipping.SalesStorageTransaction is { ShipmentLoadKey: not null })
        {
            var loadCode = await db.Context.ShipmentLoads
                .Where(x => x.Key == shipping.SalesStorageTransaction.ShipmentLoadKey)
                .Select(x => x.Code)
                .FirstOrDefaultAsync();

            throw new ApplicationException(
                $"O romaneio {shipping.SalesStorageTransaction.Code} está montado na carga {loadCode}. " +
                "Cancele a carga antes de estornar o romaneio.");
        }

        
        if (shipping.PurchaseStorageTransaction is { TransactionStatus: StorageTransactionsStatus.Invoiced })
        {
            throw new ApplicationException("Purchase transaction already invoiced.");
        }

        // O estorno cancela a perna de compra escrevendo o status direto, sem passar por
        // StorageTransactionsCancelService: a trava de baixa ITS ativa precisa estar aqui também,
        // senão os royalties baixados ficam apontando para um romaneio cancelado.
        if (shipping.PurchaseStorageTransactionKey is { } purchaseKey)
            await RoyaltyRules.EnsureNoActiveWriteOffAsync(db.Context, purchaseKey);

        // Romaneio reconciliado com um retorno de depósito só sai de cena depois de desfeita a reconciliação.
        await StorageDepositRules.EnsureTransactionsNotReconciledAsync(db.Context,
            new[] { shipping.PurchaseStorageTransactionKey, (Guid?)shipping.SalesStorageTransactionKey }
                .Where(k => k != null).Select(k => k!.Value));

        // O estorno cancela as pernas escrevendo o status direto, sem passar por StorageTransactionsCancelService:
        // nota de custódia ativa em qualquer uma delas ficaria órfã (spec 2026-10-12 §4.5).
        await StorageCustodyGuard.EnsureTransactionsHaveNoCustodyAsync(db.Context,
            new[] { shipping.PurchaseStorageTransactionKey, (Guid?)shipping.SalesStorageTransactionKey }
                .Where(k => k != null).Select(k => k!.Value).ToList());

        try
        {
            // Embarque de liberação de transferência de titularidade não tem perna de
            // compra: a Expedição criou só a saída. Ver ShippingTransactionsCreateService.
            var purchaseStorageTransactionKey = shipping.PurchaseStorageTransactionKey;
            var salesStorageTransactionKey =  shipping.SalesStorageTransactionKey;

            await db.BeginTransactionAsync();

            shipping.PurchaseStorageTransactionKey = null;
            shipping.SalesStorageTransactionKey = Guid.Empty;

            db.Context.ShippingTransactions.Remove(shipping);

            var purchase = purchaseStorageTransactionKey.HasValue
                ? await storageTransactionsGetService.GetByIdAsync(purchaseStorageTransactionKey.Value)
                : null;
            var sales = await storageTransactionsGetService.GetByIdAsync(salesStorageTransactionKey);

            // Sem perna de compra não há alocação a desfazer, e isso é intencional: a
            // alocação do contrato pertence à TRANSFERÊNCIA, não a este embarque. O grão
            // continua sendo da companhia, no lote — só voltou a não estar embarcado.
            // Desfazê-la aqui devolveria saldo de contrato que deve seguir debitado; quem
            // devolve é o cancelamento da transferência.
            // Exceção (GAC-1214): na liberação de devolução ao armazém a Saída(7) carrega uma alocação
            // DERIVADA; o recálculo abaixo, depois do Cancelled, a remove e devolve o saldo ao contrato.
            if (purchaseStorageTransactionKey.HasValue)
            {
                var purchaseContractAllocKey = await db.Context.PurchaseContractsAllocations
                    .Where(x => x.StorageTransactionKey == purchaseStorageTransactionKey.Value)
                    .Select(x => x.Key)
                    .FirstOrDefaultAsync();

                if (purchaseContractAllocKey != Guid.Empty)
                    await purchaseContractsAllocationDeleteService.ExecuteAsync(purchaseContractAllocKey, username);

                purchase!.TransactionStatus = StorageTransactionsStatus.Cancelled;
                purchase.CanceledAt = DateTime.Now;
                purchase.CanceledBy = username;
            }

            sales.TransactionStatus = StorageTransactionsStatus.Cancelled;
            sales.CanceledAt = DateTime.Now;
            sales.CanceledBy = username;
            
            await db.SaveChangesAsync();

            // O estorno cancela o par escrevendo o status direto, sem passar por
            // StorageTransactionsCancelService — que é onde vive o hook de ShippedQuantity.
            // Sem esta chamada o saldo da liberação de embarque não volta.
            // Depois do SaveChanges (a consulta precisa enxergar o Cancelled) e ainda
            // dentro da transação, para que uma falha aqui reverta o estorno inteiro.
            // Lido da perna de SAÍDA, a única presente nos dois caminhos: no embarque de
            // transferência é ela quem consome a liberação.
            if (sales.ShipmentReleaseKey.HasValue)
                await recalcShipped.RecalculateAsync(sales.ShipmentReleaseKey.Value);

            await db.CommitAsync();
        }
        catch (Exception e)
        {
            await db.RollbackAsync();
            logger.LogError(e.Message, e);
            throw new ApplicationException(e.Message);
        }
        
    }
}