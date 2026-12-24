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
    /// <paramref name="ignoreLinkKey"/> deixa de fora o vínculo que está sendo substituído.
    /// </summary>
    public static async Task EnsureAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        PurchaseCoverageLinkRequest request, PurchaseCoverageSettings settings, Guid? ignoreLinkKey = null)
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

        var lineKey = request.PurchaseInvoiceItemKey;
        var linked = await PurchaseCoverageRules.Live(context)
            .Where(l => l.PurchaseInvoiceItemKey == lineKey && (ignoreLinkKey == null || l.Key != ignoreLinkKey))
            .GroupBy(l => 1)
            .Select(g => new { Quantity = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) })
            .FirstOrDefaultAsync();
        var planned = await context.PurchaseCoveragePlans.AsNoTracking()
            .Where(p => p.PurchaseInvoiceItemKey == lineKey)
            .GroupBy(p => 1)
            .Select(g => new { Quantity = g.Sum(p => p.Quantity), Amount = g.Sum(p => p.Amount) })
            .FirstOrDefaultAsync();

        var usedKg = (linked?.Quantity ?? 0m) + (planned?.Quantity ?? 0m);
        var usedAmount = (linked?.Amount ?? 0m) + (planned?.Amount ?? 0m);

        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
        FiscalCoverageRules.EnsureProportional(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
    }

    private static async Task EnsureTransactionAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        string doc, PurchaseContract contract, Guid transactionKey)
    {
        var tx = await context.StorageTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Key == transactionKey)
                 ?? throw new DefaultException("Romaneio não encontrado.");

        if (!PurchaseFiscalReconciliationRules.IsLinkable(tx.TransactionType))
            throw new DefaultException(
                $"O romaneio {tx.Code} não é romaneio de compra (Compra, Dev.Compra, Compl.Qtd., Quebra ou Sobra Descarga).");

        if (tx.TransactionStatus == StorageTransactionsStatus.Cancelled)
            throw new DefaultException($"O romaneio {tx.Code} está cancelado.");

        if (tx.TransactionType == StorageTransactionType.PurchaseReturn && tx.PurchaseTransactionChangeKey != null)
            throw new DefaultException("Estorno de troca de fornecedor/armazém não recebe nota fiscal.");

        if (!PurchaseFiscalReconciliationRules.SenseMatches(invoice.InvoiceType, tx.TransactionType))
            throw new DefaultException(
                "NF de devolução só se vincula a Dev.Compra ou Quebra Descarga; NF normal, a Compra, Compl.Qtd. ou Sobra Descarga " +
                $"(NF {doc} × romaneio {tx.Code}).");

        if (!string.Equals(line.ItemCode, tx.ItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O produto da NF {doc} ({line.ItemCode}) difere do produto do romaneio {tx.Code} ({tx.ItemCode}).");

        var contractKey = contract.Key;
        if (!await context.PurchaseContractsAllocations.AsNoTracking()
                .AnyAsync(a => a.StorageTransactionKey == transactionKey && a.PurchaseContractKey == contractKey))
            throw new DefaultException($"O romaneio {tx.Code} não está alocado no contrato {contract.Code}.");
    }
}
