using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculo de cobertura fiscal de COMPRA (GAC-1226 A1) nunca é apagado, e as FKs dele são Restrict: excluir a linha, o
/// Documento de Entrada ou o contrato de compra que ele referencia estouraria 547 no SQL Server. Quem exclui recusa com
/// estas mensagens. Mesmo papel do <see cref="FiscalCoverageDeleteGuard"/> da venda.
/// </summary>
public static class PurchaseCoverageDeleteGuard
{
    public const string DocumentMessage =
        "Este documento de entrada já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.";

    public const string LineMessage =
        "Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e lance outro.";

    public const string ContractMessage =
        "Este contrato de compra já teve cobertura fiscal registrada e não pode ser excluído.";

    /// <summary>
    /// Alguma linha do documento carrega vínculo, em qualquer situação. Roda ANTES do interceptor: com as linhas rastreadas
    /// ele responderia a mensagem da linha. (Documento de produtor com contranota nunca chega aqui: a exclusão já recusa
    /// qualquer contranota que o referencie.)
    /// </summary>
    public static async Task EnsureInvoiceDeletableAsync(DbContext context, Guid invoiceKey)
    {
        var linked = await context.Set<FiscalCoverageLink>().AsNoTracking()
            .AnyAsync(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey == invoiceKey);
        if (linked)
            throw new DefaultException(DocumentMessage);
    }

    /// <summary>
    /// A linha, ou a linha da contranota que aponta para ela (<c>ProducerInvoiceItemKey</c>), carrega vínculo em qualquer
    /// situação. Plano de cobertura não conta: some em cascata com a linha do produtor.
    /// </summary>
    public static Task EnsureLineDeletableAsync(DbContext context, Guid lineKey) =>
        EnsureLinesDeletableAsync(context, [lineKey]);

    /// <summary>Mesma regra para um conjunto de linhas, numa consulta só (edição do documento que remove linhas).</summary>
    public static async Task EnsureLinesDeletableAsync(DbContext context, IReadOnlyCollection<Guid> lineKeys)
    {
        if (lineKeys.Count == 0)
            return;

        var keys = lineKeys.Select(k => (Guid?)k).ToList();
        var linked = await context.Set<FiscalCoverageLink>().AsNoTracking()
            .AnyAsync(l => keys.Contains(l.PurchaseInvoiceItemKey) ||
                           keys.Contains(l.PurchaseInvoiceItem!.ProducerInvoiceItemKey));
        if (linked)
            throw new DefaultException(LineMessage);
    }

    /// <summary>Vínculo (qualquer situação) ou plano de cobertura aponta para o contrato (FKs Restrict).</summary>
    public static async Task EnsureContractDeletableAsync(DbContext context, Guid contractKey)
    {
        var linked = await context.Set<FiscalCoverageLink>().AsNoTracking().AnyAsync(l => l.PurchaseContractKey == contractKey)
                     || await context.Set<PurchaseCoveragePlan>().AsNoTracking().AnyAsync(p => p.PurchaseContractKey == contractKey);
        if (linked)
            throw new DefaultException(ContractMessage);
    }
}
