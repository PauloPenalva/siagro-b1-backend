using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Contabilização on-line do Documento de Saída (610 itens / 620 total) e o estorno dela (630 / 635).
/// Devolução marcada para nota (GAC-1226; decisão do cliente em 30/11/2026): só contabiliza quando a nota existe — NF-e
/// própria autorizada ou nota do cliente informada —, pela data da nota. Sem nota não lança nada; o estorno só existe se
/// houve lançamento (o motor procura o lançamento vivo do documento).
/// </summary>
public static class SalesInvoiceAccountingPosting
{
    /// <summary>Data do 610/620; nula = ainda não contabiliza (devolução marcada sem nota).</summary>
    public static DateTime? PostingDate(SalesInvoice invoice) =>
        invoice.IsNfeReturn ? SalesInvoiceFiscalDate.Of(invoice) : invoice.InvoiceDate ?? DateTime.Today;

    /// <param name="external">Evento de fora (retorno da SEFAZ): mês contábil fechado lança no 1º dia aberto.</param>
    public static async Task PostAsync(IUnitOfWork db, IAccountingPostingService accounting, SalesInvoice invoice,
        IReadOnlyList<SalesInvoiceItem> lines, string userName, bool external = false)
    {
        if (PostingDate(invoice) is not { } date) return;

        var (items, document) = await SalesInvoicePostingContext.BuildAsync(db, invoice, lines,
            SalesInvoicePostingContext.ConfirmEvent, date, external);
        await accounting.PostAsync("610", items, userName);
        await accounting.PostAsync("620", document, userName);
    }

    /// <summary>Estorna o 610/620 do documento; sem lançamento vivo dele, não faz nada.</summary>
    public static async Task ReverseAsync(IUnitOfWork db, IAccountingPostingService accounting, SalesInvoice invoice,
        IReadOnlyList<SalesInvoiceItem> lines, DateTime date, string userName, bool external = false)
    {
        var (items, document) = await SalesInvoicePostingContext.BuildAsync(db, invoice, lines,
            SalesInvoicePostingContext.UndoEvent, date, external);
        await accounting.PostReversalAsync("630", items, SalesInvoicePostingContext.ConfirmEvent, userName);
        await accounting.PostReversalAsync("635", document, SalesInvoicePostingContext.ConfirmEvent, userName);
    }
}
