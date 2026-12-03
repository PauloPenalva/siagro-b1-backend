using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>"Cancelar NF-e" do documento de saída (venda e devolução própria).</summary>
public class SalesInvoicesNfeCancelService(
    IUnitOfWork db,
    BranchNfeSettingsService settingsService,
    INfeSefazClient sefaz,
    SalesInvoiceNfeCancellationHandler handler,
    NfeNumberReservationService reservation,
    ILogger<SalesInvoicesNfeCancelService> logger)
    : NfeCancelServiceBase<SalesInvoice>(new SalesInvoiceNfeStore(db), settingsService, sefaz, handler, reservation, logger)
{
    /// <summary>
    /// GAC-1226 parte B: a NF-e emitida pelo SAP (documento com esboço) é cancelada no SAP, nunca na SEFAZ pelo Siagro.
    /// Documento do STANDALONE nunca tem esboço.
    /// </summary>
    public const string SapIssuedMessage = "A NF-e deste documento foi emitida pelo SAP: cancele ou corrija a nota no SAP.";

    protected override void EnsureIssuer(SalesInvoice document)
    {
        if (document.SapDraftEntry is not null)
            throw new DefaultException(SapIssuedMessage);
    }
}
