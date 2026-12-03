using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Alvo do documento de saída na máquina do cancelamento pelo TaxPlus: nota de saída (OINV) na venda, nota de crédito
/// (ORIN) na devolução, decidido só por <see cref="SapDocumentRequestLog.DocumentKindOf(SalesInvoice)"/>.
/// </summary>
internal sealed class SalesInvoiceSapNfeCancellationTarget(IUnitOfWork db, SalesInvoicesCancelService cancel, ILogger logger)
    : ISapNfeCancellationTarget<SalesInvoice>
{
    public string NotFoundMessage => "Documento de saída não encontrado.";

    /// <summary>Documento do SAP do documento: decidido só pelo helper compartilhado (esboço, Transmitir, sincronização).</summary>
    public SapMarketingDocument KindOf(SalesInvoice document) => SapDocumentRequestLog.DocumentKindOf(document);

    /// <summary>Tipo dos pedidos do documento no registro (<see cref="SapRequestDocumentType.SalesReturn"/> na devolução).</summary>
    public SapRequestDocumentType TypeOf(SalesInvoice document) => SapDocumentRequestLog.TypeOf(KindOf(document));

    public Task<SalesInvoice?> FindAsync(Guid key, CancellationToken ct) =>
        db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);

    public Task EnsureCanCancelAsync(Guid key) => cancel.EnsureCanCancelAsync(key, sapIssuedCancellation: true);

    public Task CancelAfterNfeAsync(Guid key, string userName) => cancel.CancelAfterNfeAsync(key, userName);

    public void SetPending(SalesInvoice document, string reason) => SapInvoicePendencies.TrySet(document, reason, logger);

    public void Touch(SalesInvoice document, string userName)
    {
        document.UpdatedBy = userName;
        document.UpdatedAt = DateTime.Now;
    }

    public int? SapDocEntry(SalesInvoice document) => document.SapDocEntry;
}
