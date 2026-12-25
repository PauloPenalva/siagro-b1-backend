using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>Pedido de vínculo de compra: kg e R$ positivos; <see cref="StorageTransactionKey"/> nulo = vínculo só de contrato.</summary>
public sealed record PurchaseCoverageLinkRequest(Guid PurchaseInvoiceItemKey, Guid PurchaseContractKey,
    Guid? StorageTransactionKey, decimal Quantity, decimal Amount);

/// <summary>Validação do vínculo de cobertura da compra (GAC-1226 A1). Só lê; quem grava é o serviço.</summary>
internal static class PurchaseCoverageLinkRules
{
    /// <summary>
    /// Ordem: contrato (fornecedor, aprovado, produto) → romaneio (tipo, cancelado, estorno de troca, sentido, produto,
    /// alocação NO CONTRATO DO PEDIDO) → kg da linha → teto (vínculos vivos + planos da linha) → proporção.
    /// <paramref name="ignoreLinkKey"/> deixa de fora o vínculo que está sendo substituído e <paramref name="ignorePlanKey"/>,
    /// o plano que está sendo regravado (mesma linha, contrato e romaneio): sem isso o plano antigo contaria duas vezes no teto.
    /// <paramref name="ignoreLinkKeys"/>: os vínculos que a mesma gravação estorna (Conciliação Fiscal de Compras, vários pares).
    /// </summary>
    public static async Task EnsureAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        PurchaseCoverageLinkRequest request, PurchaseCoverageSettings settings, Guid? ignoreLinkKey = null, Guid? ignorePlanKey = null,
        IReadOnlyCollection<Guid>? ignoreLinkKeys = null)
    {
        var doc = PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);

        var contract = await context.PurchaseContracts.AsNoTracking()
                           .FirstOrDefaultAsync(c => c.Key == request.PurchaseContractKey)
                       ?? throw new DefaultException("Contrato não encontrado.");

        var owners = await PurchaseFiscalReconciliationQuery.OwnerCardCodesAsync(context, invoice.CardCode);
        if (!owners.Contains(contract.CardCode))
            throw new DefaultException($"O contrato {contract.Code} é de outro fornecedor.");

        if (contract.Status != ContractStatus.Approved)
            throw new DefaultException($"O contrato {contract.Code} não está aprovado.");

        if (settings.RequireSameItem && !string.Equals(contract.ItemCode, line.ItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O produto da NF {doc} ({line.ItemCode}) difere do produto do contrato {contract.Code} ({contract.ItemCode}).");

        if (request.StorageTransactionKey is { } transactionKey)
            await EnsureTransactionAsync(context, invoice, line, doc, contract, transactionKey);

        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == line.ItemCode);
        var lineKg = PurchaseCoverageRules.LineKg(line, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(line.ItemCode ?? "", line.UnitOfMeasureCode ?? ""));
        var lineAmount = PurchaseCoverageRules.LineAmount(line);

        var (usedKg, usedAmount) = await UsedAsync(context, request.PurchaseInvoiceItemKey, ignoreLinkKey, ignorePlanKey,
            ignoreLinkKeys: ignoreLinkKeys);

        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
        FiscalCoverageRules.EnsureProportional(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
    }

    /// <summary>
    /// O que a linha já cobre no banco: vínculos vivos + planos (kg e R$). Teto do vínculo à mão e da conversão da
    /// conciliação antiga. Lê só o gravado (<c>AsNoTracking</c>): o que está pendente no change tracker é de quem chama.
    /// </summary>
    public static async Task<(decimal Kg, decimal Amount)> UsedAsync(AppDbContext context, Guid lineKey,
        Guid? ignoreLinkKey = null, Guid? ignorePlanKey = null, CancellationToken ct = default,
        IReadOnlyCollection<Guid>? ignoreLinkKeys = null)
    {
        var links = PurchaseCoverageRules.Live(context)
            .Where(l => l.PurchaseInvoiceItemKey == lineKey && (ignoreLinkKey == null || l.Key != ignoreLinkKey));
        // Só com chaves a ignorar: a consulta dos demais chamadores fica como era.
        if (ignoreLinkKeys is { Count: > 0 })
        {
            var ignored = ignoreLinkKeys.ToList();
            links = links.Where(l => !ignored.Contains(l.Key));
        }

        var linked = await links
            .GroupBy(l => 1)
            .Select(g => new { Quantity = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) })
            .FirstOrDefaultAsync(ct);
        var planned = await context.PurchaseCoveragePlans.AsNoTracking()
            .Where(p => p.PurchaseInvoiceItemKey == lineKey && (ignorePlanKey == null || p.Key != ignorePlanKey))
            .GroupBy(p => 1)
            .Select(g => new { Quantity = g.Sum(p => p.Quantity), Amount = g.Sum(p => p.Amount) })
            .FirstOrDefaultAsync(ct);

        return ((linked?.Quantity ?? 0m) + (planned?.Quantity ?? 0m), (linked?.Amount ?? 0m) + (planned?.Amount ?? 0m));
    }

    private static async Task EnsureTransactionAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        string doc, PurchaseContract contract, Guid transactionKey)
    {
        var tx = await context.StorageTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Key == transactionKey)
                 ?? throw new DefaultException("Romaneio não encontrado.");

        PurchaseFiscalReconciliationRules.EnsureTransactionLinkable(tx, invoice.InvoiceType, doc, line.ItemCode);

        var contractKey = contract.Key;
        if (!await context.PurchaseContractsAllocations.AsNoTracking()
                .AnyAsync(a => a.StorageTransactionKey == transactionKey && a.PurchaseContractKey == contractKey))
            throw new DefaultException($"O romaneio {tx.Code} não está alocado no contrato {contract.Code}.");
    }
}
