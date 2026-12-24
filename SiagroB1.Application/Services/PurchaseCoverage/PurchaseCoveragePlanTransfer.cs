using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// "Gerar contra-nota" (GAC-1226 A1, desenho §7.5): os planos de cobertura da NF do produtor viram vínculos Pending
/// (Origin Manual) nas linhas da contranota que apontam a mesma linha do produtor (<c>ProducerInvoiceItemKey</c>), e os
/// planos são apagados. Só ENFILEIRA no change tracker: quem grava é o <c>SaveChanges</c> do create da contranota, o
/// mesmo que insere o documento. Kg, R$, contrato e romaneio são copiados como estão: não passa pela validação do vínculo
/// (o plano já conta no teto da linha e a validação enxergaria plano + vínculo).
/// </summary>
internal static class PurchaseCoveragePlanTransfer
{
    /// <summary>O que o <see cref="EnqueueAsync"/> enfileirou: só isto é desfeito por <see cref="Discard"/>.</summary>
    public sealed record Batch(IReadOnlyList<FiscalCoverageLink> Links, IReadOnlyList<PurchaseCoveragePlan> Plans)
    {
        public static readonly Batch Empty = new([], []);
    }

    public static async Task<Batch> EnqueueAsync(AppDbContext context, PurchaseInvoice producer,
        IReadOnlyList<PurchaseInvoiceItem> counterLines, string userName)
    {
        var producerLines = NfeItemNumbering.Ordered(producer.Items);
        var producerKeys = producerLines.Select(l => l.Key!.Value).ToList();

        var plans = await context.PurchaseCoveragePlans
            .Where(p => producerKeys.Contains(p.PurchaseInvoiceItemKey))
            .ToListAsync();
        if (plans.Count == 0)
            return Batch.Empty;

        // Toda a verificação antes de enfileirar qualquer coisa: plano sem linha correspondente recusa a criação.
        var counterByProducerLine = counterLines
            .Where(l => l.ProducerInvoiceItemKey != null)
            .GroupBy(l => l.ProducerInvoiceItemKey!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (var plan in plans)
        {
            if (!counterByProducerLine.ContainsKey(plan.PurchaseInvoiceItemKey))
            {
                var number = producerLines.ToList().FindIndex(l => l.Key == plan.PurchaseInvoiceItemKey) + 1;
                throw new DefaultException(
                    $"O plano de cobertura da linha {number} não tem linha correspondente na contra-nota.");
            }
        }

        var links = new List<FiscalCoverageLink>();
        foreach (var plan in plans)
        {
            var link = new FiscalCoverageLink
            {
                Key = Guid.NewGuid(),
                Side = FiscalCoverageSide.Purchase,
                PurchaseInvoiceItemKey = counterByProducerLine[plan.PurchaseInvoiceItemKey].Key!.Value,
                PurchaseContractKey = plan.PurchaseContractKey,
                StorageTransactionKey = plan.StorageTransactionKey,
                Quantity = plan.Quantity,
                Amount = plan.Amount,
                Kind = FiscalCoverageKind.Invoice,
                Origin = FiscalCoverageOrigin.Manual,
                Status = FiscalCoverageStatus.Pending,
                CreatedAt = DateTime.Now,
                CreatedBy = userName,
            };
            links.Add(link);
            context.FiscalCoverageLinks.Add(link);
            context.PurchaseCoveragePlans.Remove(plan);
        }

        return new Batch(links, plans);
    }

    /// <summary>
    /// A criação da contranota falhou depois de <see cref="EnqueueAsync"/>: tira do change tracker os vínculos enfileirados
    /// (se ainda Added) e devolve os planos enfileirados (se ainda Deleted) ao estado original, para que nenhum SaveChanges
    /// posterior do mesmo contexto os grave. Só mexe no que o Enqueue enfileirou.
    /// </summary>
    public static void Discard(AppDbContext context, Batch batch)
    {
        foreach (var link in batch.Links)
            if (context.Entry(link) is { State: EntityState.Added } entry)
                entry.State = EntityState.Detached;

        foreach (var plan in batch.Plans)
            if (context.Entry(plan) is { State: EntityState.Deleted } entry)
                entry.State = EntityState.Unchanged;
    }
}
