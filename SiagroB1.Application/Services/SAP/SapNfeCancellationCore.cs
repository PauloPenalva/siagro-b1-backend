using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using Texts = SiagroB1.Application.Services.SAP.SapSalesInvoiceCancelService;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Máquina do cancelamento da NF-e emitida pelo SAP com a API do TaxPlus (GAC-1226, spec §5.7), independente do documento
/// do Siagro: pedido <c>CancelNfe</c> → espera na SEFAZ → <c>CancelDocumentAsync</c> no SAP → cancelamento pós-NF-e. O que
/// muda por documento vem do <see cref="ISapNfeCancellationTarget{TDocument}"/>. Textos, prazos e regras são os de
/// <see cref="SapSalesInvoiceCancelService"/> (as saídas da espera I1, M2, M3 foram conferidas no SAP real).
/// </summary>
internal sealed class SapNfeCancellationCore<TDocument>(
    IUnitOfWork db,
    ITaxPlusApiClient api,
    TaxPlusSalesInvoiceLocator locator,
    ISapServiceLayerClient sap,
    SapServiceLayerOptions serviceLayerOptions,
    SapErpDbContext sapDb,
    SapDocumentRequestLog log,
    NfeNumberReservationService emissionLock,
    TimeProvider clock,
    ILogger logger,
    Func<TimeSpan, CancellationToken, Task> delay,
    ISapNfeCancellationTarget<TDocument> target) where TDocument : class, INfeDocument
{
    private const int QueryAttempts = 5;
    private static readonly TimeSpan QueryInterval = TimeSpan.FromSeconds(2);

    private const int ProtocolMaxLength = 20;

    private enum Step
    {
        Waiting, Rejected, NotReceived, TimedOut, SapRefused, SapUnknown, SapUnavailable, SapSkipped, DocumentRefused,
        Cancelled,
    }

    /// <param name="TransientApiFailure">A consulta ao TaxPlus falhou de forma transitória (a espera da ação para).</param>
    /// <param name="StopsServiceLayer">A Service Layer não pode ser usada: a rodada não a chama mais.</param>
    private sealed record Progress(Step Step, string? Message = null, bool TransientApiFailure = false,
        bool StopsServiceLayer = false);

    /// <summary>"Cancelar" do documento.</summary>
    /// <param name="ensureCancellable">Recusas próprias do documento, depois de "já cancelado" e antes de "não emitido" e
    /// "só autorizada" (ex.: a devolução com a nota do cliente).</param>
    public async Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName,
        Func<TDocument, Task> ensureCancellable)
    {
        // Antes de ler o documento: o segundo clique leria o pedido ainda não aberto.
        await using var _ = await AcquireDocumentLockAsync(key);

        var document = await target.FindAsync(key, CancellationToken.None)
                       ?? throw new NotFoundException(target.NotFoundMessage);

        if (document.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento já está cancelado.");
        await ensureCancellable(document);
        if (target.SapDocEntry(document) is null)
            throw new DefaultException(Texts.NotIssuedMessage);
        if (document.NfeStatus != NfeStatus.Authorized)
            throw new DefaultException(Texts.OnlyAuthorizedMessage);

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, target.TypeOf(document));
        var requestedNow = false;
        if (!Texts.IsRequestOpen(last?.Status, document.InvoiceStatus))
        {
            // Só o pedido novo usa a justificativa: continuar um pedido em aberto não a exige.
            var reason = (justification ?? string.Empty).Trim();
            if (reason.Length is < Texts.JustificationMinLength or > Texts.JustificationMaxLength)
                throw new DefaultException(Texts.JustificationLengthMessage);

            await RequestAsync(document, reason, userName);
            requestedNow = true;
        }

        // A SEFAZ responde em segundos: a ação acompanha um pouco; o resto fica com a rotina e o "Atualizar situação".
        // TaxPlus sem resposta: a ação não espera mais (M3); o pedido segue em aberto.
        Progress? progress = null;
        for (var attempt = 0; attempt < QueryAttempts; attempt++)
        {
            if (attempt > 0 || requestedNow)
                await delay(QueryInterval, CancellationToken.None);

            progress = await ContinueCoreAsync(key, userName, interactive: true, callSap: true, CancellationToken.None);
            if (progress?.Step != Step.Waiting || progress.TransientApiFailure)
                break;
        }

        return await OutcomeAsync(key, progress);
    }

    /// <summary>
    /// Continuação da rotina: o passo do TaxPlus sempre; o do SAP só com <paramref name="callSap"/>. O desfecho diz se a
    /// Service Layer ficou indisponível (a rodada para de chamá-la). Trava tomada → <see cref="DefaultException"/> com
    /// <see cref="SapSalesInvoiceCancelService.BusyMessage"/>.
    /// </summary>
    public async Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct)
    {
        await using var _ = await AcquireDocumentLockAsync(key);
        var progress = await ContinueCoreAsync(key, SapInvoiceSyncService.SyncUser, interactive: false, callSap, ct);
        return new SiagroCancellationContinuation(progress is not null, progress?.StopsServiceLayer == true);
    }

    /// <summary>
    /// Abre o pedido e o envia ao TaxPlus. Recusa do TaxPlus desfaz o estado e lança a mensagem do add-on. Falha
    /// transitória (sem resposta) deixa o pedido em aberto, com <see cref="SapSalesInvoiceCancelService.SendUnconfirmedMarker"/>:
    /// ele pode ter chegado, e a consulta decide.
    /// </summary>
    private async Task RequestAsync(TDocument document, string reason, string userName)
    {
        // Sem poder gravar no SAP, a NF-e cancelada deixaria a nota viva sem saída (I2): nada é pedido ao TaxPlus.
        if (serviceLayerOptions.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // Ensaio das regras de negócio do cancelamento: o que recusaria o documento recusa ANTES da SEFAZ.
        try
        {
            await target.EnsureCanCancelAsync(document.Key);
        }
        catch (Exception e) when (e is ApplicationException or BusinessException)
        {
            throw new DefaultException(e.Message);
        }

        (string BatchId, TaxPlusDocument Document)? resolved;
        try
        {
            resolved = await LocateAsync(document, CancellationToken.None);
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }

        if (resolved is not { } found)
            throw new DefaultException(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage);
        if (found.Document.StatusId != TaxPlusStatus.Authorized)
            throw new DefaultException(Texts.NotAuthorizedInTaxPlusMessage);

        var previousStatusReason = document.NfeStatusReason;
        var previousCancellationReason = document.NfeCancellationReason;

        var requestKey = await log.OpenAsync(document.Key, SapRequestOperation.CancelNfe,
            SapDocumentRequestLog.NewReference(), userName, target.TypeOf(document));

        document.NfeCancellationReason = reason;
        document.NfeStatusReason = Texts.RequestedReason;
        target.Touch(document, userName);
        await db.SaveChangesAsync();

        try
        {
            await api.RequestCancellationAsync(found.BatchId, reason);
        }
        catch (TaxPlusApiException ex) when (ex.Transient)
        {
            logger.LogWarning(ex,
                "TaxPlus sem resposta ao pedido de cancelamento do documento {Key}: o pedido fica em aberto e a consulta decide.",
                document.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Pending, error: Texts.SendUnconfirmedMarker);
        }
        catch (TaxPlusApiException ex)
        {
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: ex.Message);
            document.NfeStatusReason = previousStatusReason;
            document.NfeCancellationReason = previousCancellationReason;
            target.Touch(document, userName);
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
        var document = await target.FindAsync(key, ct);
        if (document is null || target.SapDocEntry(document) is not { } docEntry
                             || document.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
            return null;

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe, target.TypeOf(document));
        if (!Texts.IsRequestOpen(last?.Status, document.InvoiceStatus))
            return null;

        // Bem-sucedido = a NF-e já foi cancelada: falta só a nota do SAP, sem consultar nem pedir de novo.
        if (last!.Status == SapRequestStatus.Pending
            && await FollowNfeCancellationAsync(document, docEntry, last, userName, ct) is { } stopped)
            return stopped;

        return await CancelSapInvoiceAsync(document, docEntry, last.CreatedAt, userName, interactive, callSap, ct);
    }

    /// <summary>
    /// Acompanha o pedido pendente pela consulta do TaxPlus. Nulo = NF-e cancelada (pedido fechado como bem-sucedido;
    /// segue para a nota do SAP); senão, o desfecho do passo (espera, rejeição, não chegou, prazo vencido).
    /// </summary>
    private async Task<Progress?> FollowNfeCancellationAsync(TDocument document, int docEntry, SapDocumentRequest last,
        string userName, CancellationToken ct)
    {
        TaxPlusDocument? taxPlusDocument = null;
        var transientFailure = false;
        try
        {
            taxPlusDocument = (await LocateAsync(document, ct))?.Document;
            if (taxPlusDocument is null)
                logger.LogWarning("TaxPlus: nota do documento {Key} não localizada ao acompanhar o cancelamento.", document.Key);
        }
        catch (TaxPlusApiException ex)
        {
            logger.LogWarning(ex, "TaxPlus: consulta do cancelamento do documento {Key} falhou (transitória: {Transient}).",
                document.Key, ex.Transient);
            transientFailure = ex.Transient;
        }

        if (taxPlusDocument is not null)
        {
            var status = taxPlusDocument.StatusId;
            if (TaxPlusStatus.IsCancelled(status))
            {
                RecordCancellationProtocol(document, taxPlusDocument);
                await CloseNfeCancelledAsync(document, last.Key, userName);
                return null;
            }

            // Voltou a autorizada, ou ficou rejeitada, com histórico posterior ao pedido: o evento foi rejeitado.
            if ((status == TaxPlusStatus.Authorized || TaxPlusStatus.IsRejected(status))
                && IsNewerThan(taxPlusDocument, last.CreatedAt))
                return await RejectAsync(document, last.Key, taxPlusDocument, userName);

            // Situação 4 sem histórico novo só é "não chegou" quando o envio ficou sem resposta (M2); com o POST aceito,
            // segue aguardando (o prazo dá a saída).
            if (status == TaxPlusStatus.Authorized && last.LastError == Texts.SendUnconfirmedMarker)
                return await NotReceivedAsync(document, last.Key, taxPlusDocument, userName);

            if (status != TaxPlusStatus.CancellationRequested && status != TaxPlusStatus.Authorized
                                                               && !TaxPlusStatus.IsRejected(status))
                logger.LogWarning("TaxPlus: situação {Status} inesperada no cancelamento do documento {Key}; segue aguardando.",
                    status, document.Key);
        }

        // O passo não avançou. Nota já cancelada no SAP (à mão, ou pelo add-on depois de homologar): a NF-e também está.
        if (await IsCancelledInSapAsync(document, docEntry, ct))
        {
            logger.LogWarning(
                "Nota {DocEntry} do documento {Key} cancelada no SAP com o pedido de cancelamento ainda em aberto no TaxPlus: segue para o documento.",
                docEntry, document.Key);
            await CloseNfeCancelledAsync(document, last.Key, userName);
            return null;
        }

        if (clock.GetLocalNow().DateTime - last.CreatedAt > TimeSpan.FromMinutes(Texts.PendingRequestTimeoutMinutes))
            return await TimeOutAsync(document, last.Key, taxPlusDocument, userName);

        return new Progress(Step.Waiting, TransientApiFailure: transientFailure);
    }

    private static void RecordCancellationProtocol(TDocument document, TaxPlusDocument taxPlusDocument)
    {
        var cancellation = taxPlusDocument.History.FirstOrDefault(h =>
            TaxPlusStatus.IsCancelled(h.StatusId) && !string.IsNullOrWhiteSpace(h.Protocol));
        if (cancellation is null)
            return;

        var protocol = cancellation.Protocol!.Trim();
        document.NfeCancellationProtocol = protocol.Length <= ProtocolMaxLength ? protocol : protocol[..ProtocolMaxLength];
        document.NfeCancelledAt = cancellation.ReturnedAt ?? cancellation.AddedAt;
    }

    /// <summary>NF-e cancelada: o retorno passa a dizer que falta a nota do SAP (e continua travando o documento).</summary>
    private async Task CloseNfeCancelledAsync(TDocument document, Guid requestKey, string userName)
    {
        document.NfeStatusReason = Texts.SapPendingReason;
        target.Touch(document, userName);
        await db.SaveChangesAsync();

        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded);
    }

    /// <summary>
    /// <c>CANCELED = 'Y'</c> da nota do documento (OINV, ORIN, OPCH ou ORPC, pelo <c>KindOf</c>), na base da própria empresa, com
    /// a filial conferida (como na rodada). Banco do SAP fora do ar: "não se sabe" = não cancelada.
    /// </summary>
    private async Task<bool> IsCancelledInSapAsync(TDocument document, int docEntry, CancellationToken ct)
    {
        try
        {
            // Cada tipo é lido na própria tabela, nunca em outra (DocEntry de sequências próprias).
            var row = target.KindOf(document) switch
            {
                SapMarketingDocument.CreditMemo => await sapDb.SapCreditMemos.AsNoTracking()
                    .Where(i => i.DocEntry == docEntry).Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct),
                SapMarketingDocument.PurchaseInvoice => await sapDb.SapPurchaseInvoices.AsNoTracking()
                    .Where(i => i.DocEntry == docEntry).Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct),
                SapMarketingDocument.PurchaseCreditNote => await sapDb.SapPurchaseCreditNotes.AsNoTracking()
                    .Where(i => i.DocEntry == docEntry).Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct),
                SapMarketingDocument.Invoice => await sapDb.SapInvoices.AsNoTracking()
                    .Where(i => i.DocEntry == docEntry).Select(i => new { i.Canceled, i.BPLId }).FirstOrDefaultAsync(ct),
                var kind => throw new ArgumentOutOfRangeException(nameof(document), kind, "Tipo de nota sem tabela no SAP."),
            };
            return row is { Canceled: "Y" }
                   && string.Equals(row.BPLId?.ToString(), document.BranchCode?.Trim(), StringComparison.Ordinal);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Situação da nota {DocEntry} do documento {Key} não lida no SAP.", docEntry, document.Key);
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
    private async Task<Progress> NotReceivedAsync(TDocument document, Guid requestKey, TaxPlusDocument taxPlusDocument,
        string userName)
    {
        await RestoreAuthorizationAsync(document, requestKey, Texts.NotReceivedMessage, taxPlusDocument, userName);
        return new Progress(Step.NotReceived);
    }

    /// <summary>
    /// Prazo vencido sem a NF-e cancelada (nem a nota no SAP): fecha como recusado e destrava o documento, como no "não
    /// chegou". Se a NF-e for cancelada depois, o monitor acusa a pendência "cancelada só no add-on".
    /// </summary>
    private async Task<Progress> TimeOutAsync(TDocument document, Guid requestKey, TaxPlusDocument? taxPlusDocument,
        string userName)
    {
        logger.LogWarning("Cancelamento da NF-e do documento {Key} pendente há mais de {Minutes} minutos no TaxPlus: encerrado.",
            document.Key, Texts.PendingRequestTimeoutMinutes);
        await RestoreAuthorizationAsync(document, requestKey, Texts.TimeoutMessage,
            taxPlusDocument?.StatusId == TaxPlusStatus.Authorized ? taxPlusDocument : null, userName);
        return new Progress(Step.TimedOut);
    }

    /// <summary>Fecha o pedido como recusado e devolve o retorno da autorização; a justificativa sai (destrava).</summary>
    private async Task RestoreAuthorizationAsync(TDocument document, Guid requestKey, string error,
        TaxPlusDocument? authorizedDocument, string userName)
    {
        await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: error);
        var reason = authorizedDocument is null ? null : TaxPlusApiFiscalDocumentSource.Map(authorizedDocument).StatusReason;
        document.NfeStatusReason = NfeStatusText.Truncate(reason ?? SapInvoiceSyncService.AuthorizedReason);
        document.NfeCancellationReason = null;
        target.Touch(document, userName);
        await db.SaveChangesAsync();
    }

    /// <summary>Evento de cancelamento rejeitado (documento de volta à situação 4 ou rejeitado): nada é cancelado no SAP.</summary>
    private async Task<Progress> RejectAsync(TDocument document, Guid requestKey, TaxPlusDocument taxPlusDocument,
        string userName)
    {
        var text = Texts.RejectedCancellationReason(taxPlusDocument);
        await log.CloseAsync(requestKey, SapRequestStatus.Failed, error: text);
        document.NfeStatusReason = NfeStatusText.Truncate(text);
        document.NfeCancellationReason = null;
        target.Touch(document, userName);
        await db.SaveChangesAsync();
        return new Progress(Step.Rejected, text);
    }

    /// <summary>
    /// NF-e cancelada na SEFAZ: cancela a nota no SAP. Nota já cancelada no SAP (<c>CANCELED = 'Y'</c>) não chama a
    /// Service Layer. O cliente da Service Layer também devolve normalmente para a nota já cancelada (-5002 conferido).
    /// </summary>
    /// <param name="cycleStartedAt">Criação do <c>CancelNfe</c> em aberto: só as linhas de <c>CancelInvoice</c> deste
    /// pedido contam.</param>
    private async Task<Progress> CancelSapInvoiceAsync(TDocument document, int docEntry, DateTime cycleStartedAt,
        string userName, bool interactive, bool callSap, CancellationToken ct)
    {
        var previous = await log.LastAsync(document.Key, SapRequestOperation.CancelInvoice, target.TypeOf(document));
        if (previous is not null && previous.CreatedAt < cycleStartedAt)
            previous = null;

        // Nota já cancelada no SAP por este pedido (o documento é que foi recusado), ou fora do Siagro: não chama o SAP.
        if (previous?.Status == SapRequestStatus.Succeeded || await IsCancelledInSapAsync(document, docEntry, ct))
            return await CancelDocumentAsync(document, userName, ct);

        // Rodada sem a Service Layer (não registrada, guarda fechada ou fora do ar): fica para a próxima.
        if (!callSap)
            return new Progress(Step.SapSkipped);

        if (serviceLayerOptions.WriteBlockReason is { } blocked)
        {
            logger.LogWarning("Cancelamento da nota {DocEntry} do documento {Key} adiado: {Reason}", docEntry, document.Key,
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
            requestKey = await log.OpenAsync(document.Key, SapRequestOperation.CancelInvoice,
                SapDocumentRequestLog.NewReference(), userName, target.TypeOf(document));

        try
        {
            // Invoices(n)/Cancel na venda, CreditNotes(n)/Cancel na devolução, PurchaseInvoices(n)/Cancel na entrada.
            await sap.CancelDocumentAsync(target.KindOf(document), docEntry, ct);
        }
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "SAP não confirmou o cancelamento da nota {DocEntry} do documento {Key}.", docEntry,
                document.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Unknown, docEntry: docEntry, error: e.Message);
            return new Progress(Step.SapUnknown, StopsServiceLayer: true);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && SapServiceLayerError.StopsTheRound(e))
        {
            // Login recusado, não configurada, sem resposta: o SAP não avaliou o pedido — não é recusa da nota, e a
            // rodada não chama mais a Service Layer (login repetido pode bloquear o usuário do SAP).
            logger.LogWarning(e, "Service Layer indisponível ao cancelar a nota {DocEntry} do documento {Key}.", docEntry,
                document.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            return new Progress(Step.SapUnavailable, e.Message, StopsServiceLayer: true);
        }
        catch (DefaultException e)
        {
            // Período fechado, pagamento vinculado...: a NF-e já está cancelada; o pedido continua em aberto e a
            // próxima tentativa (Cancelar ou rotina) tenta só a nota.
            await log.CloseAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            target.SetPending(document, Texts.SapRefusedPrefix + e.Message);
            await db.SaveChangesAsync();
            return new Progress(Step.SapRefused, e.Message);
        }

        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, docEntry: docEntry);
        return await CancelDocumentAsync(document, userName, ct);
    }

    /// <summary>
    /// Nota cancelada no SAP: o mesmo efeito de <c>SapInvoiceSyncService.FollowIssuedCancellationAsync</c> — NF-e
    /// cancelada e cancelamento pós-NF-e no mesmo SaveChanges —, com a justificativa do usuário mantida. Recusa de regra
    /// de negócio não grava nada e vira pendência (a rotina tenta de novo).
    /// </summary>
    private async Task<Progress> CancelDocumentAsync(TDocument document, string userName, CancellationToken ct)
    {
        document.NfeStatus = NfeStatus.Cancelled;
        document.NfeCancelledAt ??= clock.GetLocalNow().DateTime;
        document.NfeCancellationReason ??= SapInvoiceSyncService.CancelledInSapReason;
        document.NfeStatusReason = Texts.CancelledReason;

        try
        {
            // Mesmo contexto: o cancelamento lê a entidade rastreada, já com o NfeStatus novo.
            await target.CancelAfterNfeAsync(document.Key, userName);
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            logger.LogWarning(e, "Nota do documento {Key} cancelada no SAP, mas o documento foi recusado.", document.Key);

            // O rollback não desfaz o rastreador: descarta tudo e grava só a pendência, relendo o documento.
            db.Context.ChangeTracker.Clear();
            var reloaded = await target.FindAsync(document.Key, ct)
                           ?? throw new InvalidOperationException($"Documento {document.Key} não encontrado ao reler.");
            target.SetPending(reloaded, e.Message);
            await db.SaveChangesAsync();
            return new Progress(Step.DocumentRefused, e.Message);
        }

        return new Progress(Step.Cancelled);
    }

    /// <summary>
    /// Desfecho para a tela. Cancelado: o documento. Aguardando a SEFAZ: o documento continua Autorizado, mas o desfecho
    /// vai como "em processamento" com <see cref="SapSalesInvoiceCancelService.RequestedReason"/>, para a tela mostrar a
    /// espera em vez de "NF-e autorizada". Os demais casos (já gravados) são mensagem de erro.
    /// </summary>
    private async Task<NfeIssueOutcomeDto> OutcomeAsync(Guid key, Progress? progress)
    {
        switch (progress?.Step)
        {
            case Step.Rejected:
                throw new DefaultException(Texts.RejectedPrefix + progress.Message);
            case Step.NotReceived:
                throw new DefaultException(Texts.NotReceivedMessage);
            case Step.TimedOut:
                throw new DefaultException(Texts.TimeoutMessage);
            case Step.SapRefused:
                throw new DefaultException(Texts.SapRefusedPrefix + progress.Message);
            case Step.SapUnknown:
                throw new DefaultException(Texts.SapUnknownMessage);
            case Step.SapUnavailable:
                throw new DefaultException(Texts.SapUnavailablePrefix + progress.Message);
            case Step.DocumentRefused:
                throw new DefaultException(Texts.DocumentRefusedPrefix + progress.Message);
        }

        // Leitura sem deixar nada rastreado (como uma consulta AsNoTracking).
        db.Context.ChangeTracker.Clear();
        var current = await target.FindAsync(key, CancellationToken.None)
                      ?? throw new InvalidOperationException($"Documento {key} não encontrado.");
        db.Context.ChangeTracker.Clear();
        var outcome = NfeIssueOutcomeDto.From(current);
        if (progress?.Step == Step.Waiting)
        {
            outcome.NfeStatus = NfeStatus.Processing;
            outcome.Reason = Texts.RequestedReason;
        }

        return outcome;
    }

    /// <summary>
    /// Trava de emissão do documento, sem espera; ocupada → <see cref="DefaultException"/> com
    /// <see cref="SapSalesInvoiceCancelService.BusyMessage"/>.
    /// </summary>
    private async Task<IAsyncDisposable> AcquireDocumentLockAsync(Guid key)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            throw new DefaultException(Texts.BusyMessage);
        }
    }

    /// <summary>Lote da nota no TaxPlus pelo tipo do documento do SAP (13 saída, 14 nota de crédito, 18 entrada).</summary>
    private Task<(string BatchId, TaxPlusDocument Document)?> LocateAsync(TDocument document, CancellationToken ct) =>
        locator.LocateAsync(target.SapDocEntry(document)!.Value, document.BranchCode, document.ChaveNFe,
            target.KindOf(document), ct);
}
