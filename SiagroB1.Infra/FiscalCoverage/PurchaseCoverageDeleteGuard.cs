using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculo de cobertura fiscal de COMPRA (GAC-1226 A1) nunca é apagado, e as FKs dele são Restrict: excluir a linha, o
/// Documento de Entrada ou o contrato de compra que ele referencia estouraria 547 no SQL Server. Quem exclui recusa com
/// estas mensagens. Mesmo papel do <see cref="FiscalCoverageDeleteGuard"/> da venda.
/// <para>Revisão final I3: a conciliação antiga (<c>PURCHASE_FISCAL_RECONCILIATIONS</c>) também tem FK Restrict para a linha.
/// Com a chave desligada o interceptor a apaga junto com a linha (caminho de antes, intocado); com a chave ligada ele não a
/// toca mais. Então, com a chave ligada, a exclusão da linha ou do documento leva junto as linhas antigas JÁ convertidas
/// (<c>ConvertedAt</c> preenchido: superadas pelo vínculo ou plano) e recusa se houver alguma ainda não convertida. Sem
/// <see cref="IConfiguration"/> a chave conta como desligada.</para>
/// </summary>
public static class PurchaseCoverageDeleteGuard
{
    public const string DocumentMessage =
        "Este documento de entrada já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.";

    public const string LineMessage =
        "Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e lance outro.";

    public const string ContractMessage =
        "Este contrato de compra já teve cobertura fiscal registrada e não pode ser excluído.";

    public const string UnconvertedReconciliationMessage =
        "Esta NF tem conciliação antiga ainda não convertida para a cobertura fiscal. Grave a Integração SAP para converter e tente de novo.";

    /// <summary>
    /// Alguma linha do documento carrega vínculo, em qualquer situação. Roda ANTES do interceptor: com as linhas rastreadas
    /// ele responderia a mensagem da linha. (Documento de produtor com contranota nunca chega aqui: a exclusão já recusa
    /// qualquer contranota que o referencie.)
    /// </summary>
    public static async Task EnsureInvoiceDeletableAsync(DbContext context, Guid invoiceKey, IConfiguration? configuration = null)
    {
        var linked = await context.Set<FiscalCoverageLink>().AsNoTracking()
            .AnyAsync(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey == invoiceKey);
        if (linked)
            throw new DefaultException(DocumentMessage);

        await SettleOldReconciliationAsync(context, configuration, OldRowsOfInvoice(context, invoiceKey));
    }

    /// <summary>
    /// A linha, ou a linha da contranota que aponta para ela (<c>ProducerInvoiceItemKey</c>), carrega vínculo em qualquer
    /// situação. Plano de cobertura não conta: some em cascata com a linha do produtor.
    /// </summary>
    public static Task EnsureLineDeletableAsync(DbContext context, Guid lineKey, IConfiguration? configuration = null) =>
        EnsureLinesDeletableAsync(context, [lineKey], configuration);

    /// <summary>Mesma regra para um conjunto de linhas, numa consulta só (edição do documento que remove linhas).</summary>
    public static async Task EnsureLinesDeletableAsync(DbContext context, IReadOnlyCollection<Guid> lineKeys,
        IConfiguration? configuration = null)
    {
        if (lineKeys.Count == 0)
            return;

        var keys = lineKeys.Select(k => (Guid?)k).ToList();
        var linked = await context.Set<FiscalCoverageLink>().AsNoTracking()
            .AnyAsync(l => keys.Contains(l.PurchaseInvoiceItemKey) ||
                           keys.Contains(l.PurchaseInvoiceItem!.ProducerInvoiceItemKey));
        if (linked)
            throw new DefaultException(LineMessage);

        await SettleOldReconciliationAsync(context, configuration, OldRowsOfLines(context, lineKeys.ToList()));
    }

    /// <summary>Linhas da conciliação antiga das linhas do documento. Só LINQ traduzível.</summary>
    internal static IQueryable<PurchaseFiscalReconciliation> OldRowsOfInvoice(DbContext context, Guid invoiceKey) =>
        context.Set<PurchaseFiscalReconciliation>().Where(r => r.PurchaseInvoiceItem!.PurchaseInvoiceKey == invoiceKey);

    /// <summary>Linhas da conciliação antiga das linhas dadas. Só LINQ traduzível.</summary>
    internal static IQueryable<PurchaseFiscalReconciliation> OldRowsOfLines(DbContext context, List<Guid> lineKeys) =>
        context.Set<PurchaseFiscalReconciliation>().Where(r => lineKeys.Contains(r.PurchaseInvoiceItemKey));

    /// <summary>
    /// Revisão final I3, só com a chave ligada: linha antiga não convertida recusa; as convertidas são ENFILEIRADAS para
    /// remoção (quem chama grava, no mesmo SaveChanges da exclusão). Desligada, nada — o interceptor segue apagando como antes.
    /// Sem linha antiga, uma consulta e nenhuma leitura da configuração.
    /// </summary>
    private static async Task SettleOldReconciliationAsync(DbContext context, IConfiguration? configuration,
        IQueryable<PurchaseFiscalReconciliation> oldRows)
    {
        var rows = await oldRows.AsNoTracking().Select(r => new { r.Key, r.ConvertedAt }).ToListAsync();
        if (rows.Count == 0 || await PurchaseCoverageSettings.TryReadAsync(context, configuration) is null)
            return;

        if (rows.Any(r => r.ConvertedAt == null))
            throw new DefaultException(UnconvertedReconciliationMessage);

        var keys = rows.Select(r => r.Key).ToList();
        context.Set<PurchaseFiscalReconciliation>().RemoveRange(
            await context.Set<PurchaseFiscalReconciliation>().Where(r => keys.Contains(r.Key)).ToListAsync());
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
