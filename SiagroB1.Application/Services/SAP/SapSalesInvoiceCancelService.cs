using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Cancelar" do documento de saída emitido pelo Siagro em SAPB1 com a API do TaxPlus (GAC-1226, spec §5.7). Ordem
/// fixa: NF-e na SEFAZ (pedido ao TaxPlus) → nota no SAP (Service Layer) → documento no Siagro (caminho pós-NF-e, que
/// devolve os saldos de carga e contrato). Nada é cancelado no SAP antes de a SEFAZ confirmar.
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
/// <c>NfeCancellationReason</c>. Recusa do SAP deixa a pendência <c>SapCancelPending</c> e o mesmo estado.</item>
/// <item>Os pedidos (<see cref="SapDocumentRequestLog"/>) gravam em escopo próprio: sobrevivem a qualquer falha daqui.</item>
/// </list>
/// </remarks>
public class SapSalesInvoiceCancelService(
    IUnitOfWork db,
    ITaxPlusApiClient api,
    TaxPlusBatchResolver resolver,
    TaxPlusInvoiceProbeBuilder probes,
    ISapServiceLayerClient sap,
    SapDocumentRequestLog log,
    SalesInvoicesCancelService cancel,
    NfeNumberReservationService emissionLock,
    TimeProvider clock,
    ILogger<SapSalesInvoiceCancelService> logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ISalesInvoiceNfeCanceller
{
    public const string RequestedReason = SalesInvoiceNfeLock.SiagroCancellationRequestedReason;
    public const string SapRefusedPrefix = "A NF-e foi cancelada na SEFAZ, mas o SAP recusou cancelar a nota: ";
    public const int JustificationMinLength = 15, JustificationMaxLength = 255;

    /// <summary>Último retorno do documento cancelado por este caminho.</summary>
    public const string CancelledReason = "Cancelada";

    public const string JustificationLengthMessage = "A justificativa deve ter entre 15 e 255 caracteres.";

    public const string NotIssuedMessage =
        "Só o documento emitido pelo Siagro, com a nota já criada no SAP, é cancelado pelo TaxPlus.";

    public const string OnlyAuthorizedMessage = "Só NF-e autorizada pode ser cancelada.";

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

    private const int AuthorizedStatus = 4;
    private const int CancellationRequestedStatus = 8;
    private static readonly int[] CancelledStatuses = [10, 28];

    /// <summary>Linha do histórico do TaxPlus que só registra arquivo salvo ("Arquivo ... salvo"): não é motivo.</summary>
    private const int FileSavedHistoryStatus = 31;

    private const int ProtocolMaxLength = 20;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    private enum Step { Waiting, Rejected, SapRefused, SapUnknown, DocumentRefused, Cancelled }

    private sealed record Progress(Step Step, string? Message = null);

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
        var reason = (justification ?? string.Empty).Trim();
        if (reason.Length is < JustificationMinLength or > JustificationMaxLength)
            throw new DefaultException(JustificationLengthMessage);

        // Antes de ler o documento: o segundo clique leria o pedido ainda não aberto.
        await using var _ = await emissionLock.AcquireEmissionLockAsync(key);

        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");

        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento já está cancelado.");
        if (invoice.SapDraftEntry is null || invoice.SapDocEntry is null)
            throw new DefaultException(NotIssuedMessage);
        if (invoice.NfeStatus != NfeStatus.Authorized)
            throw new DefaultException(OnlyAuthorizedMessage);

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe);
        var requestedNow = false;
        if (!IsRequestOpen(last?.Status, invoice.InvoiceStatus))
        {
            await RequestAsync(invoice, reason, userName);
            requestedNow = true;
        }

        // A SEFAZ responde em segundos: a ação acompanha um pouco; o resto fica com a rotina e o "Atualizar situação".
        Progress? progress = null;
        for (var attempt = 0; attempt < QueryAttempts; attempt++)
        {
            if (attempt > 0 || requestedNow)
                await _delay(QueryInterval, CancellationToken.None);

            progress = await ContinueCoreAsync(key, userName, CancellationToken.None);
            if (progress?.Step != Step.Waiting)
                break;
        }

        return await OutcomeAsync(key, progress);
    }

    /// <summary>
    /// Continua o cancelamento pedido pelo Siagro (rotina e "Atualizar situação"). true = havia pedido em aberto.
    /// Recusa (<see cref="DefaultException"/>) com a trava do documento tomada por outra requisição.
    /// </summary>
    public async Task<bool> ContinueAsync(Guid key, CancellationToken ct = default)
    {
        await using var _ = await emissionLock.AcquireEmissionLockAsync(key);
        return await ContinueCoreAsync(key, SapInvoiceSyncService.SyncUser, ct) is not null;
    }

    /// <summary>Documentos vivos com pedido em aberto (<see cref="IsRequestOpen"/>), para a rotina.</summary>
    public async Task<IReadOnlyList<Guid>> FindOpenRequestsAsync(CancellationToken ct = default)
    {
        var rows = await (
                from request in db.Context.SapDocumentRequests.AsNoTracking()
                join invoice in db.Context.SalesInvoices.AsNoTracking() on request.DocumentKey equals invoice.Key
                where request.DocumentType == SapRequestDocumentType.SalesInvoice
                      && request.Operation == SapRequestOperation.CancelNfe
                      && invoice.SapDocEntry != null && invoice.SapDraftEntry != null
                      && (invoice.InvoiceStatus == InvoiceStatus.Pending || invoice.InvoiceStatus == InvoiceStatus.Confirmed)
                select new { request.DocumentKey, request.Status, request.CreatedAt, invoice.InvoiceStatus })
            .ToListAsync(ct);

        return rows.GroupBy(r => r.DocumentKey)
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
        var text = document.History.FirstOrDefault(h => h.StatusId != FileSavedHistoryStatus)?.Text?.Trim();
        return string.IsNullOrEmpty(text) ? RejectedWithoutReasonMessage : text;
    }

    /// <summary>
    /// Abre o pedido e o envia ao TaxPlus. Recusa do TaxPlus desfaz o estado e lança a mensagem do add-on. Falha
    /// transitória (sem resposta) deixa o pedido em aberto: ele pode ter chegado, e a consulta decide.
    /// </summary>
    private async Task RequestAsync(SalesInvoice invoice, string reason, string userName)
    {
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
            resolved = await ResolveAsync(invoice, CancellationToken.None);
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }

        if (resolved is not { } found)
            throw new DefaultException(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage);
        if (found.Document.StatusId != AuthorizedStatus)
            throw new DefaultException(NotAuthorizedInTaxPlusMessage);

        var previousStatusReason = invoice.NfeStatusReason;
        var previousCancellationReason = invoice.NfeCancellationReason;

        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelNfe,
            SapDocumentRequestLog.NewReference(), userName);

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
    private async Task<Progress?> ContinueCoreAsync(Guid key, string userName, CancellationToken ct)
    {
        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (invoice?.SapDocEntry is not { } docEntry
            || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
            return null;

        var last = await log.LastAsync(key, SapRequestOperation.CancelNfe);
        if (!IsRequestOpen(last?.Status, invoice.InvoiceStatus))
            return null;

        // Bem-sucedido = a NF-e já foi cancelada: falta só a nota do SAP, sem consultar nem pedir de novo.
        if (last!.Status == SapRequestStatus.Pending)
        {
            TaxPlusDocument? document;
            try
            {
                document = (await ResolveAsync(invoice, ct))?.Document;
            }
            catch (TaxPlusApiException ex)
            {
                logger.LogWarning(ex, "TaxPlus: consulta do cancelamento do documento {Key} falhou (transitória: {Transient}).",
                    key, ex.Transient);
                return new Progress(Step.Waiting);
            }

            if (document is null)
            {
                logger.LogWarning("TaxPlus: nota do documento {Key} não localizada ao acompanhar o cancelamento.", key);
                return new Progress(Step.Waiting);
            }

            if (document.StatusId == AuthorizedStatus)
                return await RejectAsync(invoice, last.Key, document, userName, ct);

            if (!CancelledStatuses.Contains(document.StatusId))
            {
                if (document.StatusId != CancellationRequestedStatus)
                    logger.LogWarning("TaxPlus: situação {Status} inesperada no cancelamento do documento {Key}; segue aguardando.",
                        document.StatusId, key);
                return new Progress(Step.Waiting);
            }

            var cancellation = document.History.FirstOrDefault(h =>
                CancelledStatuses.Contains(h.StatusId) && !string.IsNullOrWhiteSpace(h.Protocol));
            if (cancellation is not null)
            {
                var protocol = cancellation.Protocol!.Trim();
                invoice.NfeCancellationProtocol = protocol.Length <= ProtocolMaxLength ? protocol : protocol[..ProtocolMaxLength];
                invoice.NfeCancelledAt = cancellation.ReturnedAt ?? cancellation.AddedAt;
                Touch(invoice, userName);
                await db.SaveChangesAsync();
            }

            await log.CloseAsync(last.Key, SapRequestStatus.Succeeded);
        }

        return await CancelSapInvoiceAsync(invoice, docEntry, userName, ct);
    }

    /// <summary>Evento de cancelamento rejeitado (documento de volta à situação 4): nada é cancelado no SAP.</summary>
    private async Task<Progress> RejectAsync(SalesInvoice invoice, Guid requestKey, TaxPlusDocument document,
        string userName, CancellationToken ct)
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
    /// NF-e cancelada na SEFAZ: cancela a nota no SAP. O cliente da Service Layer devolve normalmente também para a nota
    /// já cancelada (o add-on de produção pode tê-la cancelado sozinho).
    /// </summary>
    private async Task<Progress> CancelSapInvoiceAsync(SalesInvoice invoice, int docEntry, string userName,
        CancellationToken ct)
    {
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelInvoice,
            SapDocumentRequestLog.NewReference(), userName);
        try
        {
            await sap.CancelInvoiceAsync(docEntry, ct);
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
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "SAP não confirmou o cancelamento da nota {DocEntry} do documento {Key}.", docEntry,
                invoice.Key);
            await log.CloseAsync(requestKey, SapRequestStatus.Unknown, docEntry: docEntry, error: e.Message);
            return new Progress(Step.SapUnknown);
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
            case Step.SapRefused:
                throw new DefaultException(SapRefusedPrefix + progress.Message);
            case Step.SapUnknown:
                throw new DefaultException(SapUnknownMessage);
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

    private async Task<(string BatchId, TaxPlusDocument Document)?> ResolveAsync(SalesInvoice invoice, CancellationToken ct)
    {
        var probe = await probes.BuildForSalesInvoiceAsync(invoice.SapDocEntry!.Value, invoice.BranchCode, invoice.ChaveNFe, ct);
        return await resolver.ResolveAsync(api, probe, ct);
    }

    private static void Touch(SalesInvoice invoice, string userName)
    {
        invoice.UpdatedBy = userName;
        invoice.UpdatedAt = DateTime.Now;
    }
}
