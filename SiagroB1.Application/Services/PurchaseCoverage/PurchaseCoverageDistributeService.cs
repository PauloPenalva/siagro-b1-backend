using System.Globalization;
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

/// <summary>Parte da distribuição: o romaneio e os kg dele que o vínculo só de contrato passa a cobrir.</summary>
public sealed record PurchaseCoverageDistribution(Guid StorageTransactionKey, decimal Quantity);

/// <summary>
/// "Distribuir nas entregas" (GAC-1226 A1): o vínculo só de contrato (sem romaneio) é estornado com "Distribuído nas entregas"
/// e substituído por um vínculo por romaneio informado, mais um vínculo só de contrato com o que sobrou. O R$ de cada parte
/// é o do vínculo na proporção do kg (<see cref="FiscalCoverageRules.Split{TKey}"/>). Os novos vínculos nascem manuais, com a
/// mesma situação do original e <see cref="FiscalCoverageLink.ReplacesLinkKey"/> apontando para ele.
/// Concorrência: como o vínculo à mão, a trava do documento é tomada antes de qualquer leitura de validação, relê-se tudo do
/// banco depois dela e grava-se com um único <c>SaveChanges</c>; o firme de cada parte é pedido uma vez só.
/// </summary>
public class PurchaseCoverageDistributeService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, FinancialDocumentsFirmSyncService firmSync)
{
    public async Task<List<Guid>> ExecuteAsync(Guid linkKey, IReadOnlyList<PurchaseCoverageDistribution> parts, string userName)
    {
        var settings = await PurchaseCoverageSettings.TryReadAsync(context, configuration)
                       ?? throw new DefaultException(PurchaseCoverageCreateLinkService.DisabledMessage);

        if (parts.Count == 0)
            throw new DefaultException("Informe ao menos uma entrega.");
        if (parts.Any(p => decimal.Round(p.Quantity, 3, MidpointRounding.ToEven) <= 0m))
            throw new DefaultException("Informe kg maiores que zero em cada entrega.");
        if (parts.Select(p => p.StorageTransactionKey).Distinct().Count() != parts.Count)
            throw new DefaultException("A mesma entrega aparece mais de uma vez.");

        var invoiceKey = await context.FiscalCoverageLinks.AsNoTracking()
                             .Where(l => l.Key == linkKey && l.Side == FiscalCoverageSide.Purchase)
                             .Select(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey)
                             .FirstOrDefaultAsync()
                         ?? throw new NotFoundException("Vínculo não encontrado.");

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoiceKey);

        // Daqui em diante, só o banco depois da trava.
        var link = await FiscalCoverageManualGuard.FreshLinkAsync(context, linkKey) ?? throw new NotFoundException("Vínculo não encontrado.");
        if (link.Status == FiscalCoverageStatus.Reversed)
            throw new DefaultException("Este vínculo já foi estornado.");
        if (link.StorageTransactionKey != null)
            throw new DefaultException("Só o vínculo sem romaneio pode ser distribuído nas entregas.");

        var distributed = parts.Select(p => decimal.Round(p.Quantity, 3, MidpointRounding.ToEven)).ToList();
        var remainder = decimal.Round(link.Quantity - distributed.Sum(), 3, MidpointRounding.ToEven);
        if (remainder < -FiscalCoverageRules.QuantityTolerance)
            throw new DefaultException(
                $"A distribuição passa dos {link.Quantity.ToString("#,##0.###", CultureInfo.GetCultureInfo("pt-BR"))} kg do vínculo.");

        var lineKey = link.PurchaseInvoiceItemKey!.Value;
        var line = await context.PurchaseInvoicesItems.AsNoTracking().FirstOrDefaultAsync(i => i.Key == lineKey)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        // R$ na proporção do kg; a sobra, quando há, entra na divisão como o vínculo só de contrato. Sobra dentro da
        // tolerância, ou que ficaria com R$ 0,00, conta como tudo distribuído: kg e R$ vão para as entregas (kg e R$ do vínculo
        // são sempre positivos).
        var weights = distributed.Select((kg, i) => (Key: i, Weight: kg)).ToList();
        var split = FiscalCoverageRules.Split(link.Quantity, link.Amount, weights);
        if (remainder > FiscalCoverageRules.QuantityTolerance)
        {
            var withRemainder = FiscalCoverageRules.Split(link.Quantity, link.Amount, [.. weights, (Key: parts.Count, Weight: remainder)]);
            if (withRemainder[^1].Amount > 0m)
                split = withRemainder;
        }

        var contractKey = link.PurchaseContractKey!.Value;
        for (var i = 0; i < parts.Count; i++)
            await PurchaseCoverageLinkRules.EnsureAsync(context, invoice, line,
                new PurchaseCoverageLinkRequest(lineKey, contractKey, parts[i].StorageTransactionKey, split[i].Quantity, split[i].Amount),
                settings, ignoreLinkKeys: [link.Key]);

        var now = DateTime.Now;
        var created = split.Select(s => new FiscalCoverageLink
        {
            Key = Guid.NewGuid(),
            Side = FiscalCoverageSide.Purchase,
            PurchaseInvoiceItemKey = lineKey,
            PurchaseContractKey = contractKey,
            StorageTransactionKey = s.Key < parts.Count ? parts[s.Key].StorageTransactionKey : null,
            Quantity = s.Quantity,
            Amount = s.Amount,
            Kind = PurchaseCoverageLinkRules.KindOf(invoice),
            Origin = FiscalCoverageOrigin.Manual,
            Status = link.Status,
            ReplacesLinkKey = link.Key,
            CreatedAt = now,
            CreatedBy = userName,
        }).ToList();

        PurchaseCoverageRules.Reverse(link, now, userName, PurchaseCoverageRules.DistributedReason, manually: true);
        context.FiscalCoverageLinks.AddRange(created);
        foreach (var part in created.Where(c => c.StorageTransactionKey != null))
            await firmSync.EnqueueCoverageSyncAsync(part, userName);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }

        return created.Select(c => c.Key).ToList();
    }
}
