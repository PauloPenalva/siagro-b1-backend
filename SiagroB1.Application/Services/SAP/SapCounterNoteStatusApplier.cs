using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Retorno da NF-e da nota própria de entrada emitida pelo SAP (spec §6.5): a contra-nota do produtor (GAC-1226 fatia 4,
/// OPCH e <see cref="ISapFiscalDocumentSource.GetForPurchaseInvoicesAsync"/>) e a devolução de compra (fatia 5, ORPC e
/// <see cref="ISapFiscalDocumentSource.GetForPurchaseCreditNotesAsync"/>), com as mesmas regras; muda o tipo do documento
/// no SAP, a fonte fiscal, os textos e o tipo do registro de pedidos. O nome da classe ficou o da fatia 4.
/// Chamado pela rodada (ramo C de <see cref="SapPurchaseInvoiceSyncService"/>) e pelo "Atualizar situação", sempre com a
/// trava <c>nfe:{Key}</c> já tomada por quem chama: nada aqui a toma de novo (ela não é reentrante).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>OPCH cancelada (<c>'Y'</c>) sem NF-e autorizada (rejeitada e abandonada): volta a Pendente limpo, com
/// <see cref="CancelledInSapMessage"/>, e o ciclo do lançamento fechado como na fatia 3; a escolha da retenção fica. Antes,
/// com Processando/Rejeitada, o add-on é perguntado: NF-e autorizada (ou já cancelada) lá grava a autorização e segue o
/// cancelamento, nunca volta a Pendente.</item>
/// <item>Autorizada no add-on (Processando ou Rejeitada): chave, protocolo, data, número/série que faltarem e
/// <c>NfeStatus = Authorized</c>; depois confirma sem a trava (<see cref="PurchaseInvoiceNfeResultHandler.ConfirmHeldAsync"/>,
/// falha vai para <c>NfeConfirmationError</c>). Autorizada e Pendente sem erro gravado (queda entre gravar e confirmar):
/// confirma de novo; com erro gravado, nada (o "Concluir confirmação" refaz).</item>
/// <item>Rejeitada/denegada no add-on com Processando: <c>Rejected</c> ou <c>Denied</c>, com o motivo; já Rejeitada com
/// outro motivo (retransmitida e rejeitada de novo): o motivo novo.</item>
/// <item>Autorizada cancelada fora do Siagro (OPCH <c>'Y'</c> ou cancelada no add-on): <c>NfeStatus = Cancelled</c> e o
/// cancelamento depois da NF-e, no mesmo contexto; recusa de negócio → nada gravado, o motivo vira aviso.</item>
/// <item>Fonte que não responde por nota de entrada (InvOne): aviso <see cref="StatusUnavailableMessage"/>.</item>
/// </list>
/// Linha do add-on só vale se a chave for a desta nota (<see cref="SapInvoiceSyncService.BelongsToDocument(SapFiscalDocumentInfo, string?, string?)"/>).
/// Falha de leitura do SAP sobe para quem chama (a rodada registra e segue; o "Atualizar situação" responde indisponível).
/// </remarks>
public class SapCounterNoteStatusApplier(IUnitOfWork db, SapPurchaseInvoiceReader reader, ISapFiscalDocumentSource fiscal,
    SapDocumentRequestLog log, PurchaseInvoiceNfeResultHandler resultHandler, PurchaseInvoicesCancelService cancel,
    TimeProvider clock, ILogger<SapCounterNoteStatusApplier> logger)
{
    /// <summary>A contra-nota rejeitada foi cancelada no SAP e voltou a Pendente. {0} = <c>OPCH.UpdateDate</c> (ou hoje).</summary>
    public const string CancelledInSapMessage = "A contra-nota foi cancelada no SAP em {0:dd/MM/yyyy}.";

    public const string StatusUnavailableMessage =
        "A situação da NF-e da contra-nota não está disponível pelo add-on fiscal: confira no SAP.";

    /// <summary>A devolução rejeitada foi cancelada no SAP e voltou a Pendente. {0} = <c>ORPC.UpdateDate</c> (ou hoje).</summary>
    public const string ReturnCancelledInSapMessage = "A devolução foi cancelada no SAP em {0:dd/MM/yyyy}.";

    public const string ReturnStatusUnavailableMessage =
        "A situação da NF-e da devolução não está disponível pelo add-on fiscal: confira no SAP.";

    /// <summary>O que muda entre contra-nota e devolução.</summary>
    private sealed record Profile(SapMarketingDocument Kind, SapRequestDocumentType RequestType, string Label,
        string CancelledMessage, string UnavailableMessage, bool KeepsWithholdingCodes, string NotFoundMessage);

    private static readonly Profile CounterNote = new(SapMarketingDocument.PurchaseInvoice,
        SapRequestDocumentType.PurchaseInvoice, "contra-nota", CancelledInSapMessage, StatusUnavailableMessage, true,
        SapPurchaseInvoiceSyncService.NoteNotFoundMessage);

    // Os códigos de retenção da devolução são os do envio (só exibição): não sobrevivem à volta a Pendente.
    private static readonly Profile PurchaseReturn = new(SapMarketingDocument.PurchaseCreditNote,
        SapRequestDocumentType.PurchaseReturn, "devolução", ReturnCancelledInSapMessage, ReturnStatusUnavailableMessage, false,
        SapPurchaseInvoiceSyncService.ReturnNotFoundMessage);

    private bool Knows(Profile p) => p.Kind == SapMarketingDocument.PurchaseCreditNote
        ? fiscal.KnowsPurchaseCreditNotes
        : fiscal.KnowsPurchaseInvoices;

    /// <summary>Tamanho da coluna <see cref="PurchaseInvoice.NfeProtocol"/>.</summary>
    private const int ProtocolMaxLength = 20;

    /// <summary>Um documento, com nfe:{Key} JÁ tomada por quem chama (<paramref name="heldLock"/> só documenta o contrato). Relê o documento.</summary>
    public async Task ApplyAsync(PurchaseInvoice note, bool heldLock)
    {
        var invoice = await LoadAsync(note.Key);
        if (invoice is not { SapDocEntry: { } docEntry, InvoiceStatus: InvoiceStatus.Pending or InvoiceStatus.Confirmed })
            return;
        // O tipo do documento em aplicação: local, passado adiante (nada de estado por chamada no applier).
        Profile p;
        if (PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice))
            p = CounterNote;
        else if (PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice))
            p = PurchaseReturn;
        else
            return;

        // Contra-nota pela sobrecarga da fatia 4 (a OPCH), que dublês de teste e chamadores já observam.
        var opch = p.Kind == SapMarketingDocument.PurchaseCreditNote
            ? await reader.FindByDocEntryAsync(p.Kind, docEntry)
            : await reader.FindByDocEntryAsync(docEntry);
        if (!SapPurchaseInvoiceSyncService.IsNoteOf(invoice.CardCode, opch))
        {
            // Ausente, de outro fornecedor ou a linha de estorno ('C'): não é a nota nem cancelamento. Só avisa.
            logger.LogWarning("Documento {DocEntry} da {Document} {Key} não foi encontrado no SAP (achado: {Found}).",
                docEntry, p.Label, invoice.Key, opch is null ? "nada" : $"fornecedor {opch.CardCode}, CANCELED = '{opch.Canceled}'");
            await WarnAsync(invoice, string.Format(p.NotFoundMessage, invoice.SapDocNum ?? docEntry));
            return;
        }

        // A nota voltou a ser achada: o aviso de nota não achada sai (como no ramo A da fatia 3).
        if (SapPurchaseInvoiceSyncService.IsNoteNotFoundWarning(invoice.SapPendingReason))
        {
            PurchaseInvoiceSapTracking.ClearPending(invoice);
            await db.SaveChangesAsync();
        }

        // "Cancelar NF-e" do Siagro em aberto (GAC-1226 Task 14): quem conclui é a continuação do pedido, que cancela a nota
        // no SAP antes do documento. Seguir aqui o cancelamento visto no add-on cancelaria o documento com a OPCH viva.
        if (invoice.NfeStatus == NfeStatus.Authorized
            && await SapPurchaseInvoiceCancelService.HasOpenRequestAsync(log, invoice.Key, invoice.InvoiceStatus,
                p.RequestType))
        {
            logger.LogInformation(
                "Documento ({Document}) {Key} com cancelamento da NF-e pedido pelo Siagro em aberto: o retorno fica para a continuação do pedido.",
                p.Label, invoice.Key);
            return;
        }

        if (opch!.Canceled == "Y")
        {
            if (invoice.NfeStatus == NfeStatus.Authorized)
                await FollowCancellationAsync(p, invoice);
            else if (invoice.InvoiceStatus == InvoiceStatus.Pending)
            {
                // Processando/Rejeitada no Siagro, mas a NF-e pode ter sido autorizada (e cancelada) no add-on antes de o
                // Fiscal cancelar a nota: a NF-e autorizada nunca é esquecida — grava a autorização e segue o cancelamento.
                if (await AuthorizedInAddonAsync(p, invoice, opch) is { } authorizedBefore)
                {
                    await RecordAuthorizationAsync(p, invoice, opch, authorizedBefore);
                    await FollowCancellationAsync(p, invoice);
                }
                else
                    await ReturnToPendingAsync(p, invoice, opch);
            }
            return;
        }

        if (invoice.NfeStatus == NfeStatus.Authorized)
        {
            await FollowAuthorizedAsync(p, invoice, opch);
            return;
        }

        if (invoice.NfeStatus is not (NfeStatus.Processing or NfeStatus.Rejected))
            return;

        if (!Knows(p))
        {
            await WarnAsync(invoice, p.UnavailableMessage);
            return;
        }

        var (all, mine) = await ReadStatusAsync(p, invoice, opch);
        var authorized = mine.FirstOrDefault(i => i.Authorized);
        // Rejeição sem chave (antes de gerar a chave) só vale da linha escolhida pela empresa do add-on, como na venda.
        var rejected = mine.FirstOrDefault(i => i.Rejected && !i.Authorized)
                       ?? all.FirstOrDefault(i => i.Rejected && !i.Authorized && i.CompanyScoped && i.AccessKey is null);

        if (authorized is not null)
            await AuthorizeAsync(p, invoice, opch, authorized);
        else if (rejected is not null && (invoice.NfeStatus == NfeStatus.Processing || IsNewRejection(invoice, rejected)))
            await RejectAsync(p, invoice, rejected);
    }

    // ---------- autorizada ----------

    /// <summary>
    /// A linha do add-on desta nota autorizada ou cancelada (a cancelada foi autorizada antes), só para Processando ou
    /// Rejeitada e fonte que responde por nota de entrada; senão nulo (e a OPCH cancelada volta a Pendente).
    /// </summary>
    private async Task<SapFiscalDocumentInfo?> AuthorizedInAddonAsync(Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch)
    {
        if (invoice.NfeStatus is not (NfeStatus.Processing or NfeStatus.Rejected) || !Knows(p))
            return null;

        var (_, mine) = await ReadStatusAsync(p, invoice, opch);
        return mine.FirstOrDefault(i => (i.Authorized || i.Cancelled) && !string.IsNullOrWhiteSpace(i.AccessKey));
    }

    private async Task AuthorizeAsync(Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch, SapFiscalDocumentInfo info)
    {
        await RecordAuthorizationAsync(p, invoice, opch, info);

        if (invoice.InvoiceStatus == InvoiceStatus.Pending)
            await ConfirmAsync(invoice.Key);
    }

    /// <summary>Chave, protocolo, data, número/série que faltarem e <c>NfeStatus = Authorized</c>, gravados; não confirma.</summary>
    private async Task RecordAuthorizationAsync(Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch, SapFiscalDocumentInfo info)
    {
        invoice.NfeStatus = NfeStatus.Authorized;
        invoice.ChaveNFe = info.AccessKey!.Trim();
        invoice.NfeProtocol = Cut(info.Protocol?.Trim(), ProtocolMaxLength);
        // Data do add-on; sem ela, a hora da sincronização que viu a nota autorizada.
        invoice.NfeAuthorizedAt = info.AuthorizedAt ?? clock.GetLocalNow().DateTime;
        invoice.NfeStatusReason = NfeStatusText.Truncate(info.StatusReason ?? SapInvoiceSyncService.AuthorizedReason);
        if (string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) && opch.Serial is { } serial)
            invoice.TaxDocumentNumber = SapTaxDocumentFormat.Number(serial);
        if (string.IsNullOrWhiteSpace(invoice.TaxDocumentSeries) && !string.IsNullOrWhiteSpace(opch.SeriesStr))
            invoice.TaxDocumentSeries = SapTaxDocumentFormat.Series(opch.SeriesStr);
        if (invoice.SapPendingReason == p.UnavailableMessage)
            PurchaseInvoiceSapTracking.ClearPending(invoice);
        await db.SaveChangesAsync();
        logger.LogInformation("NF-e da {Document} {Key} autorizada no add-on fiscal (documento {DocEntry}).", p.Label,
            invoice.Key, invoice.SapDocEntry);
    }

    /// <summary>
    /// Autorizada no Siagro: Pendente sem erro de confirmação gravado (queda entre gravar a autorização e confirmar) →
    /// confirma de novo (P2); depois acompanha o cancelamento fora do Siagro pelo add-on.
    /// </summary>
    private async Task FollowAuthorizedAsync(Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch)
    {
        if (invoice.InvoiceStatus == InvoiceStatus.Pending && string.IsNullOrWhiteSpace(invoice.NfeConfirmationError))
        {
            await ConfirmAsync(invoice.Key);
            if (await LoadAsync(invoice.Key) is not { } reloaded)
                return;
            invoice = reloaded;
        }

        if (!Knows(p) || !InAuthorizedWindow(invoice))
            return;

        var (_, mine) = await ReadStatusAsync(p, invoice, opch);
        if (mine.Any(i => i.Cancelled))
            await FollowCancellationAsync(p, invoice);
    }

    /// <summary>
    /// Fonte por nota (uma chamada HTTP cada): só as autorizadas há no máximo
    /// <see cref="SapInvoiceSyncService.PerDocumentAuthorizedWindowDays"/> dias são perguntadas, como na venda. O cancelamento
    /// pelo SAP (OPCH <c>'Y'</c>) continua lido para todas.
    /// </summary>
    private bool InAuthorizedWindow(PurchaseInvoice invoice) =>
        !fiscal.QueriesPerDocument || invoice.NfeAuthorizedAt is null
        || invoice.NfeAuthorizedAt >= clock.GetLocalNow().DateTime.AddDays(-SapInvoiceSyncService.PerDocumentAuthorizedWindowDays);

    private Task ConfirmAsync(Guid key) => resultHandler.ConfirmHeldAsync(key, SapInvoiceSyncService.SyncUser);

    // ---------- rejeitada ----------

    /// <summary>
    /// Já Rejeitada e o add-on traz outro motivo (o Fiscal retransmitiu no SAP e a NF-e foi rejeitada de novo): o motivo
    /// novo substitui o antigo. O mesmo motivo não regrava.
    /// </summary>
    private static bool IsNewRejection(PurchaseInvoice invoice, SapFiscalDocumentInfo info) =>
        invoice.NfeStatus == NfeStatus.Rejected && invoice.NfeStatusReason != RejectionReason(info);

    private static string RejectionReason(SapFiscalDocumentInfo info) =>
        NfeStatusText.Truncate(string.IsNullOrWhiteSpace(info.StatusReason)
            ? SapInvoiceSyncService.RejectedWithoutReasonMessage
            : info.StatusReason.Trim());

    private async Task RejectAsync(Profile p, PurchaseInvoice invoice, SapFiscalDocumentInfo info)
    {
        invoice.NfeStatus = info.Denied ? NfeStatus.Denied : NfeStatus.Rejected;
        invoice.NfeStatusReason = RejectionReason(info);
        if (invoice.SapPendingReason == p.UnavailableMessage)
            PurchaseInvoiceSapTracking.ClearPending(invoice);
        await db.SaveChangesAsync();
        logger.LogWarning("NF-e da {Document} {Key} {Status} no add-on fiscal: {Reason}", p.Label, invoice.Key,
            info.Denied ? "denegada" : "rejeitada", invoice.NfeStatusReason);
    }

    // ---------- cancelada no SAP ----------

    /// <summary>
    /// Rejeitada e abandonada (OPCH <c>'Y'</c> sem NF-e autorizada): Pendente limpo, editável e emitível de novo. O ciclo
    /// é lido ANTES de gravar e fechado depois (<see cref="SapPurchaseInvoiceSyncService.CloseCycleAsync(SapDocumentRequestLog?, Guid, int, string?, ILogger)"/>):
    /// sem isso o próximo "Emitir NF-e" sondaria a nota cancelada.
    /// </summary>
    private async Task ReturnToPendingAsync(Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch)
    {
        var docEntry = invoice.SapDocEntry!.Value;
        var reference = await SapPurchaseInvoiceSyncService.OpenCycleReferenceAsync(log, invoice.Key, logger, p.RequestType);
        var lines = await db.Context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync();

        // Contra-nota: SapWithholdingCodes fica (a escolha da retenção sobrevive à volta a Pendente). Devolução: sai.
        PurchaseInvoiceSapLock.ClearSapDocument(invoice, lines);
        if (!p.KeepsWithholdingCodes)
            invoice.SapWithholdingCodes = null;
        invoice.TaxDocumentNumber = null;
        invoice.TaxDocumentSeries = null;
        PurchaseInvoiceNfeLock.ResetIssuanceFields(invoice);
        invoice.SapWithheldAmount = null;
        var now = clock.GetLocalNow().DateTime;
        PurchaseInvoiceSapTracking.SetPending(invoice,
            string.Format(CultureInfo.InvariantCulture, p.CancelledMessage, opch.UpdateDate?.Date ?? now.Date), now);
        await db.SaveChangesAsync();

        logger.LogWarning("Documento {DocEntry} da {Document} {Key} cancelado no SAP sem NF-e autorizada: de volta a Pendente.",
            docEntry, p.Label, invoice.Key);
        await SapPurchaseInvoiceSyncService.CloseCycleAsync(log, invoice.Key, docEntry, reference, logger, p.RequestType);
    }

    /// <summary>
    /// NF-e autorizada cancelada fora do Siagro: <c>NfeStatus = Cancelled</c> e o cancelamento depois da NF-e no MESMO
    /// contexto e SaveChanges (ele não toma a trava). Recusa de negócio → nada gravado; relido, o motivo vira aviso.
    /// </summary>
    private async Task FollowCancellationAsync(Profile p, PurchaseInvoice invoice)
    {
        var key = invoice.Key;
        invoice.NfeStatus = NfeStatus.Cancelled;
        invoice.NfeCancelledAt ??= clock.GetLocalNow().DateTime;
        invoice.NfeCancellationReason ??= SapInvoiceSyncService.CancelledInSapReason;
        // O último retorno era o da autorização: não vale mais para a cancelada.
        invoice.NfeStatusReason = SapInvoiceSyncService.CancelledInSapReason;

        try
        {
            await cancel.CancelAfterNfeAsync(key, SapInvoiceSyncService.SyncUser);
            logger.LogWarning("NF-e da {Document} {Key} cancelada fora do Siagro: documento cancelado.", p.Label, key);
        }
        catch (NotFoundException)
        {
            // excluída no meio da rodada
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            db.Context.ChangeTracker.Clear();
            if (await LoadAsync(key) is not { } again)
                return;
            if (again.SapPendingReason != Cut(e.Message, PurchaseInvoiceSapTracking.PendingReasonMaxLength))
                logger.LogWarning("NF-e da {Document} {Key} cancelada fora do Siagro, mas o documento continua: {Reason}", p.Label, key,
                    e.Message);
            await WarnAsync(again, e.Message);
        }
    }

    // ---------- leituras e aviso ----------

    /// <summary>
    /// Linhas do add-on da nota de entrada (<paramref name="all"/>) e as que são desta nota pela chave
    /// (<paramref name="mine"/>): número e série do documento ou, sem eles, os da OPCH.
    /// </summary>
    private async Task<(IReadOnlyList<SapFiscalDocumentInfo> all, IReadOnlyList<SapFiscalDocumentInfo> mine)> ReadStatusAsync(
        Profile p, PurchaseInvoice invoice, SapPurchaseInvoiceRef opch)
    {
        int? branchId = int.TryParse(invoice.BranchCode?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            ? b
            : null;
        SapInvoiceRef[] refs = [new SapInvoiceRef(opch.DocEntry, branchId)];
        var infos = p.Kind == SapMarketingDocument.PurchaseCreditNote
            ? await fiscal.GetForPurchaseCreditNotesAsync(refs)
            : await fiscal.GetForPurchaseInvoicesAsync(refs);
        IReadOnlyList<SapFiscalDocumentInfo> all = infos.TryGetValue(opch.DocEntry, out var info) ? [info] : [];

        var number = !string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) ? invoice.TaxDocumentNumber : opch.Serial?.ToString();
        var series = !string.IsNullOrWhiteSpace(invoice.TaxDocumentSeries) ? invoice.TaxDocumentSeries : opch.SeriesStr;
        var mine = all.Where(i => SapInvoiceSyncService.BelongsToDocument(i, number, series)).ToList();
        if (all.Count > 0 && mine.Count == 0)
            logger.LogWarning(
                "Situação do add-on fiscal para o documento {DocEntry} ignorada: a chave {AccessKey} não é da NF {Number} série {Series} da {Document} {Key}.",
                opch.DocEntry, all[0].AccessKey, number, series, p.Label, invoice.Key);
        return (all, mine);
    }

    private Task<PurchaseInvoice?> LoadAsync(Guid key) =>
        db.Context.PurchaseInvoices.FirstOrDefaultAsync(i => i.Key == key);

    /// <summary>Grava o aviso só quando o texto muda (o mesmo texto não regrava; texto novo recomeça a hora da detecção).</summary>
    private async Task WarnAsync(PurchaseInvoice invoice, string reason)
    {
        var text = Cut(reason, PurchaseInvoiceSapTracking.PendingReasonMaxLength)!;
        if (invoice.SapPendingReason == text)
            return;

        PurchaseInvoiceSapTracking.ClearPending(invoice);
        PurchaseInvoiceSapTracking.SetPending(invoice, text, clock.GetLocalNow().DateTime);
        await db.SaveChangesAsync();
    }

    private static string? Cut(string? value, int max) => value is { Length: var length } && length > max ? value[..max] : value;
}
