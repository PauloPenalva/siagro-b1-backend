using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Desfecho de uma continuação da rotina (<see cref="SapSalesInvoiceCancelService.ContinueInRoundAsync"/>).</summary>
/// <param name="HadOpenRequest">Havia cancelamento pedido pelo Siagro em aberto.</param>
/// <param name="ServiceLayerUnavailable">A Service Layer não pôde ser usada (login recusado, não configurada, sem
/// resposta, resultado incerto, guarda de ambiente): a rodada não chama mais o SAP.</param>
public sealed record SiagroCancellationContinuation(bool HadOpenRequest, bool ServiceLayerUnavailable);

/// <summary>
/// "Cancelar" do documento de saída emitido pelo Siagro em SAPB1 com a API do TaxPlus (GAC-1226, spec §5.7). Ordem
/// fixa: NF-e na SEFAZ (pedido ao TaxPlus) → nota no SAP (Service Layer) → documento no Siagro (caminho pós-NF-e, que
/// devolve os saldos de carga e contrato). Nada é cancelado no SAP antes de a SEFAZ confirmar. A máquina fica em
/// <see cref="SapNfeCancellationCore{TDocument}"/> (alvo <see cref="SalesInvoiceSapNfeCancellationTarget"/>); aqui ficam
/// os textos, as consultas de pedido em aberto e as recusas próprias do documento de saída.
/// <para>
/// A devolução de venda com NF-e própria autorizada (GAC-1226 fatia 2, spec §7.4/§7.5) passa pela MESMA máquina: o tipo do
/// documento vem só de <see cref="SapDocumentRequestLog.DocumentKindOf(SalesInvoice)"/> — lote 14 com a nota de crédito,
/// <c>CreditNotes(n)/Cancel</c>, situação lida no ORIN, pedidos gravados como
/// <see cref="SapRequestDocumentType.SalesReturn"/>. O último passo é o da sincronização para a nota de crédito cancelada
/// no SAP com NF-e própria (NF-e cancelada + cancelamento pós-NF-e, que reabre a recusa). Nota do cliente e nota pendente
/// não são deste serviço (<see cref="CustomerNoteMessage"/>, <see cref="PendingReturnMessage"/>).
/// </para>
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>"Pedido em aberto" é decidido só por <see cref="IsRequestOpen"/>: último <c>CancelNfe</c> do documento
/// pendente, ou bem-sucedido com o documento ainda vivo (NF-e cancelada, nota do SAP ainda devida — nova tentativa).
/// Com pedido em aberto a NF-e nunca é pedida de novo: o "Cancelar" e a rotina só continuam.</item>
/// <item>A trava de emissão do documento (a mesma <c>sp_getapplock</c> do Transmitir, sem espera) segura o duplo
/// clique e a rotina: dois pedidos nunca são abertos juntos e a nota nunca é cancelada por dois caminhos ao mesmo
/// tempo. Quem chega depois é recusado.</item>
/// <item>Durante a espera o documento continua Autorizado, com <c>NfeStatusReason = RequestedReason</c> (é por ele
/// que <see cref="SalesInvoiceNfeLock"/> trava edição e recusa de carga) e a justificativa em
/// <c>NfeCancellationReason</c>. Com a NF-e cancelada e a nota do SAP ainda devida (recusa do SAP, resultado incerto ou
/// documento recusado), o retorno passa a <c>SapPendingReason</c>, que também trava, com a pendência
/// <c>SapCancelPending</c>.</item>
/// <item>Saídas da espera (revisão final, I1): nota já cancelada no SAP (<c>OINV.CANCELED = 'Y'</c>; <c>ORIN</c> na
/// devolução) conta como NF-e
/// cancelada; situação 5/12/25 com histórico novo é rejeição do evento; pedido pendente há mais de
/// <see cref="PendingRequestTimeoutMinutes"/> minutos é encerrado e destrava o documento (se a NF-e for cancelada depois,
/// o monitor acusa a pendência "cancelada só no add-on").</item>
/// <item>Os pedidos (<see cref="SapDocumentRequestLog"/>) gravam em escopo próprio: sobrevivem a qualquer falha daqui.</item>
/// </list>
/// </remarks>
public class SapSalesInvoiceCancelService(
    IUnitOfWork db,
    ITaxPlusApiClient api,
    TaxPlusSalesInvoiceLocator locator,
    ISapServiceLayerClient sap,
    SapServiceLayerOptions serviceLayerOptions,
    SapErpDbContext sapDb,
    SapDocumentRequestLog log,
    SalesInvoicesCancelService cancel,
    NfeNumberReservationService emissionLock,
    TimeProvider clock,
    ILogger<SapSalesInvoiceCancelService> logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    IFiscalDocumentLiveCheck? liveCheck = null) : ISalesInvoiceNfeCanceller
{
    public const string RequestedReason = SalesInvoiceNfeLock.SiagroCancellationRequestedReason;
    public const string SapPendingReason = SalesInvoiceNfeLock.SiagroCancellationSapPendingReason;
    public const string NotReceivedMessage = "O pedido de cancelamento não chegou ao TaxPlus. Tente novamente.";

    /// <summary>Prazo do pedido de cancelamento pendente no TaxPlus; vencido, o pedido é encerrado (I1).</summary>
    public const int PendingRequestTimeoutMinutes = 60;

    public const string TimeoutMessage =
        "O TaxPlus não concluiu o cancelamento da NF-e. Confira a nota no SAP e tente novamente.";

    /// <summary>
    /// Marca no <c>LastError</c> do <c>CancelNfe</c> ainda pendente: o envio do pedido falhou de forma transitória (sem
    /// resposta). Só com ela a situação 4 sem histórico novo quer dizer "o pedido não chegou" (M2). Pedido pendente não
    /// aparece na faixa de erro do documento.
    /// </summary>
    public const string SendUnconfirmedMarker = "[sem resposta ao envio] O TaxPlus não respondeu ao pedido de cancelamento.";

    /// <summary>Trava do documento tomada por outra operação (Transmitir, Cancelar, Atualizar situação, rotina).</summary>
    public const string BusyMessage = "Já existe uma operação em andamento para este documento. Tente novamente em instantes.";
    public const string SapRefusedPrefix = "A NF-e foi cancelada na SEFAZ, mas o SAP recusou cancelar a nota: ";

    /// <summary>A Service Layer não pôde ser usada (login, configuração, conectividade): nada foi recusado pelo SAP.</summary>
    public const string SapUnavailablePrefix = "A NF-e foi cancelada na SEFAZ, mas não foi possível cancelar a nota no SAP agora: ";
    public const int JustificationMinLength = 15, JustificationMaxLength = 255;

    /// <summary>Último retorno do documento cancelado por este caminho.</summary>
    public const string CancelledReason = "Cancelada";

    public const string JustificationLengthMessage = "A justificativa deve ter entre 15 e 255 caracteres.";

    public const string NotIssuedMessage =
        "Só o documento emitido pelo Siagro, com a nota já criada no SAP, é cancelado pelo TaxPlus.";

    public const string OnlyAuthorizedMessage = "Só NF-e autorizada pode ser cancelada.";

    /// <summary>Devolução com a nota do cliente (informada, ou esboço externo "X"): não há NF-e nossa a cancelar (§7.5).</summary>
    public const string CustomerNoteMessage =
        "Esta devolução tem a nota emitida pelo cliente: cancele a nota de crédito no SAP e o Siagro acompanha.";

    /// <summary>
    /// Devolução com a nota pendente: não tem nota de crédito a cancelar; sai pelo "Cancelar" comum (reabertura da recusa,
    /// Task 5). A tela já a manda para lá; isto é a rede de segurança.
    /// </summary>
    public const string PendingReturnMessage =
        "Esta devolução está com a nota pendente: o Cancelar do documento a cancela sem passar pelo TaxPlus.";

    /// <summary>
    /// NF-e própria da devolução rejeitada com a nota de crédito viva no SAP (revisão final B-M1): o "Cancelar" do documento
    /// recusa documento com nota no SAP; quem desfaz é o cancelamento da nota de crédito no SAP, que a sincronização acompanha.
    /// </summary>
    public const string RejectedReturnWithCreditMemoMessage =
        "A NF-e própria desta devolução foi rejeitada e a nota de crédito existe no SAP: cancele a nota de crédito no SAP " +
        "e o Siagro acompanha.";

    /// <summary>Devolução marcada que não está Confirmada: a máquina só cancela a nota de crédito da devolução confirmada.</summary>
    public const string UnconfirmedReturnMessage = "Só a devolução confirmada tem a nota de crédito cancelada pelo Siagro.";

    public const string NotAuthorizedInTaxPlusMessage =
        "A NF-e deste documento não está autorizada no TaxPlus: use Atualizar situação antes de cancelar.";

    public const string RejectedPrefix = "O cancelamento da NF-e foi rejeitado: ";

    public const string RejectedWithoutReasonMessage = "O TaxPlus não informou o motivo da rejeição do cancelamento.";

    public const string SapUnknownMessage =
        "A NF-e foi cancelada na SEFAZ, mas o SAP não confirmou o cancelamento da nota. Use Atualizar situação.";

    public const string DocumentRefusedPrefix =
        "A NF-e e a nota do SAP foram canceladas, mas o documento não pôde ser cancelado: ";

    private SapNfeCancellationCore<SalesInvoice>? _core;

    /// <summary>A máquina do cancelamento (<see cref="SapNfeCancellationCore{TDocument}"/>) com o alvo do documento de saída.</summary>
    private SapNfeCancellationCore<SalesInvoice> Core => _core ??= new SapNfeCancellationCore<SalesInvoice>(db, api, locator,
        sap, serviceLayerOptions, sapDb, log, emissionLock, clock, logger, delay ?? Task.Delay,
        new SalesInvoiceSapNfeCancellationTarget(db, cancel, logger));

    /// <summary>
    /// Há cancelamento pedido pelo Siagro em aberto? Último <c>CancelNfe</c> pendente, ou bem-sucedido com o documento
    /// ainda vivo (Pendente/Confirmado): a NF-e já foi cancelada e falta a nota do SAP.
    /// </summary>
    public static bool IsRequestOpen(SapRequestStatus? lastCancelNfeStatus, InvoiceStatus? invoiceStatus) =>
        lastCancelNfeStatus == SapRequestStatus.Pending
        || (lastCancelNfeStatus == SapRequestStatus.Succeeded
            && invoiceStatus is InvoiceStatus.Pending or InvoiceStatus.Confirmed);

    public async Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName)
    {
        // GAC-1226 §8: a nota é conferida no SAP e no add-on ANTES da trava do documento — a nota já cancelada no SAP tem
        // o cancelamento aplicado pela sincronização, que toma essa mesma trava, e o usuário recebe o aviso dela. A nota
        // segurada pela outra nota viva do esboço não recusa aqui (sem heldRefusal): o "Cancelar" segue como antes. O pedido
        // do Siagro em aberto também não (skipOpenCancellations): o cancelamento interrompido depois de o SAP cancelar a
        // nota é retomado e concluído por aqui.
        if (liveCheck is not null && await SapNoteCancellation.IsCoverageOnAsync(db.Context))
            await liveCheck.EnsureAsync([key], recentOnly: false, skipOpenCancellations: true);

        return await Core.CancelAsync(key, justification, userName, EnsureCancellableAsync);
    }

    /// <summary>
    /// Continua o cancelamento pedido pelo Siagro ("Atualizar situação"). true = havia pedido em aberto.
    /// Recusa (<see cref="DefaultException"/> com <see cref="BusyMessage"/>) com a trava do documento tomada por outra operação.
    /// </summary>
    /// <param name="callSap">false = só o passo do TaxPlus (a Service Layer não está disponível para quem chama).</param>
    public async Task<bool> ContinueAsync(Guid key, CancellationToken ct = default, bool callSap = true) =>
        (await ContinueInRoundAsync(key, callSap, ct)).HadOpenRequest;

    /// <summary>
    /// Continuação da rotina: o passo do TaxPlus sempre; o do SAP só com <paramref name="callSap"/>. O desfecho diz se a
    /// Service Layer ficou indisponível (a rodada para de chamá-la). Recusa com <see cref="BusyMessage"/> como
    /// <see cref="ContinueAsync"/>.
    /// </summary>
    public Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct = default) =>
        Core.ContinueInRoundAsync(key, callSap, ct);

    /// <summary>
    /// Há pedido em aberto para o documento? Leitura sem a trava: o "Atualizar situação" só a toma quando há o que
    /// continuar (sem pedido, segue como antes, mesmo com o Transmitir em andamento).
    /// </summary>
    public async Task<bool> HasOpenRequestAsync(Guid key, CancellationToken ct = default)
    {
        var document = await db.Context.SalesInvoices.AsNoTracking().Where(x => x.Key == key && x.SapDocEntry != null)
            .Select(x => new { x.InvoiceStatus, x.InvoiceType, x.IsNfeReturn }).FirstOrDefaultAsync(ct);
        if (document?.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
            return false;

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, TypeOf(document.InvoiceType, document.IsNfeReturn));
        return IsRequestOpen(last?.Status, document.InvoiceStatus);
    }

    /// <summary>Documentos vivos com pedido em aberto (<see cref="IsRequestOpen"/>), para a rotina.</summary>
    public virtual async Task<IReadOnlyList<Guid>> FindOpenRequestsAsync(CancellationToken ct = default)
    {
        var rows = await (
                from request in db.Context.SapDocumentRequests.AsNoTracking()
                join invoice in db.Context.SalesInvoices.AsNoTracking() on request.DocumentKey equals invoice.Key
                where request.Operation == SapRequestOperation.CancelNfe
                      && invoice.SapDocEntry != null && invoice.SapDraftEntry != null
                      && (invoice.InvoiceStatus == InvoiceStatus.Pending || invoice.InvoiceStatus == InvoiceStatus.Confirmed)
                select new
                {
                    request.DocumentKey, request.DocumentType, request.Status, request.CreatedAt, invoice.InvoiceStatus,
                    invoice.InvoiceType, invoice.IsNfeReturn,
                })
            .ToListAsync(ct);

        // Só os pedidos do tipo do documento (nota de saída, ou nota de crédito da devolução), como nas demais consultas
        // do registro de pedidos.
        return rows.Where(r => r.DocumentType == TypeOf(r.InvoiceType, r.IsNfeReturn))
            .GroupBy(r => r.DocumentKey)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .Where(r => IsRequestOpen(r.Status, r.InvoiceStatus))
            .Select(r => r.DocumentKey)
            .ToList();
    }

    /// <summary>
    /// Motivo da rejeição do evento de cancelamento: o texto da linha mais nova do histórico que não seja nota de arquivo
    /// salvo. Caso nunca visto de verdade (spec §7): isolado aqui para ajustar quando aparecer.
    /// </summary>
    public static string RejectedCancellationReason(TaxPlusDocument document)
    {
        var text = document.History.FirstOrDefault(h => h.StatusId != TaxPlusStatus.FileSavedHistory)?.Text?.Trim();
        return string.IsNullOrEmpty(text) ? RejectedWithoutReasonMessage : text;
    }

    private static SapRequestDocumentType TypeOf(SalesInvoiceType invoiceType, bool isNfeReturn) =>
        SapDocumentRequestLog.TypeOf(SapDocumentRequestLog.DocumentKindOf(invoiceType, isNfeReturn));

    /// <summary>
    /// Devolução (GAC-1226 §7.5): só a NF-e própria autorizada da devolução confirmada passa por aqui. Nota do cliente
    /// (informada, ou esboço externo "X" ainda sem a nota gravada) e nota pendente recusam antes de qualquer chamada ao
    /// TaxPlus ou ao SAP — e antes da justificativa, que a nota do cliente nem pede.
    /// </summary>
    private async Task EnsureOwnReturnNoteAsync(SalesInvoice invoice)
    {
        if (invoice.TaxDocumentIssuedByThirdParty)
            throw new DefaultException(CustomerNoteMessage);
        if (invoice.SapDraftEntry is { } draft
            && SapDocumentRequestLog.IsExternalReference(
                await log.FindDraftReferenceAsync(invoice.Key, draft, SapRequestDocumentType.SalesReturn)))
            throw new DefaultException(CustomerNoteMessage);
        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(UnconfirmedReturnMessage);
        if (SalesReturnTaxDocument.IsPending(invoice))
            throw new DefaultException(invoice.SapDocEntry is null ? PendingReturnMessage : RejectedReturnWithCreditMemoMessage);
    }

    /// <summary>
    /// Recusas próprias do documento de saída no "Cancelar", na ordem de sempre: a devolução que não é nossa (antes da
    /// justificativa) e o documento sem esboço ou sem nota no SAP.
    /// </summary>
    private async Task EnsureCancellableAsync(SalesInvoice invoice)
    {
        if (SapDocumentRequestLog.DocumentKindOf(invoice) == SapMarketingDocument.CreditMemo)
            await EnsureOwnReturnNoteAsync(invoice);
        if (invoice.SapDraftEntry is null || invoice.SapDocEntry is null)
            throw new DefaultException(NotIssuedMessage);
    }
}
