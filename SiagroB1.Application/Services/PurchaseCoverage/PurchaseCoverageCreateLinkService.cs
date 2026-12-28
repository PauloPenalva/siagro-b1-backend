using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// "Vincular saldo" da compra (GAC-1226 A1): a linha de um Documento de Entrada passa a cobrir kg e R$ de um contrato,
/// com ou sem romaneio (sem romaneio é vínculo só de contrato, que só na NF mãe de entrega futura gera firme).
/// Concorrência: a trava de emissão do documento (a mesma da confirmação e da emissão) é tomada antes de qualquer leitura
/// de situação ou saldo, sem espera, e tudo é relido do banco depois dela (<c>AsNoTracking</c>). A gravação é um único
/// <c>SaveChanges</c>, com a trava ainda tomada; o firme é pedido uma vez só, porque o sync só é idempotente depois do
/// <c>SaveChanges</c>.
/// </summary>
public class PurchaseCoverageCreateLinkService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseCoverageCarrierResolver carriers, FinancialDocumentsFirmSyncService firmSync)
{
    public const string DisabledMessage = "A cobertura fiscal de compra não está ligada.";

    public async Task<Guid> ExecuteAsync(PurchaseCoverageLinkRequest request, string userName)
    {
        var settings = await PurchaseCoverageSettings.TryReadAsync(context, configuration)
                       ?? throw new DefaultException(DisabledMessage);

        var quantity = decimal.Round(request.Quantity, 3, MidpointRounding.ToEven);
        var amount = decimal.Round(request.Amount, 2, MidpointRounding.ToEven);
        if (quantity <= 0m || amount <= 0m)
            throw new DefaultException("Informe kg e valor maiores que zero.");

        var lineKey = request.PurchaseInvoiceItemKey;
        var invoiceKey = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(i => i.Key == lineKey)
            .Select(i => i.PurchaseInvoiceKey)
            .FirstOrDefaultAsync() ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");

        await using var documentLock = await PurchaseCoverageDocumentLock.LockAsync(context, reservation, invoiceKey);

        // Daqui em diante, só o banco depois da trava.
        var line = await context.PurchaseInvoicesItems.AsNoTracking().FirstOrDefaultAsync(i => i.Key == lineKey)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        EnsureCarriesItself(await carriers.ResolveAsync(invoice));

        var rounded = request with { Quantity = quantity, Amount = amount };
        await PurchaseCoverageLinkRules.EnsureAsync(context, invoice, line, rounded, settings);

        var (state, _) = PurchaseCoverageRules.StateOf(invoice);
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(),
            Side = FiscalCoverageSide.Purchase,
            PurchaseInvoiceItemKey = lineKey,
            PurchaseContractKey = request.PurchaseContractKey,
            StorageTransactionKey = request.StorageTransactionKey,
            Quantity = quantity,
            Amount = amount,
            Kind = PurchaseCoverageLinkRules.KindOf(invoice),
            Origin = FiscalCoverageOrigin.Manual,
            Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
            CreatedAt = DateTime.Now,
            CreatedBy = userName,
        };
        context.FiscalCoverageLinks.Add(link);
        await firmSync.EnqueueCoverageSyncAsync(link, userName);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }

        return link.Key;
    }

    /// <summary>
    /// Só a linha que carrega a si mesma recebe vínculo: a NF do produtor com contranota vincula pela contranota; sem ela,
    /// registra o plano de cobertura. Compartilhada com a Conciliação Fiscal de Compras (chave ligada).
    /// </summary>
    internal static void EnsureCarriesItself(PurchaseCoverageCarrier carrier)
    {
        switch (carrier.Kind)
        {
            case PurchaseCoverageCarrierKind.CounterNote:
                throw new DefaultException($"A cobertura desta NF fica na contra-nota {carrier.CounterNoteNumber}: vincule por ela.");
            case PurchaseCoverageCarrierKind.Plan:
                throw new DefaultException("Esta NF de produtor ainda não tem contra-nota: registre o plano de cobertura.");
        }
    }
}
