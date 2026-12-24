using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseContracts;

public class PurchaseContractsAllocationDeleteService(
    IUnitOfWork db,
    ILogger<PurchaseContractsAllocationDeleteService> logger,
    IConfiguration? configuration = null)
{
    public async Task ExecuteWithTransactionAsync(Guid key, string userName)
    {
        // Estorno manual (tela): contrato encerrado não aceita movimentação.
        // O cascade interno (ExecuteAsync, ex.: ShippingTransactionsReverse) não passa por aqui.
        var alloc = await db.Context.PurchaseContractsAllocations
                        .FirstOrDefaultAsync(x => x.Key == key)
            ?? throw new NotFoundException("Purchase contract allocation not found.");

        // GAC-1214: a alocação da devolução ao armazém (e a das saídas dessa liberação) é derivada do
        // ledger e mantida pelo sistema; removê-la à mão a recriaria no próximo recálculo.
        if (await PurchaseContractsReturnReleaseAllocationSync.IsDerivedAsync(db.Context, alloc.StorageTransactionKey))
            throw new ApplicationException(
                "Alocação gerada pela devolução ao armazém: ela é mantida pelo sistema e não pode ser removida.");

        var contract = await db.Context.PurchaseContracts
            .FirstOrDefaultAsync(x => x.Key == alloc.PurchaseContractKey);

        if (contract?.Status == ContractStatus.Finished)
            throw new ApplicationException("Contrato encerrado: não é possível estornar a alocação.");

        // Troca nota: a alocação de um romaneio de quebra/sobra de descarga (16/17) só pode ser
        // desfeita reabrindo a Conferência de Entregas — soltá-la por aqui deixaria o romaneio
        // ativo, sem alocação. O cascade interno da sync (ExecuteAsync) não passa por este guard.
        var dischargeType = await db.Context.StorageTransactions
            .Where(x => x.Key == alloc.StorageTransactionKey)
            .Select(x => (StorageTransactionType?)x.TransactionType)
            .FirstOrDefaultAsync();

        if (dischargeType is StorageTransactionType.PurchaseDischargeLoss or StorageTransactionType.PurchaseDischargeGain)
            throw new ApplicationException(
                "Esta alocação é de quebra/sobra de descarga da troca nota. Reabra a Conferência de Entregas para desfazê-la.");

        // A alocação de uma entrada em armazenagem faz parte de um agregado: soltá-la
        // aqui devolveria o volume ao contrato mas deixaria o produto no lote e a
        // liberação consumida. O estorno da entrada é o único caminho consistente
        // (e ele passa por ExecuteAsync, sem tocar neste guard).
        var storageEntry = await db.Context.StorageEntryTransactions
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.PurchaseStorageTransactionKey == alloc.StorageTransactionKey &&
                x.Status == StorageEntryTransactionStatus.Confirmed);

        if (storageEntry != null)
            throw new ApplicationException(
                "Esta alocação pertence a uma entrada em armazenagem própria. " +
                "Estorne a entrada correspondente em vez de excluir a alocação.");

        // Perna de compra de Expedição: o contrato dela é o da liberação. Soltar a alocação aqui
        // deixaria a liberação consumida e abriria caminho para alocá-la em outro contrato.
        // O estorno da Expedição e a troca de liberação usam o ExecuteAsync, sem passar por aqui.
        if (await ShippingPurchaseLegRules.ReleaseContractKeyAsync(db.Context, alloc.StorageTransactionKey) != null)
            throw new ApplicationException(
                "Esta alocação pertence a uma Expedição de Grãos. Use Trocar liberação na carga.");

        try
        {
            await db.BeginTransactionAsync();
            await ExecuteAsync(key, userName);
            await db.CommitAsync();
        }
        catch
        {
            await db.RollbackAsync();
            throw;
        }
    }

    public async Task ExecuteAsync(Guid key, string userName, CommitMode commitMode = CommitMode.Auto)
    {
        var alloc = await db.Context.PurchaseContractsAllocations
                        .FirstOrDefaultAsync(x => x.Key == key)
            ?? throw new NotFoundException("Purchase contract allocation not found.");

        var storageTransaction = await db.Context.StorageTransactions
                                     .FirstOrDefaultAsync(x => x.Key == alloc.StorageTransactionKey)
            ?? throw new NotFoundException("Storage transaction not found.");

        if (storageTransaction.TransactionStatus == StorageTransactionsStatus.Invoiced)
            throw new ApplicationException("Cannot delete an allocation of an invoiced storage transaction.");

        // GAC-1226 A1, RE8: romaneio com NF vinculada (vínculo de compra vivo) NAQUELE contrato não perde a alocação. Aqui, e não
        // nos guardas de ExecuteWithTransactionAsync, porque as cascatas (transferência de titularidade, entrada em
        // armazenagem, expedição, conferência de armazém, fatura de saída, conferência de entregas) chamam só este método.
        // Pelo dado, antes de qualquer mudança. Sem vínculo (chave desligada, STANDALONE) não recusa nunca.
        await PurchaseCoverageSwapGuard.EnsureNoLiveLinkAsync(db.Context, storageTransaction.Key, alloc.PurchaseContractKey);

        // Chave da compra ligada: a conciliação antiga já foi convertida e não é tocada (configuração nula = desligada).
        var purchaseCoverageOn = await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is not null;

        // Spec 2026-10-13 (títulos firmes, regras 23–24): o estorno do romaneio desfaz a composição dos firmes dele,
        // remove os vínculos fiscais com documentos deste contrato e cancela os firmes — ou recusa, se o provisório já
        // tem baixa. ANTES de qualquer outra mudança; tudo enfileirado no mesmo SaveChanges do estorno.
        await FinancialDocumentsFirmUnwind.EnqueueForAllocationAsync(
            db.Context, storageTransaction, alloc.PurchaseContractKey, userName, purchaseCoverageOn);

        db.Context.PurchaseContractsAllocations.Remove(alloc);

        // Deriva o saldo do total que RESTA alocado (exclui a alocação removida),
        // em vez de incrementar — fonte única de verdade, sem drift.
        var remainingAllocated = await db.Context.PurchaseContractsAllocations
            .Where(x => x.StorageTransactionKey == storageTransaction.Key && x.Key != alloc.Key)
            .SumAsync(x => decimal.Abs(x.Volume));

        var changedQuantity = await PurchaseTransactionChangeQuery.ChangedQuantityAsync(
            db.Context, storageTransaction.Key);

        storageTransaction.RecalculateAvailableVolume(remainingAllocated, changedQuantity);

        // Recalcula o saldo alocado do CONTRATO (Volume com sinal, exclui a removida).
        var contract = await db.Context.PurchaseContracts
            .FirstOrDefaultAsync(x => x.Key == alloc.PurchaseContractKey);

        if (contract != null)
        {
            var contractRemaining = await db.Context.PurchaseContractsAllocations
                .Where(x => x.PurchaseContractKey == alloc.PurchaseContractKey && x.Key != alloc.Key)
                .SumAsync(x => x.Volume);

            contract.AllocatedVolume = contractRemaining;
        }

        if (commitMode == CommitMode.Auto)
            await db.SaveChangesAsync();

        logger.LogInformation(
            "Purchase contract allocation {AllocationKey} (contract {PurchaseContractKey}, volume {Volume}) deleted by {UserName}",
            alloc.Key, alloc.PurchaseContractKey, alloc.Volume, userName);
    }
}
