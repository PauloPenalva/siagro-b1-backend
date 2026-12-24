using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculo de cobertura fiscal (GAC-1226) nunca é apagado, em nenhuma situação, e as FKs dele são Restrict: excluir a
/// linha, o documento, a carga ou o contrato que ele referencia estouraria 547 no SQL Server. Quem exclui pergunta
/// aqui antes de marcar qualquer remoção e recusa com mensagem de negócio. Consultas pelas colunas indexadas.
/// ⚠️ O InMemory dos testes não aplica FK: só a guarda faz o caminho aparecer.
/// </summary>
public static class FiscalCoverageDeleteGuard
{
    public const string DocumentMessage =
        "Este documento já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.";

    public const string LineMessage =
        "Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e emita outro.";

    /// <summary>Alguma linha do documento é a que cobre ou a entrega coberta de um vínculo (qualquer situação).</summary>
    public static async Task EnsureDocumentDeletableAsync(DbContext context, Guid invoiceKey)
    {
        var itemKeys = await context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => i.SalesInvoiceKey == invoiceKey && i.Key != null)
            .Select(i => i.Key!.Value)
            .ToListAsync();
        if (await AnyForItemsAsync(context, itemKeys))
            throw new DefaultException(DocumentMessage);
    }

    /// <summary>A linha é a que cobre ou a entrega coberta de um vínculo (qualquer situação).</summary>
    public static async Task EnsureLineDeletableAsync(DbContext context, Guid itemKey)
    {
        if (await AnyForItemsAsync(context, [itemKey]))
            throw new DefaultException(LineMessage);
    }

    public static Task<bool> AnyForLoadAsync(DbContext context, Guid loadKey) =>
        context.Set<FiscalCoverageLink>().AsNoTracking().AnyAsync(l => l.ShipmentLoadKey == loadKey);

    public static Task<bool> AnyForContractAsync(DbContext context, Guid contractKey) =>
        context.Set<FiscalCoverageLink>().AsNoTracking().AnyAsync(l => l.SalesContractKey == contractKey);

    private static async Task<bool> AnyForItemsAsync(DbContext context, List<Guid> itemKeys)
    {
        if (itemKeys.Count == 0)
            return false;
        var links = context.Set<FiscalCoverageLink>().AsNoTracking();
        var nullableKeys = itemKeys.Select(k => (Guid?)k).ToList();
        return await links.AnyAsync(l => nullableKeys.Contains(l.SalesInvoiceItemKey))
               || await links.AnyAsync(l => nullableKeys.Contains(l.DeliveryItemKey));
    }
}
