using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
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
    public const string MotherCoversContractOnlyMessage =
        "NF mãe de entrega futura cobre o contrato; as entregas são cobertas pelas remessas.";
    public const string MotherRequiredToLinkMessage = "Informe a NF mãe desta remessa antes de vincular.";
    /// <summary>{0} = número da NF mãe, {1} = código do contrato.</summary>
    public const string ContractNotCoveredByMotherMessage = "A NF mãe nº {0} não cobre o contrato {1}.";
    /// <summary>{0} = código do contrato.</summary>
    public const string RemittanceLinksFirstMessage = "Estorne antes os vínculos das remessas desta NF mãe no contrato {0}.";

    /// <summary>O <c>Kind</c> do vínculo novo do documento: o da NF mãe de entrega futura é próprio e fica fora do coberto.</summary>
    public static FiscalCoverageKind KindOf(PurchaseInvoice invoice) =>
        invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother
            ? FiscalCoverageKind.FutureDeliveryInvoice
            : FiscalCoverageKind.Invoice;

    /// <summary>
    /// Papel do documento na entrega futura (GAC-1226 parte B, spec §7.1 e §10.2): a NF mãe só aceita vínculo de
    /// contrato; a remessa adotada sem NF mãe não aceita nenhum. Lê só o documento: serve também para recusar antes de
    /// procurar o contrato do romaneio.
    /// </summary>
    public static void EnsureRoleAcceptsLink(PurchaseInvoice invoice, bool withDelivery)
    {
        if (invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother && withDelivery)
            throw new DefaultException(MotherCoversContractOnlyMessage);
        if (invoice is { FutureDeliveryRole: PurchaseFutureDeliveryRole.Remittance, PurchaseInvoiceOriginKey: null })
            throw new DefaultException(MotherRequiredToLinkMessage);
    }

    /// <summary>
    /// A remessa só cobre contrato que a NF mãe DELA cobre (spec §7.2). Só a existência do vínculo da mãe conta: o kg dele não é
    /// teto da remessa. Nos outros documentos não consulta nada.
    /// </summary>
    public static async Task EnsureMotherCoversContractAsync(AppDbContext context, PurchaseInvoice invoice, Guid contractKey)
    {
        if (invoice is not { FutureDeliveryRole: PurchaseFutureDeliveryRole.Remittance, PurchaseInvoiceOriginKey: { } motherKey }
            || await LiveMotherLinks(context, motherKey, contractKey).AnyAsync())
            return;

        var mother = await context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.Key == motherKey)
            .Select(i => new { i.TaxDocumentNumber, i.InvoiceNumber })
            .FirstOrDefaultAsync();
        var contractCode = await context.PurchaseContracts.AsNoTracking()
            .Where(c => c.Key == contractKey)
            .Select(c => c.Code)
            .FirstOrDefaultAsync();
        throw new DefaultException(string.Format(ContractNotCoveredByMotherMessage,
            PurchaseFutureDeliveryRules.NumberOf(mother?.TaxDocumentNumber, mother?.InvoiceNumber), contractCode));
    }

    /// <summary>Vínculos vigentes (Pending ou Active) da NF mãe com o contrato. Só LINQ traduzível.</summary>
    internal static IQueryable<FiscalCoverageLink> LiveMotherLinks(AppDbContext context, Guid motherKey, Guid contractKey) =>
        PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => l.Kind == FiscalCoverageKind.FutureDeliveryInvoice && l.PurchaseContractKey == contractKey
                        && l.PurchaseInvoiceItem!.PurchaseInvoiceKey == motherKey);

    /// <summary>
    /// Estorno pedido pelo usuário do vínculo da NF mãe: recusado enquanto houver vínculo vigente de remessa dela no contrato
    /// (spec §7.2). O estorno automático (cancelamento, confirmação estornada) é do interceptor e não chama.
    /// </summary>
    public static async Task EnsureMotherLinkReversibleAsync(AppDbContext context, FiscalCoverageLink link, Guid documentKey)
    {
        if (link is not { Kind: FiscalCoverageKind.FutureDeliveryInvoice, PurchaseContractKey: { } contractKey }
            || !await LiveRemittanceLinks(context, documentKey, contractKey).AnyAsync())
            return;

        var contractCode = await context.PurchaseContracts.AsNoTracking()
            .Where(c => c.Key == contractKey)
            .Select(c => c.Code)
            .FirstOrDefaultAsync();
        throw new DefaultException(string.Format(RemittanceLinksFirstMessage, contractCode));
    }

    /// <summary>Vínculos vigentes, no contrato, das remessas que apontam a NF mãe. Só LINQ traduzível.</summary>
    internal static IQueryable<FiscalCoverageLink> LiveRemittanceLinks(AppDbContext context, Guid motherKey, Guid contractKey) =>
        PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => l.PurchaseContractKey == contractKey
                        && l.PurchaseInvoiceItem!.PurchaseInvoice!.PurchaseInvoiceOriginKey == motherKey
                        && l.PurchaseInvoiceItem.PurchaseInvoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance);

    /// <summary>
    /// Ordem: papel na entrega futura → contrato (fornecedor, aprovado, produto; na remessa, coberto pela NF mãe) → romaneio
    /// (tipo, cancelado, estorno de troca, sentido, produto, alocação NO CONTRATO DO PEDIDO) → kg da linha → teto (vínculos vivos + planos da linha) → proporção.
    /// <paramref name="ignoreLinkKeys"/> deixa de fora os vínculos que a mesma gravação substitui ou estorna (o distribuído, os
    /// pares da Conciliação Fiscal de Compras) e <paramref name="ignorePlanKey"/>, o plano que está sendo regravado (mesma
    /// linha, contrato e romaneio): sem isso o vínculo ou o plano antigo contaria duas vezes no teto.
    /// <paramref name="staged"/>: o que a mesma gravação já pôs nesta linha e ainda não está no banco (kg, R$), somado ao que
    /// <see cref="UsedAsync"/> lê — o validador vê o mesmo estado de quem precificou (vários pares numa linha, uma gravação).
    /// <paramref name="existingPlan"/>: revalidação de um plano JÁ validado ao nascer (gravado ou convertido), na transferência
    /// para a contranota. Revalida só o que pode ter mudado por baixo dele: contrato existe (fornecedor, produto), romaneio
    /// (tipo, cancelado, alocação no contrato do plano) e o teto de kg e R$ da linha que recebe (R$ com folga de
    /// <see cref="FiscalCoverageRules.ProportionTolerance"/>). NÃO revalida a aprovação do contrato (encerrar o contrato depois
    /// da entrega é normal) nem a proporção kg×R$ pelo saldo (a conversão precifica pela linha inteira e o Split pela linha
    /// antiga; o último plano ficaria 0,02 fora e travaria a contranota inteira).
    /// </summary>
    public static async Task EnsureAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        PurchaseCoverageLinkRequest request, PurchaseCoverageSettings settings, IReadOnlyCollection<Guid>? ignoreLinkKeys = null,
        Guid? ignorePlanKey = null, (decimal Kg, decimal Amount) staged = default, bool existingPlan = false)
    {
        EnsureRoleAcceptsLink(invoice, request.StorageTransactionKey is not null);

        var doc = PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);

        var contract = await context.PurchaseContracts.AsNoTracking()
                           .FirstOrDefaultAsync(c => c.Key == request.PurchaseContractKey)
                       ?? throw new DefaultException("Contrato não encontrado.");

        var owners = await PurchaseFiscalReconciliationQuery.OwnerCardCodesAsync(context, invoice.CardCode);
        if (!owners.Contains(contract.CardCode))
            throw new DefaultException($"O contrato {contract.Code} é de outro fornecedor.");

        if (!existingPlan && contract.Status != ContractStatus.Approved)
            throw new DefaultException($"O contrato {contract.Code} não está aprovado.");

        if (settings.RequireSameItem && !string.Equals(contract.ItemCode, line.ItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O produto da NF {doc} ({line.ItemCode}) difere do produto do contrato {contract.Code} ({contract.ItemCode}).");

        await EnsureMotherCoversContractAsync(context, invoice, contract.Key);

        if (request.StorageTransactionKey is { } transactionKey)
            await EnsureTransactionAsync(context, invoice, line, doc, contract, transactionKey);

        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == line.ItemCode);
        var lineKg = PurchaseCoverageRules.LineKg(line, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(line.ItemCode ?? "", line.UnitOfMeasureCode ?? ""));
        var lineAmount = PurchaseCoverageRules.LineAmount(line);

        var (dbKg, dbAmount) = await UsedAsync(context, request.PurchaseInvoiceItemKey, ignoreLinkKeys, ignorePlanKey);
        var (usedKg, usedAmount) = (dbKg + staged.Kg, dbAmount + staged.Amount);

        if (existingPlan)
        {
            FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount,
                FiscalCoverageRules.ProportionTolerance);
            return;
        }

        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
        FiscalCoverageRules.EnsureProportional(lineKg, lineAmount, usedKg, usedAmount, request.Quantity, request.Amount);
    }

    /// <summary>
    /// O que a linha já cobre no banco: vínculos vivos, de qualquer natureza, + planos (kg e R$). Teto do vínculo à mão e da conversão da
    /// conciliação antiga. Lê só o gravado (<c>AsNoTracking</c>): o que está pendente no change tracker é de quem chama.
    /// </summary>
    public static async Task<(decimal Kg, decimal Amount)> UsedAsync(AppDbContext context, Guid lineKey,
        IReadOnlyCollection<Guid>? ignoreLinkKeys = null, Guid? ignorePlanKey = null, CancellationToken ct = default)
    {
        var links = PurchaseCoverageRules.Live(context).Where(l => l.PurchaseInvoiceItemKey == lineKey);
        // Só com chaves a ignorar: sem elas, a consulta é a de sempre.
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
