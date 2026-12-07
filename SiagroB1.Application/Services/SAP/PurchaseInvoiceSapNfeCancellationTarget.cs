using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Alvo do Documento de Entrada emitido pelo SAP na máquina do cancelamento pelo TaxPlus: a contra-nota do produtor
/// (GAC-1226 fatia 4: OPCH, <c>PurchaseInvoices(n)/Cancel</c>, lote 18, pedidos <see cref="SapRequestDocumentType.PurchaseInvoice"/>)
/// e a devolução de compra (fatia 5: ORPC, <c>PurchaseCreditNotes(n)/Cancel</c>, lote 19, pedidos
/// <see cref="SapRequestDocumentType.PurchaseReturn"/>).
/// </summary>
internal sealed class PurchaseInvoiceSapNfeCancellationTarget(IUnitOfWork db, PurchaseInvoicesCancelService cancel,
    TimeProvider clock) : ISapNfeCancellationTarget<PurchaseInvoice>
{
    public string NotFoundMessage => "Documento de entrada não encontrado.";

    public SapMarketingDocument KindOf(PurchaseInvoice document) => PurchaseInvoiceSapTracking.IsPurchaseReturnKind(document)
        ? SapMarketingDocument.PurchaseCreditNote
        : SapMarketingDocument.PurchaseInvoice;

    public SapRequestDocumentType TypeOf(PurchaseInvoice document) => PurchaseInvoiceSapTracking.IsPurchaseReturnKind(document)
        ? SapRequestDocumentType.PurchaseReturn
        : SapRequestDocumentType.PurchaseInvoice;

    public Task<PurchaseInvoice?> FindAsync(Guid key, CancellationToken ct) =>
        db.Context.PurchaseInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);

    /// <summary>As regras de negócio do cancelamento; a trava da contra-nota no SAP não entra (é o próprio caminho dela).</summary>
    public Task EnsureCanCancelAsync(Guid key) => cancel.EnsureCanCancelAsync(key);

    /// <summary>Entrada sem trava: quem chama já segura <c>nfe:{Key}</c> (não reentrante).</summary>
    public Task CancelAfterNfeAsync(Guid key, string userName) => cancel.CancelAfterNfeAsync(key, userName);

    public void SetPending(PurchaseInvoice document, string reason) =>
        PurchaseInvoiceSapTracking.SetPending(document, reason, clock.GetLocalNow().DateTime);

    public void Touch(PurchaseInvoice document, string userName)
    {
        document.UpdatedBy = userName;
        document.UpdatedAt = clock.GetLocalNow().DateTime;
    }

    public int? SapDocEntry(PurchaseInvoice document) => document.SapDocEntry;
}
