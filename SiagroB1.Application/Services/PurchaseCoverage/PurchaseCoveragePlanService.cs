using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// Plano de cobertura da NF de produtor (GAC-1226 A1, desenho §7.5): enquanto não existe a contranota, a linha do produtor
/// recebe o PLANO do que será coberto em cada contrato (e romaneio). Mesmas regras e teto do vínculo; o plano não mexe em
/// saldo de contrato nem de romaneio, só conta no teto da linha. Um plano por (linha, contrato, romaneio): gravar de novo
/// a mesma trinca SUBSTITUI kg e R$. Mesma trava do vínculo (a do documento do produtor, antes de qualquer leitura).
/// </summary>
public class PurchaseCoveragePlanService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseCoverageCarrierResolver carriers)
{
    public const string NotPlanCarrierMessage = "Esta NF não usa plano de cobertura: vincule direto.";
    public const string NotFoundMessage = "Plano de cobertura não encontrado.";

    public async Task<Guid> SaveAsync(PurchaseCoverageLinkRequest request, string userName)
    {
        var settings = await PurchaseCoverageSettings.TryReadAsync(context, configuration)
                       ?? throw new DefaultException(PurchaseCoverageCreateLinkService.DisabledMessage);

        var quantity = decimal.Round(request.Quantity, 3, MidpointRounding.ToEven);
        var amount = decimal.Round(request.Amount, 2, MidpointRounding.ToEven);
        if (quantity <= 0m || amount <= 0m)
            throw new DefaultException("Informe kg e valor maiores que zero.");

        var lineKey = request.PurchaseInvoiceItemKey;
        var invoiceKey = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(i => i.Key == lineKey)
            .Select(i => i.PurchaseInvoiceKey)
            .FirstOrDefaultAsync() ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoiceKey);

        // Daqui em diante, só o banco depois da trava.
        var line = await context.PurchaseInvoicesItems.AsNoTracking().FirstOrDefaultAsync(i => i.Key == lineKey)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        if ((await carriers.ResolveAsync(invoice)).Kind != PurchaseCoverageCarrierKind.Plan)
            throw new DefaultException(NotPlanCarrierMessage);

        // Regravar a mesma trinca (linha, contrato, romaneio) substitui o plano: o teto ignora o plano que sai.
        var contractKey = request.PurchaseContractKey;
        var transactionKey = request.StorageTransactionKey;
        var existing = await context.PurchaseCoveragePlans.FirstOrDefaultAsync(p =>
            p.PurchaseInvoiceItemKey == lineKey && p.PurchaseContractKey == contractKey &&
            p.StorageTransactionKey == transactionKey);

        var rounded = request with { Quantity = quantity, Amount = amount };
        await PurchaseCoverageLinkRules.EnsureAsync(context, invoice, line, rounded, settings, ignorePlanKey: existing?.Key);

        var plan = existing;
        if (plan is null)
        {
            plan = new PurchaseCoveragePlan
            {
                Key = Guid.NewGuid(),
                PurchaseInvoiceItemKey = lineKey,
                PurchaseContractKey = contractKey,
                StorageTransactionKey = transactionKey,
                CreatedAt = DateTime.Now,
                CreatedBy = userName,
            };
            context.PurchaseCoveragePlans.Add(plan);
        }

        plan.Quantity = quantity;
        plan.Amount = amount;

        await SaveMappingConflictAsync();
        return plan.Key;
    }

    public async Task RemoveAsync(Guid planKey)
    {
        var lineKey = await context.PurchaseCoveragePlans.AsNoTracking()
            .Where(p => p.Key == planKey)
            .Select(p => (Guid?)p.PurchaseInvoiceItemKey)
            .FirstOrDefaultAsync() ?? throw new NotFoundException(NotFoundMessage);

        var invoiceKey = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(i => i.Key == lineKey)
            .Select(i => i.PurchaseInvoiceKey)
            .FirstOrDefaultAsync() ?? throw new NotFoundException(NotFoundMessage);

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoiceKey);

        // Relê depois da trava: a contranota pode ter transformado o plano em vínculo enquanto esperávamos.
        var plan = await context.PurchaseCoveragePlans.FirstOrDefaultAsync(p => p.Key == planKey)
                   ?? throw new NotFoundException(NotFoundMessage);
        context.PurchaseCoveragePlans.Remove(plan);
        await SaveMappingConflictAsync();
    }

    /// <summary>Uma gravação só; conflito de concorrência (ou impasse) vira a mensagem de negócio padrão.</summary>
    private async Task SaveMappingConflictAsync()
    {
        try
        {
            await context.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }
    }
}
