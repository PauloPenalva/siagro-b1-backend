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
    public static async Task<List<string>> ListAsync(AppDbContext context, Guid invoiceKey)
    {
        // Devoluções físicas, complementos e devoluções fiscais não cancelados que citam a NF (cabeçalho ou linha de
        // origem). Os de ajuste fiscal contam mesmo Pendentes; Cancelado nunca trava. Enum inline: IsReturnDocument()
        // não traduz em consulta.
        var rows = await context.SalesInvoices.AsNoTracking()
            .Where(x => x.InvoiceStatus != InvoiceStatus.Cancelled
                        && ((x.InvoiceType == SalesInvoiceType.Return && x.SalesInvoiceOriginKey == invoiceKey)
                            || ((x.InvoiceType == SalesInvoiceType.Complement || x.InvoiceType == SalesInvoiceType.FiscalReturn)
                                && (x.SalesInvoiceOriginKey == invoiceKey
                                    || x.Items.Any(i => i.SalesInvoiceItemOrigin != null
                                                        && i.SalesInvoiceItemOrigin.SalesInvoiceKey == invoiceKey)))))
            .Select(x => new { x.InvoiceNumber, x.InvoiceStatus, x.InvoiceType })
            .ToListAsync();

        return rows
            .OrderBy(x => x.InvoiceType == SalesInvoiceType.Return ? 0 : x.InvoiceType == SalesInvoiceType.Complement ? 1 : 2)
            .ThenBy(x => x.InvoiceNumber, StringComparer.Ordinal)
            .Select(x => $"{Label(x.InvoiceType)} {x.InvoiceNumber} ({Describe(x.InvoiceStatus)})")
            .ToList();
    }

    private static string Label(SalesInvoiceType type) => type switch
    {
        SalesInvoiceType.Complement => "complemento",
        SalesInvoiceType.FiscalReturn => "devolução fiscal",
        _ => "devolução",
    };

    public static string Message(SalesInvoice invoice, IEnumerable<string> dependents) =>
        $"A NF {SapNoteCancellation.NoteNumber(invoice)} tem documentos dependentes. Cancele antes: {string.Join(", ", dependents)}.";

    private static string Describe(InvoiceStatus? status) => status switch
    {
        InvoiceStatus.Confirmed => "Confirmada",
        InvoiceStatus.Returned => "Devolvida",
        _ => "Pendente",
    };
}
