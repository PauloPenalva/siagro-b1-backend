using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Documentos que impedem cancelar a NF (GAC-1226 §8, RG9): as devoluções não canceladas dela — a mesma condição da
/// recusa de antes ("Documento de saída possui retorno."), agora listando número e situação de cada uma. O projeto 2
/// acrescenta os complementos.
/// </summary>
public static class SalesInvoiceDependents
{
    /// <summary>"devolução 000123 (Confirmada)", pelo número do documento.</summary>
    public static async Task<List<string>> ListAsync(AppDbContext context, Guid invoiceKey) =>
        (await context.SalesInvoices.AsNoTracking()
            .Where(x => x.SalesInvoiceOriginKey == invoiceKey && x.InvoiceType == SalesInvoiceType.Return
                                                           && x.InvoiceStatus != InvoiceStatus.Cancelled)
            .OrderBy(x => x.InvoiceNumber)
            .Select(x => new { x.InvoiceNumber, x.InvoiceStatus })
            .ToListAsync())
        .Select(x => $"devolução {x.InvoiceNumber} ({Describe(x.InvoiceStatus)})")
        .ToList();

    public static string Message(SalesInvoice invoice, IEnumerable<string> dependents) =>
        $"A NF {SapNoteCancellation.NoteNumber(invoice)} tem documentos dependentes. Cancele antes: {string.Join(", ", dependents)}.";

    private static string Describe(InvoiceStatus? status) => status switch
    {
        InvoiceStatus.Confirmed => "Confirmada",
        InvoiceStatus.Returned => "Devolvida",
        _ => "Pendente",
    };
}
