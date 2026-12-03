using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Cancelar NF-e" da contra-nota do produtor emitida pelo SAP, em SAPB1 com a API do TaxPlus (GAC-1226 fatia 4, spec
/// §6.6). Mesmo desenho do <see cref="SapSalesInvoiceCancelService"/>, pela mesma máquina
/// (<see cref="SapNfeCancellationCore{TDocument}"/>, alvo <see cref="PurchaseInvoiceSapNfeCancellationTarget"/>): NF-e na
/// SEFAZ (pedido ao TaxPlus, lote 18) → nota de entrada no SAP (<c>PurchaseInvoices(n)/Cancel</c>) → documento no Siagro
/// (<see cref="PurchaseInvoicesCancelService.CancelAfterNfeAsync"/>, que não toma a trava nem passa pela trava da
/// contra-nota no SAP). Textos, prazos e saídas da espera são os da venda; a rodada continua os pedidos em aberto.
/// </summary>
/// <remarks>
/// A trava é a <c>nfe:{Key}</c> do documento (tomada pela máquina, sem espera). Durante a espera o documento continua
/// Autorizado com <see cref="SapSalesInvoiceCancelService.RequestedReason"/>; com a NF-e cancelada e a nota do SAP ainda
/// devida, <see cref="SapSalesInvoiceCancelService.SapPendingReason"/> e o aviso em <c>SapPendingReason</c>. Nada disso
/// precisa de trava própria: com <c>SapDocEntry</c> preenchido, <see cref="PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap"/>
/// já bloqueia editar, excluir, estornar e cancelar. O STANDALONE continua no <see cref="PurchaseInvoicesNfeCancelService"/>.
/// </remarks>
public class SapPurchaseInvoiceCancelService(
    IUnitOfWork db,
    ITaxPlusApiClient api,
    TaxPlusSalesInvoiceLocator locator,
    ISapServiceLayerClient sap,
    SapServiceLayerOptions serviceLayerOptions,
    SapErpDbContext sapDb,
    SapDocumentRequestLog log,
    PurchaseInvoicesCancelService cancel,
    NfeNumberReservationService emissionLock,
    TimeProvider clock,
    ILogger<SapPurchaseInvoiceCancelService> logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IPurchaseInvoiceNfeCanceller
{
    public const string NotCounterNoteMessage = "Em SAPB1 só a NF-e da contra-nota emitida pelo SAP é cancelada pelo Siagro.";

    private SapNfeCancellationCore<PurchaseInvoice>? _core;

    /// <summary>A máquina do cancelamento com o alvo da contra-nota (sob demanda: evita o aviso CS9124).</summary>
    private SapNfeCancellationCore<PurchaseInvoice> Core => _core ??= new SapNfeCancellationCore<PurchaseInvoice>(db, api,
        locator, sap, serviceLayerOptions, sapDb, log, emissionLock, clock, logger, delay ?? Task.Delay,
        new PurchaseInvoiceSapNfeCancellationTarget(db, cancel, clock));

    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName) =>
        Core.CancelAsync(key, justification, userName, EnsureCancellableAsync);

    /// <summary>
    /// Continuação da rotina: o passo do TaxPlus sempre; o do SAP só com <paramref name="callSap"/>. Trava tomada →
    /// <see cref="DefaultException"/> com <see cref="SapSalesInvoiceCancelService.BusyMessage"/>.
    /// </summary>
    public Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct = default) =>
        Core.ContinueInRoundAsync(key, callSap, ct);

    /// <summary>
    /// A contra-nota tem "Cancelar NF-e" do Siagro em aberto (<see cref="SapSalesInvoiceCancelService.IsRequestOpen"/>)?
    /// Leitura sem a trava, para o retorno da NF-e e o "Atualizar situação" decidirem quem continua.
    /// </summary>
    public static async Task<bool> HasOpenRequestAsync(SapDocumentRequestLog log, Guid key, InvoiceStatus? invoiceStatus)
    {
        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, SapRequestDocumentType.PurchaseInvoice);
        return SapSalesInvoiceCancelService.IsRequestOpen(last?.Status, invoiceStatus);
    }

    /// <summary>Contra-notas vivas com pedido em aberto (<see cref="SapSalesInvoiceCancelService.IsRequestOpen"/>), para a rotina.</summary>
    public virtual async Task<IReadOnlyList<Guid>> FindOpenRequestsAsync(CancellationToken ct = default)
    {
        var rows = await OpenRequestsQuery(db.Context).ToListAsync(ct);
        return rows.GroupBy(r => r.DocumentKey)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .Where(r => SapSalesInvoiceCancelService.IsRequestOpen(r.Status, r.InvoiceStatus))
            .Select(r => r.DocumentKey)
            .ToList();
    }

    internal sealed record OpenRequestRow(Guid DocumentKey, SapRequestStatus Status, DateTime CreatedAt,
        InvoiceStatus InvoiceStatus);

    /// <summary>
    /// Pedidos <c>CancelNfe</c> do tipo da contra-nota (OPCH) de Documentos de Entrada próprios com nota no SAP, Pendentes
    /// ou Confirmados. Estática para o teste de tradução.
    /// </summary>
    internal static IQueryable<OpenRequestRow> OpenRequestsQuery(AppDbContext context) =>
        from request in context.SapDocumentRequests.AsNoTracking()
        join invoice in context.PurchaseInvoices.AsNoTracking() on request.DocumentKey equals invoice.Key
        where request.Operation == SapRequestOperation.CancelNfe
              && request.DocumentType == SapRequestDocumentType.PurchaseInvoice
              && invoice.IssuerType == DocumentIssuerType.Own && invoice.SapDocEntry != null
              && (invoice.InvoiceStatus == InvoiceStatus.Pending || invoice.InvoiceStatus == InvoiceStatus.Confirmed)
        select new OpenRequestRow(request.DocumentKey, request.Status, request.CreatedAt, invoice.InvoiceStatus);

    /// <summary>
    /// Só a contra-nota (<see cref="PurchaseInvoiceSapTracking.IsCounterNoteKind"/>) com nota no SAP. "Só autorizada" e a
    /// justificativa vêm depois, na máquina.
    /// </summary>
    private static Task EnsureCancellableAsync(PurchaseInvoice invoice)
    {
        if (!PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice) || invoice.SapDocEntry is null)
            throw new DefaultException(NotCounterNoteMessage);
        return Task.CompletedTask;
    }
}
