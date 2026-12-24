using SiagroB1.Application.Services.Financials;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseContracts;

public class PurchaseContractsDeleteService(
    AppDbContext context, 
    IStringLocalizer<Resource> resource,
    FinancialDocumentsCancelService financialDocuments,
    ILogger<PurchaseContractsDeleteService> logger)
{
    /// <summary>
    /// Deleta o contrato de compra, somente se estiver com status de rascunho (Draft).
    /// Os documentos financeiros não são apagados: são cancelados e soltos do contrato (rascunho que
    /// já foi aprovado e teve a aprovação retirada carrega o provisório da aprovação; a FK é NoAction).
    /// </summary>
    /// <param name="key"></param>
    /// <param name="userName"></param>
    /// <returns></returns>
    public async Task<bool> ExecuteAsync(Guid key, string userName)
    {
        // GAC-1226 A1: vínculo ou plano de cobertura de compra (FKs Restrict) impede a exclusão; antes de qualquer remoção.
        await PurchaseCoverageDeleteGuard.EnsureContractDeletableAsync(context, key);

        return await DeleteAsyncWithTransaction(key, async entity =>
        {
            // Carrega filhos explicitamente
            await context.Entry(entity).Collection(e => e.PriceFixations).LoadAsync();
            await context.Entry(entity).Collection(e => e.QualityParameters).LoadAsync();
            await context.Entry(entity).Collection(e => e.Taxes).LoadAsync();
            await context.Entry(entity).Collection(e => e.ShipmentReleases).LoadAsync();
            await context.Entry(entity).Collection(e => e.Brokers).LoadAsync();
            await context.Entry(entity).Collection(e => e.PaymentReleases).LoadAsync();
            await context.Entry(entity).Collection(e => e.PaymentReleaseHistory).LoadAsync();

            // Remove filhos primeiro (caso o cascade não esteja funcionando)
            if (entity.PriceFixations.Any())
                context.PurchaseContractsPriceFixations.RemoveRange(entity.PriceFixations);

            if (entity.QualityParameters.Any())
                context.PurchaseContractsQualityParameters.RemoveRange(entity.QualityParameters);

            if (entity.Taxes.Any())
                context.PurchaseContractsTaxes.RemoveRange(entity.Taxes);
            
            if (entity.Brokers.Any())
                context.PurchaseContractsBrokers.RemoveRange(entity.Brokers);

            if (entity.PaymentReleases.Any())
                context.PurchaseContractsPaymentReleases.RemoveRange(entity.PaymentReleases);

            if (entity.PaymentReleaseHistory.Any())
                context.PurchaseContractsPaymentReleaseHistory.RemoveRange(entity.PaymentReleaseHistory);

            // GAC-1185: contrato planejado em carga e vinculo informativo (FK NoAction): sai junto.
            context.ShipmentLoadsPlannedPurchaseContracts.RemoveRange(
                await context.ShipmentLoadsPlannedPurchaseContracts
                    .Where(x => x.ContractKey == entity.Key).ToListAsync());

            await financialDocuments.EnqueueReleaseContractForDeletionAsync(
                purchaseContractKey: entity.Key, salesContractKey: null, userName: userName);

            await context.SaveChangesAsync();
        });
    }
    
    /// <summary>
    /// Cria a transação para deleção dos registros referentes ao contrato.
    /// </summary>
    /// <param name="key"></param>
    /// <param name="preDeleteAction"></param>
    /// <returns></returns>
    /// <exception cref="ApplicationException"></exception>
    private async Task<bool> DeleteAsyncWithTransaction(Guid key, Func<PurchaseContract, Task>? preDeleteAction = null)
    {
        await using var transaction = await context.Database.BeginTransactionAsync();
        try
        {
            var entity = await context.PurchaseContracts
                .FirstOrDefaultAsync(x => x.Key == key);
            
            if (entity == null)
            {
                logger.LogWarning("Entity {Entity} with ID {Id} not found.", nameof(PurchaseContract), key);
                return false;
            }

            if (entity.Status != ContractStatus.Draft)
            {
                throw new ApplicationException(resource["EXCEPTION_00013"]);
            }
            
            if (preDeleteAction != null)
                await preDeleteAction(entity);

            context.PurchaseContracts.Remove(entity);
            await context.SaveChangesAsync();

            await transaction.CommitAsync();
            return true;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            logger.LogError(ex, "Error deleting entity {Entity} with ID {Id}", nameof(PurchaseContract), key);
            throw;
        }
    }
}