using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Documento de entrada que outro referencia não se exclui: a remessa aponta a NF mãe, a devolução aponta a origem, o
/// complemento aponta a linha complementada. As FKs são Restrict e valem para o documento cancelado também: sem esta
/// recusa, excluir estouraria 547 no banco real (o InMemory dos testes não acusa).
/// A contra-nota tem a guarda dela: <see cref="PurchaseInvoiceCounterNote.EnsureNotReferencedAsync"/>.
/// </summary>
internal static class PurchaseInvoiceReferenceGuard
{
    public const string ReferencedMessage = "Este documento é referenciado por outro documento de entrada (nº {0}). "
                                            + "Exclua ou desvincule o documento que o referencia antes de excluir.";

    public const string LineReferencedMessage = "Esta linha é referenciada por outro documento de entrada (nº {0}). "
                                                + "Exclua ou desvincule o documento que a referencia antes de excluir.";

    public static async Task EnsureNotReferencedAsync(AppDbContext context, PurchaseInvoice invoice)
    {
        var lineKeys = invoice.Items.Where(l => l.Key is not null).Select(l => l.Key!.Value).ToList();
        var number = await ByDocument(context, invoice.Key).FirstOrDefaultAsync()
                     ?? await ByLine(context, invoice.Key, lineKeys).FirstOrDefaultAsync();

        if (number is not null)
            throw new DefaultException(string.Format(ReferencedMessage, number));
    }

    /// <summary>Linhas que saem do documento, uma a uma ou ao salvar o documento sem elas.</summary>
    public static async Task EnsureLinesNotReferencedAsync(AppDbContext context, Guid invoiceKey, IEnumerable<PurchaseInvoiceItem> lines)
    {
        var lineKeys = lines.Where(l => l.Key is not null).Select(l => l.Key!.Value).ToList();
        if (await ByLine(context, invoiceKey, lineKeys).FirstOrDefaultAsync() is { } number)
            throw new DefaultException(string.Format(LineReferencedMessage, number));
    }

    // Duas consultas, e não um OR entre documento e linha: cada uma usa o índice da própria FK.

    internal static IQueryable<string> ByDocument(AppDbContext context, Guid key) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.PurchaseInvoiceOriginKey == key && i.Key != key)
            .OrderBy(i => i.InvoiceNumber)
            .Select(i => i.InvoiceNumber ?? i.TaxDocumentNumber ?? "");

    internal static IQueryable<string> ByLine(AppDbContext context, Guid key, IReadOnlyCollection<Guid> lineKeys) =>
        context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => l.PurchaseInvoiceKey != key
                        && ((l.PurchaseInvoiceItemOriginKey != null && lineKeys.Contains(l.PurchaseInvoiceItemOriginKey.Value))
                            || (l.ComplementedItemKey != null && lineKeys.Contains(l.ComplementedItemKey.Value))))
            .OrderBy(l => l.PurchaseInvoice!.InvoiceNumber)
            .Select(l => l.PurchaseInvoice!.InvoiceNumber ?? l.PurchaseInvoice!.TaxDocumentNumber ?? "");
}
