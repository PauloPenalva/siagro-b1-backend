using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// "Gerar contra-nota" (GAC-1226 A1, desenho §7.5): os planos de cobertura da NF do produtor viram vínculos Pending
/// (Origin Manual) nas linhas da contranota que apontam a mesma linha do produtor (<c>ProducerInvoiceItemKey</c>), e os
/// planos são apagados. Só ENFILEIRA no change tracker: quem grava é o <c>SaveChanges</c> do create da contranota, o
/// mesmo que insere o documento. Kg, R$, contrato e romaneio são copiados como estão, mas ANTES cada plano é revalidado
/// contra a linha da contranota que o recebe (revisão final I1, no modo de plano existente de
/// <see cref="PurchaseCoverageLinkRules.EnsureAsync"/>): entre a gravação do plano e a contranota a linha do produtor pode ter
/// mudado e o romaneio pode ter sido cancelado ou perdido a alocação. Só isso e o teto de kg/R$ são revalidados — a
/// aprovação do contrato e a proporção kg×R$ não (re-revisão: recusavam planos convertidos válidos por R$ 0,02 e planos de
/// contrato encerrado). O plano que não cabe mais recusa a criação inteira, sem nada enfileirado.
/// </summary>
internal static class PurchaseCoveragePlanTransfer
{
    /// <summary>O que o <see cref="EnqueueAsync"/> enfileirou: só isto é desfeito por <see cref="Discard"/>.</summary>
    public sealed record Batch(IReadOnlyList<FiscalCoverageLink> Links, IReadOnlyList<PurchaseCoveragePlan> Plans)
    {
        public static readonly Batch Empty = new([], []);
    }

    public static async Task<Batch> EnqueueAsync(AppDbContext context, PurchaseInvoice producer,
        IReadOnlyList<PurchaseInvoiceItem> counterLines, string userName, PurchaseCoverageSettings? settings)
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

        // Plano só nasce com a chave ligada, e a chave não desliga enquanto houver plano: sem configuração aqui, não há
        // com que validar — recusa em vez de transferir às cegas.
        if (settings is null)
            throw new DefaultException(PurchaseCoverageCreateLinkService.DisabledMessage);

        // Cada plano revalidado na linha da contranota que o recebe, em ordem fixa (CreatedAt, Key). O teto dessa linha (nova,
        // sem nada no banco) soma os planos já validados nesta transferência (staged); os planos da linha do produtor não contam.
        var staged = new Dictionary<Guid, (decimal Kg, decimal Amount)>();
        foreach (var plan in plans.OrderBy(p => p.CreatedAt).ThenBy(p => p.Key))
        {
            var counterLine = counterByProducerLine[plan.PurchaseInvoiceItemKey];
            var counterKey = counterLine.Key!.Value;
            var already = staged.GetValueOrDefault(counterKey);
            var request = new PurchaseCoverageLinkRequest(counterKey, plan.PurchaseContractKey, plan.StorageTransactionKey,
                plan.Quantity, plan.Amount);
            try
            {
                await PurchaseCoverageLinkRules.EnsureAsync(context, producer, counterLine, request, settings, staged: already,
                    existingPlan: true);
            }
            catch (DefaultException e)
            {
                var number = producerLines.ToList().FindIndex(l => l.Key == plan.PurchaseInvoiceItemKey) + 1;
                throw new DefaultException($"Plano de cobertura da linha {number}: {e.Message}");
            }

            staged[counterKey] = (already.Kg + plan.Quantity, already.Amount + plan.Amount);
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
                // Quem carrega é a contranota, que não tem papel de entrega futura: não há Kind a decidir.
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
