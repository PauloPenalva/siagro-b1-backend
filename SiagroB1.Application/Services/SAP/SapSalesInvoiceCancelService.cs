using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
/// devolve os saldos de carga e contrato). Nada é cancelado no SAP antes de a SEFAZ confirmar.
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
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ISalesInvoiceNfeCanceller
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

    private const int QueryAttempts = 5;
    private static readonly TimeSpan QueryInterval = TimeSpan.FromSeconds(2);

    private const int ProtocolMaxLength = 20;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    private enum Step
    {
        Waiting, Rejected, NotReceived, TimedOut, SapRefused, SapUnknown, SapUnavailable, SapSkipped, DocumentRefused,
        Cancelled,
    }

    /// <param name="TransientApiFailure">A consulta ao TaxPlus falhou de forma transitória (a espera da ação para).</param>
    /// <param name="StopsServiceLayer">A Service Layer não pode ser usada: a rodada não a chama mais.</param>
    private sealed record Progress(Step Step, string? Message = null, bool TransientApiFailure = false,
        bool StopsServiceLayer = false);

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
        // Antes de ler o documento: o segundo clique leria o pedido ainda não aberto.
        await using var _ = await AcquireDocumentLockAsync(key);

        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");

        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento já está cancelado.");
        if (KindOf(invoice) == SapMarketingDocument.CreditMemo)
            await EnsureOwnReturnNoteAsync(invoice);
        if (invoice.SapDraftEntry is null || invoice.SapDocEntry is null)
            throw new DefaultException(NotIssuedMessage);
        if (invoice.NfeStatus != NfeStatus.Authorized)
            throw new DefaultException(OnlyAuthorizedMessage);

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, TypeOf(invoice));
        var requestedNow = false;
        if (!IsRequestOpen(last?.Status, invoice.InvoiceStatus))
        {
            // Só o pedido novo usa a justificativa: continuar um pedido em aberto não a exige.
            var reason = (justification ?? string.Empty).Trim();
            if (reason.Length is < JustificationMinLength or > JustificationMaxLength)
                throw new DefaultException(JustificationLengthMessage);

            await RequestAsync(invoice, reason, userName);
            requestedNow = true;
        }

        // A SEFAZ responde em segundos: a ação acompanha um pouco; o resto fica com a rotina e o "Atualizar situação".
        // TaxPlus sem resposta: a ação não espera mais (M3); o pedido segue em aberto.
        Progress? progress = null;
        for (var attempt = 0; attempt < QueryAttempts; attempt++)
        {
            if (attempt > 0 || requestedNow)
                await _delay(QueryInterval, CancellationToken.None);

            progress = await ContinueCoreAsync(key, userName, interactive: true, callSap: true, CancellationToken.None);
            if (progress?.Step != Step.Waiting || progress.TransientApiFailure)
                break;
        }

        return await OutcomeAsync(key, progress);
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
    public async Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct = default)
    {
        await using var _ = await AcquireDocumentLockAsync(key);
        var progress = await ContinueCoreAsync(key, SapInvoiceSyncService.SyncUser, interactive: false, callSap, ct);
        return new SiagroCancellationContinuation(progress is not null, progress?.StopsServiceLayer == true);
    }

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

    /// <summary>
    /// Abre o pedido e o envia ao TaxPlus. Recusa do TaxPlus desfaz o estado e lança a mensagem do add-on. Falha
    /// transitória (sem resposta) deixa o pedido em aberto, com <see cref="SendUnconfirmedMarker"/>: ele pode ter chegado,
    /// e a consulta decide.
    /// </summary>
    private async Task RequestAsync(SalesInvoice invoice, string reason, string userName)
    {
        // Sem poder gravar no SAP, a NF-e cancelada deixaria a nota viva sem saída (I2): nada é pedido ao TaxPlus.
        if (serviceLayerOptions.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // Ensaio das regras de negócio do cancelamento: o que recusaria o documento recusa ANTES da SEFAZ.
        try
        {
            await cancel.EnsureCanCancelAsync(invoice.Key, sapIssuedCancellation: true);
        }
        catch (Exception e) when (e is ApplicationException or BusinessException)
        {
            throw new DefaultException(e.Message);
        }

        (string BatchId, TaxPlusDocument Document)? resolved;
        try
        {
            resolved = await LocateAsync(invoice, CancellationToken.None);
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }

        if (resolved is not { } found)
            throw new DefaultException(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage);
        if (found.Document.StatusId != TaxPlusStatus.Authorized)
            throw new DefaultException(NotAuthorizedInTaxPlusMessage);

        var previousStatusReason = invoice.NfeStatusReason;
        var previousCancellationReason = invoice.NfeCancellationReason;

        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelNfe,
            SapDocumentRequestLog.NewReference(), userName, TypeOf(invoice));

        invoice.NfeCancellationReason = reason;
        invoice.NfeStatusReason = RequestedReason;
        Touch(invoice, userName);
        await db.SaveChangesAsync();

        try
        {
            await api.RequestCancellationAsync(found.BatchId, reason);
        }
        catch (TaxPlusApiException ex) when (ex.Transient)
        {
            logger.LogWarning(ex,
                "TaxPlus sem resposta ao pedido de cancelamento do documento {Key}: o pedido fica em aberto e a consulta decide.",
                invoice.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Pending, error: SendUnconfirmedMarker);
        }
        catch (TaxPlusApiException ex)
        {
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: ex.Message);
            invoice.NfeStatusReason = previousStatusReason;
            invoice.NfeCancellationReason = previousCancellationReason;
            Touch(invoice, userName);
            await db.SaveChangesAsync();
            throw new DefaultException(ex.Message);
        }
    }

    /// <summary>Um passo com a consulta mais recente; nulo = sem pedido em aberto.</summary>
    /// <param name="interactive">Ação do usuário ("Cancelar"): pode abrir linha nova de <c>CancelInvoice</c>.</param>
    /// <param name="callSap">false = o passo que chama a Service Layer fica de fora (rodada sem ela).</param>
    private async Task<Progress?> ContinueCoreAsync(Guid key, string userName, bool interactive, bool callSap,
        CancellationToken ct)
    {
        // Sempre do banco: a instância rastreada de uma volta anterior da espera não enxerga o que outro caminho gravou
        // (ex.: o documento já cancelado) — nesse caso, nada a fazer.
        db.Context.ChangeTracker.Clear();
        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (invoice?.SapDocEntry is not { } docEntry
            || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
            return null;

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, TypeOf(invoice));
        if (!IsRequestOpen(last?.Status, invoice.InvoiceStatus))
            return null;

        // Bem-sucedido = a NF-e já foi cancelada: falta só a nota do SAP, sem consultar nem pedir de novo.
        if (last!.Status == SapRequestStatus.Pending
            && await FollowNfeCancellationAsync(invoice, docEntry, last, userName, ct) is { } stopped)
            return stopped;

        return await CancelSapInvoiceAsync(invoice, docEntry, last.CreatedAt, userName, interactive, callSap, ct);
    }

    /// <summary>
    /// Acompanha o pedido pendente pela consulta do TaxPlus. Nulo = NF-e cancelada (pedido fechado como bem-sucedido;
    /// segue para a nota do SAP); senão, o desfecho do passo (espera, rejeição, não chegou, prazo vencido).
    /// </summary>
    private async Task<Progress?> FollowNfeCancellationAsync(SalesInvoice invoice, int docEntry, SapDocumentRequest last,
        string userName, CancellationToken ct)
    {
        TaxPlusDocument? document = null;
        var transientFailure = false;
        try
        {
            document = (await LocateAsync(invoice, ct))?.Document;
            if (document is null)
                logger.LogWarning("TaxPlus: nota do documento {Key} não localizada ao acompanhar o cancelamento.", invoice.Key);
        }
        catch (TaxPlusApiException ex)
        {
            logger.LogWarning(ex, "TaxPlus: consulta do cancelamento do documento {Key} falhou (transitória: {Transient}).",
                invoice.Key, ex.Transient);
            transientFailure = ex.Transient;
        }

        if (document is not null)
        {
            var status = document.StatusId;
            if (TaxPlusStatus.IsCancelled(status))
            {
                RecordCancellationProtocol(invoice, document);
                await CloseNfeCancelledAsync(invoice, last.Key, userName);
                return null;
            }

            // Voltou a autorizada, ou ficou rejeitada, com histórico posterior ao pedido: o evento foi rejeitado.
            if ((status == TaxPlusStatus.Authorized || TaxPlusStatus.IsRejected(status))
                && IsNewerThan(document, last.CreatedAt))
                return await RejectAsync(invoice, last.Key, document, userName);

            // Situação 4 sem histórico novo só é "não chegou" quando o envio ficou sem resposta (M2); com o POST aceito,
            // segue aguardando (o prazo dá a saída).
            if (status == TaxPlusStatus.Authorized && last.LastError == SendUnconfirmedMarker)
                return await NotReceivedAsync(invoice, last.Key, document, userName);

            if (status != TaxPlusStatus.CancellationRequested && status != TaxPlusStatus.Authorized
                                                               && !TaxPlusStatus.IsRejected(status))
                logger.LogWarning("TaxPlus: situação {Status} inesperada no cancelamento do documento {Key}; segue aguardando.",
                    status, invoice.Key);
        }

        // O passo não avançou. Nota já cancelada no SAP (à mão, ou pelo add-on depois de homologar): a NF-e também está.
        if (await IsCancelledInSapAsync(invoice, docEntry, ct))
        {
            logger.LogWarning(
                "Nota {DocEntry} do documento {Key} cancelada no SAP com o pedido de cancelamento ainda em aberto no TaxPlus: segue para o documento.",
                docEntry, invoice.Key);
            await CloseNfeCancelledAsync(invoice, last.Key, userName);
            return null;
        }

        if (clock.GetLocalNow().DateTime - last.CreatedAt > TimeSpan.FromMinutes(PendingRequestTimeoutMinutes))
            return await TimeOutAsync(invoice, last.Key, document, userName);

        return new Progress(Step.Waiting, TransientApiFailure: transientFailure);
    }

    private static void RecordCancellationProtocol(SalesInvoice invoice, TaxPlusDocument document)
    {
        var cancellation = document.History.FirstOrDefault(h =>
            TaxPlusStatus.IsCancelled(h.StatusId) && !string.IsNullOrWhiteSpace(h.Protocol));
        if (cancellation is null)
            return;

        var protocol = cancellation.Protocol!.Trim();
        invoice.NfeCancellationProtocol = protocol.Length <= ProtocolMaxLength ? protocol : protocol[..ProtocolMaxLength];
        invoice.NfeCancelledAt = cancellation.ReturnedAt ?? cancellation.AddedAt;
    }

    /// <summary>NF-e cancelada: o retorno passa a dizer que falta a nota do SAP (e continua travando o documento).</summary>
    private async Task CloseNfeCancelledAsync(SalesInvoice invoice, Guid requestKey, string userName)
    {
        invoice.NfeStatusReason = SapPendingReason;
        Touch(invoice, userName);
        await db.SaveChangesAsync();

        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded);
    }

    /// <summary>
    /// <c>OINV.CANCELED = 'Y'</c> da nota do documento, na base da própria empresa, com a filial conferida (como na
    /// rodada). Banco do SAP fora do ar: "não se sabe" = não cancelada.
    /// </summary>
    private async Task<bool> IsCancelledInSapAsync(SalesInvoice invoice, int docEntry, CancellationToken ct)
    {
        try
        {
            // A nota de crédito da devolução é lida no ORIN, nunca no OINV (DocEntry de sequências próprias).
            var row = KindOf(invoice) == SapMarketingDocument.CreditMemo
                ? await sapDb.SapCreditMemos.AsNoTracking().Where(i => i.DocEntry == docEntry)
                    .Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct)
                : await sapDb.SapInvoices.AsNoTracking().Where(i => i.DocEntry == docEntry)
                    .Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct);
            return row is { Canceled: "Y" }
                   && string.Equals(row.BPLId?.ToString(), invoice.BranchCode?.Trim(), StringComparison.Ordinal);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Situação da nota {DocEntry} do documento {Key} não lida no SAP.", docEntry, invoice.Key);
            return false;
        }
    }

    /// <summary>
    /// Situação 4 ou 5/12/25 depois do pedido só é rejeição do evento se o histórico tem linha (fora as de arquivo salvo)
    /// mais nova que o pedido.
    /// </summary>
    private static bool IsNewerThan(TaxPlusDocument document, DateTime requestedAt) =>
        document.History.FirstOrDefault(h => h.StatusId != TaxPlusStatus.FileSavedHistory)?.AddedAt > requestedAt;

    /// <summary>
    /// O pedido não chegou ao TaxPlus: fecha como recusado e devolve ao documento o retorno da autorização (o do TaxPlus;
    /// sem ele, o texto padrão da autorização). Nada é cancelado no SAP.
    /// </summary>
    private async Task<Progress> NotReceivedAsync(SalesInvoice invoice, Guid requestKey, TaxPlusDocument document,
        string userName)
    {
        await RestoreAuthorizationAsync(invoice, requestKey, NotReceivedMessage, document, userName);
        return new Progress(Step.NotReceived);
    }

    /// <summary>
    /// Prazo vencido sem a NF-e cancelada (nem a nota no SAP): fecha como recusado e destrava o documento, como no "não
    /// chegou". Se a NF-e for cancelada depois, o monitor acusa a pendência "cancelada só no add-on".
    /// </summary>
    private async Task<Progress> TimeOutAsync(SalesInvoice invoice, Guid requestKey, TaxPlusDocument? document,
        string userName)
    {
        logger.LogWarning("Cancelamento da NF-e do documento {Key} pendente há mais de {Minutes} minutos no TaxPlus: encerrado.",
            invoice.Key, PendingRequestTimeoutMinutes);
        await RestoreAuthorizationAsync(invoice, requestKey, TimeoutMessage,
            document?.StatusId == TaxPlusStatus.Authorized ? document : null, userName);
        return new Progress(Step.TimedOut);
    }

    /// <summary>Fecha o pedido como recusado e devolve o retorno da autorização; a justificativa sai (destrava).</summary>
    private async Task RestoreAuthorizationAsync(SalesInvoice invoice, Guid requestKey, string error,
        TaxPlusDocument? authorizedDocument, string userName)
    {
        await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: error);
        var reason = authorizedDocument is null ? null : TaxPlusApiFiscalDocumentSource.Map(authorizedDocument).StatusReason;
        invoice.NfeStatusReason = NfeStatusText.Truncate(reason ?? SapInvoiceSyncService.AuthorizedReason);
        invoice.NfeCancellationReason = null;
        Touch(invoice, userName);
        await db.SaveChangesAsync();
    }

    /// <summary>Evento de cancelamento rejeitado (documento de volta à situação 4 ou rejeitado): nada é cancelado no SAP.</summary>
    private async Task<Progress> RejectAsync(SalesInvoice invoice, Guid requestKey, TaxPlusDocument document, string userName)
    {
        var text = RejectedCancellationReason(document);
        await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: text);
        invoice.NfeStatusReason = NfeStatusText.Truncate(text);
        invoice.NfeCancellationReason = null;
        Touch(invoice, userName);
        await db.SaveChangesAsync();
        return new Progress(Step.Rejected, text);
    }

    /// <summary>
    /// NF-e cancelada na SEFAZ: cancela a nota no SAP. Nota já cancelada no SAP (<c>OINV.CANCELED = 'Y'</c>) não chama a
    /// Service Layer. O cliente da Service Layer também devolve normalmente para a nota já cancelada (-5002 conferido).
    /// </summary>
    /// <param name="cycleStartedAt">Criação do <c>CancelNfe</c> em aberto: só as linhas de <c>CancelInvoice</c> deste
    /// pedido contam.</param>
    private async Task<Progress> CancelSapInvoiceAsync(SalesInvoice invoice, int docEntry, DateTime cycleStartedAt,
        string userName, bool interactive, bool callSap, CancellationToken ct)
    {
        var previous = await log.LastAsync(invoice.Key, SapRequestOperation.CancelInvoice, TypeOf(invoice));
        if (previous is not null && previous.CreatedAt < cycleStartedAt)
            previous = null;

        // Nota já cancelada no SAP por este pedido (o documento é que foi recusado), ou fora do Siagro: não chama o SAP.
        if (previous?.Status == SapRequestStatus.Succeeded || await IsCancelledInSapAsync(invoice, docEntry, ct))
            return await CancelDocumentAsync(invoice, userName, ct);

        // Rodada sem a Service Layer (não registrada, guarda fechada ou fora do ar): fica para a próxima.
        if (!callSap)
            return new Progress(Step.SapSkipped);

        if (serviceLayerOptions.WriteBlockReason is { } blocked)
        {
            logger.LogWarning("Cancelamento da nota {DocEntry} do documento {Key} adiado: {Reason}", docEntry, invoice.Key,
                blocked);
            return new Progress(Step.SapUnavailable, blocked, StopsServiceLayer: true);
        }

        // A rotina reaproveita a linha recusada ou incerta (uma linha por pedido, não uma por rodada); o usuário abre
        // linha nova.
        Guid requestKey;
        if (previous?.Status is SapRequestStatus.Failed or SapRequestStatus.Unknown && !interactive)
        {
            requestKey = previous.Key;
            await log.CloseAsync(requestKey, SapRequestStatus.Pending);
        }
        else
            requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelInvoice,
                SapDocumentRequestLog.NewReference(), userName, TypeOf(invoice));

        try
        {
            // Invoices(n)/Cancel na venda, CreditNotes(n)/Cancel na devolução.
            await sap.CancelDocumentAsync(KindOf(invoice), docEntry, ct);
        }
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "SAP não confirmou o cancelamento da nota {DocEntry} do documento {Key}.", docEntry,
                invoice.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Unknown, docEntry: docEntry, error: e.Message);
            return new Progress(Step.SapUnknown, StopsServiceLayer: true);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && SapServiceLayerError.StopsTheRound(e))
        {
            // Login recusado, não configurada, sem resposta: o SAP não avaliou o pedido — não é recusa da nota, e a
            // rodada não chama mais a Service Layer (login repetido pode bloquear o usuário do SAP).
            logger.LogWarning(e, "Service Layer indisponível ao cancelar a nota {DocEntry} do documento {Key}.", docEntry,
                invoice.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            return new Progress(Step.SapUnavailable, e.Message, StopsServiceLayer: true);
        }
        catch (DefaultException e)
        {
            // Período fechado, pagamento vinculado...: a NF-e já está cancelada; o pedido continua em aberto e a
            // próxima tentativa (Cancelar ou rotina) tenta só a nota.
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            SapInvoicePendencies.TrySet(invoice, SapRefusedPrefix + e.Message, logger);
            await db.SaveChangesAsync();
            return new Progress(Step.SapRefused, e.Message);
        }

        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, docEntry: docEntry);
        return await CancelDocumentAsync(invoice, userName, ct);
    }

    /// <summary>
    /// Nota cancelada no SAP: o mesmo efeito de <c>SapInvoiceSyncService.FollowIssuedCancellationAsync</c> — NF-e
    /// cancelada e cancelamento pós-NF-e no mesmo SaveChanges —, com a justificativa do usuário mantida. Recusa de regra
    /// de negócio não grava nada e vira pendência (a rotina tenta de novo).
    /// </summary>
    private async Task<Progress> CancelDocumentAsync(SalesInvoice invoice, string userName, CancellationToken ct)
    {
        invoice.NfeStatus = NfeStatus.Cancelled;
        invoice.NfeCancelledAt ??= clock.GetLocalNow().DateTime;
        invoice.NfeCancellationReason ??= SapInvoiceSyncService.CancelledInSapReason;
        invoice.NfeStatusReason = CancelledReason;

        try
        {
            // Mesmo contexto: o cancelamento lê a entidade rastreada, já com o NfeStatus novo.
            await cancel.CancelAfterNfeAsync(invoice.Key, userName);
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            logger.LogWarning(e, "Nota do documento {Key} cancelada no SAP, mas o documento foi recusado.", invoice.Key);

            // O rollback não desfaz o rastreador: descarta tudo e grava só a pendência, relendo o documento.
            db.Context.ChangeTracker.Clear();
            var reloaded = await db.Context.SalesInvoices.FirstAsync(x => x.Key == invoice.Key, ct);
            SapInvoicePendencies.TrySet(reloaded, e.Message, logger);
            await db.SaveChangesAsync();
            return new Progress(Step.DocumentRefused, e.Message);
        }

        return new Progress(Step.Cancelled);
    }

    /// <summary>
    /// Desfecho para a tela. Cancelado: o documento. Aguardando a SEFAZ: o documento continua Autorizado, mas o desfecho
    /// vai como "em processamento" com <see cref="RequestedReason"/>, para a tela mostrar a espera em vez de "NF-e
    /// autorizada". Os demais casos (já gravados) são mensagem de erro.
    /// </summary>
    private async Task<NfeIssueOutcomeDto> OutcomeAsync(Guid key, Progress? progress)
    {
        switch (progress?.Step)
        {
            case Step.Rejected:
                throw new DefaultException(RejectedPrefix + progress.Message);
            case Step.NotReceived:
                throw new DefaultException(NotReceivedMessage);
            case Step.TimedOut:
                throw new DefaultException(TimeoutMessage);
            case Step.SapRefused:
                throw new DefaultException(SapRefusedPrefix + progress.Message);
            case Step.SapUnknown:
                throw new DefaultException(SapUnknownMessage);
            case Step.SapUnavailable:
                throw new DefaultException(SapUnavailablePrefix + progress.Message);
            case Step.DocumentRefused:
                throw new DefaultException(DocumentRefusedPrefix + progress.Message);
        }

        db.Context.ChangeTracker.Clear();
        var current = await db.Context.SalesInvoices.AsNoTracking().FirstAsync(x => x.Key == key);
        var outcome = NfeIssueOutcomeDto.From(current);
        if (progress?.Step == Step.Waiting)
        {
            outcome.NfeStatus = NfeStatus.Processing;
            outcome.Reason = RequestedReason;
        }

        return outcome;
    }

    /// <summary>Trava de emissão do documento, sem espera; ocupada → <see cref="DefaultException"/> com <see cref="BusyMessage"/>.</summary>
    private async Task<IAsyncDisposable> AcquireDocumentLockAsync(Guid key)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            throw new DefaultException(BusyMessage);
        }
    }

    /// <summary>Lote da nota no TaxPlus: tipo 13 na venda, 14 (nota de crédito, dados do ORIN) na devolução.</summary>
    private Task<(string BatchId, TaxPlusDocument Document)?> LocateAsync(SalesInvoice invoice, CancellationToken ct) =>
        locator.LocateAsync(invoice.SapDocEntry!.Value, invoice.BranchCode, invoice.ChaveNFe, KindOf(invoice), ct);

    /// <summary>Documento do SAP do documento: decidido só pelo helper compartilhado (esboço, Transmitir, sincronização).</summary>
    private static SapMarketingDocument KindOf(SalesInvoice invoice) => SapDocumentRequestLog.DocumentKindOf(invoice);

    /// <summary>Tipo dos pedidos do documento no registro (<see cref="SapRequestDocumentType.SalesReturn"/> na devolução).</summary>
    private static SapRequestDocumentType TypeOf(SalesInvoice invoice) => SapDocumentRequestLog.TypeOf(KindOf(invoice));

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

    private static void Touch(SalesInvoice invoice, string userName)
    {
        invoice.UpdatedBy = userName;
        invoice.UpdatedAt = DateTime.Now;
    }
}
