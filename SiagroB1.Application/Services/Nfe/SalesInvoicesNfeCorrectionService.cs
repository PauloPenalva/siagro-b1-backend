using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>"Carta de Correção" do documento de saída (venda e devolução própria).</summary>
public class SalesInvoicesNfeCorrectionService(
    IUnitOfWork db,
    BranchNfeSettingsService settingsService,
    INfeSefazClient sefaz,
    NfeNumberReservationService reservation,
    ILogger<SalesInvoicesNfeCorrectionService> logger)
    : NfeCorrectionServiceBase<SalesInvoice>(db, new SalesInvoiceNfeStore(db), settingsService, sefaz, reservation, logger)
{
    /// <summary>GAC-1226 parte B: a NF-e emitida pelo SAP (documento com esboço) é corrigida no SAP.</summary>
    protected override void EnsureIssuer(SalesInvoice document)
    {
        if (document.SapDraftEntry is not null)
            throw new DefaultException(SalesInvoicesNfeCancelService.SapIssuedMessage);
    }
}
