using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>Regras puras do vínculo de cobertura fiscal da compra (GAC-1226 A1): situação da NF, kg e R$ da linha, estorno.</summary>
public static class PurchaseCoverageRules
{
    public const string RemovedInReconciliationReason = "Removido na conciliação";
    public const string DistributedReason = "Distribuído nas entregas";

    /// <summary>Usuário gravado nos vínculos que a conversão da conciliação antiga cria.</summary>
    public const string ConversionUser = "conversão";

    /// <summary>
    /// Situação da NF de compra para a cobertura: confirmada (ou devolvida) = Active; pendente = Pending; cancelada no
    /// Siagro ou NF-e cancelada, denegada ou inutilizada = Dead "NF cancelada". Nunca devolve None: a compra não tem data de corte.
    /// </summary>
    public static (CoverageDocumentState State, string? Reason) StateOf(PurchaseInvoice invoice)
    {
        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled
            || invoice.NfeStatus is NfeStatus.Cancelled or NfeStatus.Denied or NfeStatus.Voided)
            return (CoverageDocumentState.Dead, FiscalCoverageRules.CancelledReason);

        return invoice.InvoiceStatus == InvoiceStatus.Pending
            ? (CoverageDocumentState.Pending, null)
            : (CoverageDocumentState.Active, null);
    }

    /// <summary>R$ da linha: o total dela, sem frete, seguro nem Funrural.</summary>
    public static decimal LineAmount(PurchaseInvoiceItem line) => line.Total;

    /// <summary>Kg da linha (3 casas, ToEven); null quando a unidade não tem fator para kg.</summary>
    public static decimal? LineKg(PurchaseInvoiceItem line, ItemComplement? complement) =>
        LineKg(line.Quantity, PurchaseFiscalReconciliationRules.KgFactor(line.UnitOfMeasureCode, complement));

    /// <summary>A mesma conta para quem já tem o fator (leituras em lote).</summary>
    public static decimal? LineKg(decimal quantity, decimal? factor) =>
        factor is { } f ? Math.Round(quantity * f, 3, MidpointRounding.ToEven) : null;

    /// <summary>
    /// Vínculos de compra vigentes (não estornados), de qualquer natureza: teto da linha, guardas e travas. Para somar o que
    /// está coberto por NF, <see cref="LiveDeliveryCoverage"/>. Só LINQ traduzível: serve de base para consultas que vão ao SQL.
    /// </summary>
    public static IQueryable<FiscalCoverageLink> Live(DbContext context) =>
        context.Set<FiscalCoverageLink>()
            .Where(l => l.Side == FiscalCoverageSide.Purchase && l.Status != FiscalCoverageStatus.Reversed);

    /// <summary>
    /// O único <c>Kind</c> que cobre entrega, contrato e NF recebida. A NF mãe de entrega futura cobre as mesmas mercadorias que
    /// as remessas dela cobrem de novo: somar os dois contaria em dobro (GAC-1226 parte B, spec §7.3).
    /// </summary>
    public const FiscalCoverageKind DeliveryCoverageKind = FiscalCoverageKind.Invoice;

    /// <summary>
    /// Vínculos vigentes que cobrem entrega, contrato ou NF recebida (<see cref="DeliveryCoverageKind"/>): a base de toda soma
    /// de "coberto por NF". Só LINQ traduzível.
    /// </summary>
    public static IQueryable<FiscalCoverageLink> LiveDeliveryCoverage(DbContext context) =>
        Live(context).Where(l => l.Kind == DeliveryCoverageKind);

    /// <summary>Estorna o vínculo: nunca se apaga nem se edita. <paramref name="manually"/> impede a sincronização de recriá-lo.</summary>
    public static void Reverse(FiscalCoverageLink link, DateTime now, string userName, string reason, bool manually)
    {
        link.Status = FiscalCoverageStatus.Reversed;
        link.ReversedAt = now;
        link.ReversedBy = userName;
        link.ReversalReason = reason;
        link.ReversedManually = manually;
    }

    public static string SwapRefusal(string transactionCode, string taxDocument, string contractCode) =>
        $"O romaneio {transactionCode} tem a NF {taxDocument} vinculada ao contrato {contractCode}. Estorne o vínculo de cobertura antes de continuar.";
}
