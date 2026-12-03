using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>"Cancelar NF-e" do documento de entrada.</summary>
public class PurchaseInvoicesNfeCancelService(
    IUnitOfWork db,
    BranchNfeSettingsService settingsService,
    INfeSefazClient sefaz,
    PurchaseInvoiceNfeCancellationHandler handler,
    NfeNumberReservationService reservation,
    ILogger<PurchaseInvoicesNfeCancelService> logger)
    : NfeCancelServiceBase<PurchaseInvoice>(new PurchaseInvoiceNfeStore(db), settingsService, sefaz, handler, reservation, logger)
{
    protected override void EnsureIssuer(PurchaseInvoice document)
    {
        if (document.IssuerType != DocumentIssuerType.Own)
            throw new DefaultException("NF-e de terceiro não é cancelada pelo Siagro: use o Cancelar do documento.");

        // GAC-1226 fatia 4: a contra-nota emitida pelo SAP nunca é cancelada direto na SEFAZ — o documento seria cancelado
        // com a nota de entrada viva no SAP. Em SAPB1 o "Cancelar NF-e" vai pelo TaxPlus (SapPurchaseInvoiceCancelService).
        PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap(document);
    }
}
