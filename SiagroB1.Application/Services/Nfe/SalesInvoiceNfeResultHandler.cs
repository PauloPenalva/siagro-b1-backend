using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.NfeEmail;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>Retorno da SEFAZ no documento de saída; confirma pelo <see cref="SalesInvoicesConfirmService"/>.</summary>
public class SalesInvoiceNfeResultHandler(
    IUnitOfWork db, SalesInvoicesConfirmService confirm, ILogger<SalesInvoiceNfeResultHandler> logger,
    INfeEmailOutboxService? emailOutbox = null, IAccountingPostingService? accounting = null)
    : NfeResultHandlerBase<SalesInvoice>(db, new SalesInvoiceNfeStore(db), logger, emailOutbox)
{
    private readonly IUnitOfWork _db = db;

    protected override NfeEmailDocumentType EmailDocumentType => NfeEmailDocumentType.Sales;

    /// <summary>
    /// Devolução marcada para nota já Confirmada (GAC-1226): a NF-e autorizada não confirma de novo, mas é ela que faz a
    /// devolução entrar na contabilidade (decisão do cliente em 30/11/2026).
    /// </summary>
    protected override bool CompletesAfterAuthorization(SalesInvoice document) =>
        document.IsNfeReturn && document.InvoiceStatus == InvoiceStatus.Confirmed;

    protected override async Task ConfirmDocumentAsync(Guid key, string userName)
    {
        var invoice = await _db.Context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == key);
        if (invoice is null || !CompletesAfterAuthorization(invoice))
        {
            await confirm.ExecuteAsync(key, userName);
            return;
        }

        // Só o 610/620, pela data da NF-e; evento de fora: mês contábil fechado lança no 1º dia aberto. O motor não lança
        // duas vezes (lançamento vivo do documento), então a consulta repetida não duplica.
        if (accounting is null) return;
        var lines = await _db.Context.SalesInvoicesItems.Where(l => l.SalesInvoiceKey == key).ToListAsync();
        await SalesInvoiceAccountingPosting.PostAsync(_db, accounting, invoice, lines, userName, external: true);
        await _db.SaveChangesAsync();
    }
}
