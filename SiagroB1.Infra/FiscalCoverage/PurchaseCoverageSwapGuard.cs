using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Exceptions;
using R = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationRules;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// RE8 (GAC-1226 A1, desenho §10/§15.3): romaneio com NF vinculada (vínculo de cobertura de compra não estornado) não troca de
/// contrato ou fornecedor, não perde a alocação e não é cancelado nem estornado até o usuário estornar o vínculo.
/// Decide pelo DADO, sem ler a configuração: a chave da compra não desliga depois que existe vínculo, e sem vínculo
/// (STANDALONE, chave sempre desligada) nada muda.
/// </summary>
public static class PurchaseCoverageSwapGuard
{
    /// <summary>
    /// Recusa com <see cref="PurchaseCoverageRules.SwapRefusal"/> do primeiro vínculo vivo (por data de criação) do romaneio e,
    /// quando <paramref name="purchaseContractKey"/> vem, só dos vínculos daquele contrato. Vínculo estornado nunca recusa.
    /// </summary>
    public static Task EnsureNoLiveLinkAsync(DbContext context, Guid storageTransactionKey, Guid? purchaseContractKey = null) =>
        EnsureNoLiveLinkAsync(context, [storageTransactionKey], purchaseContractKey);

    /// <summary>
    /// Mesma regra para um CONJUNTO de romaneios numa consulta só (quem cancela vários antes da primeira escrita): recusa
    /// com o primeiro vínculo vivo por data de criação entre todos eles.
    /// </summary>
    public static async Task EnsureNoLiveLinkAsync(
        DbContext context, IReadOnlyCollection<Guid> storageTransactionKeys, Guid? purchaseContractKey = null)
    {
        if (storageTransactionKeys.Count == 0)
            return;

        var keys = storageTransactionKeys.Select(k => (Guid?)k).ToList();
        var live = PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => keys.Contains(l.StorageTransactionKey));

        if (purchaseContractKey is { } contractKey)
            live = live.Where(l => l.PurchaseContractKey == contractKey);

        var first = await live
            .OrderBy(l => l.CreatedAt).ThenBy(l => l.Key)
            .Select(l => new
            {
                TransactionCode = l.StorageTransaction!.Code,
                TaxNumber = l.PurchaseInvoiceItem!.PurchaseInvoice!.TaxDocumentNumber,
                TaxSeries = l.PurchaseInvoiceItem.PurchaseInvoice.TaxDocumentSeries,
                InvoiceNumber = l.PurchaseInvoiceItem.PurchaseInvoice.InvoiceNumber,
                ContractCode = l.PurchaseContract!.Code,
            })
            .FirstOrDefaultAsync();

        if (first is null)
            return;

        // O número é o que o usuário vê (o da NF; sem ele, o do documento); no vínculo da contranota é o dela mesma.
        throw new DefaultException(PurchaseCoverageRules.SwapRefusal(
            first.TransactionCode ?? string.Empty,
            R.TaxDocument(first.TaxNumber, first.TaxSeries, first.InvoiceNumber),
            first.ContractCode ?? string.Empty));
    }
}
