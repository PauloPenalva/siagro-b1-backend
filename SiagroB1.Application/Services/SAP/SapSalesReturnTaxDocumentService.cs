using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Informar Nota Fiscal" da devolução em SAPB1 (GAC-1226 fatia 2, spec §7.3): a nota que o CLIENTE emitiu é lançada no
/// SAP como nota de crédito de sequência externa (<see cref="SapSalesReturnDraftBuilder.BuildExternal"/>), sem NF-e
/// nossa — o add-on fiscal não a transmite (sondagem real, §4.1). O esboço baseado sai, o externo entra e é efetivado na
/// hora; só então <see cref="SalesReturnInformTaxDocumentService"/> grava a nota no Siagro.
/// </summary>
/// <remarks>
/// <para>
/// <b>Chamado com a trava de emissão do documento já tomada</b> (<see cref="SalesReturnInformTaxDocumentService.InformAsync"/>
/// a toma antes de ler o documento; é a mesma do "Transmitir"): o documento recebido foi lido sob a trava. Por isso as
/// exclusões de esboço daqui não passam por <see cref="SapSalesInvoiceDraftService.DeleteAsync"/>, que tomaria a trava de
/// novo numa conexão própria e se recusaria. A troca do esboço (sonda, DELETE, reconferência depois do DELETE, ponteiro
/// zerado numa gravação própria, criação incerta procurada antes de criar outra) é a mesma do "Transmitir" da devolução:
/// <see cref="SapSalesReturnDraftSwap"/>.
/// </para>
/// <para>Invariantes: nunca dois esboços vivos (apaga antes de criar, e só apaga esboço que a sonda do "Transmitir" —
/// <see cref="SapSalesInvoiceIssueService.FindExistingDocumentAsync"/> — devolve aberto e sem nota); nunca nota no
/// Siagro sem nota de crédito efetivada (lança antes de o chamador gravar); nunca uma segunda efetivação (a efetivação é
/// o núcleo guardado do "Transmitir", <see cref="SapSalesInvoiceIssueService.ConvertDraftAsync"/>).</para>
/// <para>
/// O esboço externo de uma tentativa anterior é reconhecido pela referência (<see cref="SapDocumentRequestLog.IsExternalReference"/>).
/// Os dados que ele leva (chave, data) não ficam guardados em lugar nenhum que se possa ler de volta, então uma nova
/// tentativa nunca o reaproveita: se ele não virou nota, é apagado e recriado com os dados digitados agora; se virou,
/// a nota é adotada quando número e série batem com os digitados, e recusada quando não.
/// </para>
/// </remarks>
public class SapSalesReturnTaxDocumentService(IUnitOfWork db, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapSalesInvoiceIssueService issue, ISalesInvoiceErpDraft basedDraft,
    TimeProvider clock, ILogger<SapSalesReturnTaxDocumentService> logger) : ISalesReturnErpTaxDocument
{
    public const string UnconfirmedMessage =
        "O SAP não confirmou o lançamento da nota do cliente. Aguarde alguns minutos e informe a nota de novo: o Siagro " +
        "confere no SAP antes de lançar outra vez.";

    public const string CreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da nota do cliente. Aguarde alguns minutos e informe a nota de novo.";

    public const string DeleteUnconfirmedMessage =
        "O SAP não respondeu ao apagar o esboço da nota de crédito. Aguarde alguns minutos e informe a nota de novo.";

    public const string SaveFailedMessage =
        "A nota de crédito foi lançada no SAP, mas o Siagro não conseguiu gravá-la na devolução. Informe a nota de novo " +
        "para concluir: a nota existente é adotada, sem lançar outra.";

    public const string CreditMemoMismatchMessage =
        "A nota de crédito já lançada no SAP para esta devolução é a NF {0} série {1}: informe essa nota, ou cancele a " +
        "nota de crédito no SAP.";

    public const string OriginNotIssuedMessage =
        "A venda de origem desta devolução não foi emitida pelo Siagro no SAP: lance a nota de crédito direto no SAP.";

    public const string BasedDraftNotRestoredSuffix = " A devolução ficou sem esboço da nota de crédito no SAP.";

    /// <summary>Em SAPB1 a nota informada vira nota de crédito no SAP: sai cancelando-a lá (spec §7.3).</summary>
    public bool AllowsRemoval => false;

    public async Task RegisterAsync(SalesInvoice returnInvoice, InformTaxDocumentRequest request, string userName)
    {
        // (1) Antes de tocar em qualquer coisa: ambiente do SAP diferente ou Service Layer sem configuração.
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // (2) O documento foi lido sob a trava (InformAsync): a situação conferida aqui não muda até o fim.
        EnsureState(returnInvoice);

        if (returnInvoice.SapDocEntry is { } docEntry)
        {
            // Nota de crédito já gravada na devolução: só pode ser a desta nota do cliente, efetivada numa tentativa
            // anterior cujo fim (gravar a nota no Siagro) falhou. Nada a lançar; o chamador grava a nota.
            await EnsureOwnCreditMemoAsync(returnInvoice, request, docEntry);
            // A pendência "informe de novo" sai junto com a nota que o chamador grava agora.
            ClearCustomerNotePendency(returnInvoice);
            return;
        }

        // Montagem antes de qualquer gravação no SAP: o que recusaria o esboço externo recusa com o baseado intacto.
        await db.Context.Entry(returnInvoice).Collection(i => i.Items).LoadAsync();
        var swap = Swap();
        var origin = await swap.IssuedOriginAsync(returnInvoice);
        var branch = await db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == returnInvoice.BranchCode);
        var reference = SapDocumentRequestLog.NewExternalReference();
        // DocDate = hoje (o lançamento no SAP); a emissão da nota do cliente vai no TaxDate (revisão final D1).
        var draft = SapSalesReturnDraftBuilder.BuildExternal(returnInvoice, origin, branch, request, reference,
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        await swap.AdoptPendingCreatedDraftAsync(returnInvoice);

        // (3)-(4a) Esboço atual (baseado, ou externo de uma tentativa anterior) sai do caminho pela troca comum ao
        // "Transmitir": nota que ele já virou é adotada ou recusa; aberto é apagado, com a nota procurada de novo depois.
        if (await swap.ReleaseCurrentDraftAsync(returnInvoice, userName) is { } previous)
        {
            // Externo: é a nota do cliente, adotada pelo próprio pedido incerto (ou por um pedido de adoção). Baseado:
            // recusa (AdoptAsync), com o ponteiro no esboço que virou a nota, para o Transmitir/sincronização.
            await AdoptAsync(returnInvoice, request, previous.DraftEntry, previous.Reference, previous.RequestKey,
                previous.Found, userName);
            return;
        }

        // (4b) Cria o externo e grava o ponteiro numa gravação própria: uma queda daqui em diante deixa o esboço visível
        // para a próxima tentativa e para a limpeza de órfãos.
        var draftEntry = await CreateExternalDraftAsync(returnInvoice, draft, reference, userName);

        // (5) Efetiva pelo núcleo guardado do "Transmitir" (sem a conferência da data: não há NF-e nossa a emitir).
        // Recusa definitiva: o esboço externo fica (a próxima tentativa o apaga e recria). Incerto: o pedido fica Unknown
        // no núcleo e a próxima tentativa procura a nota antes de qualquer gravação.
        var converted = await InformTextAsync(() => issue.ConvertDraftAsync(returnInvoice, draftEntry, reference, userName));

        // (6) Nota de crédito na devolução; (7) o chamador grava a nota informada.
        await StoreAsync(returnInvoice, converted.RequestKey, draftEntry, converted.Found, userName);
    }

    /// <summary>Resultado incerto no SAP na devolução do cliente: não há documento para "informar de novo".</summary>
    public const string CustomerReturnUnconfirmedMessage =
        "O SAP não confirmou o lançamento da nota de crédito da devolução do cliente. Nada foi gravado no Siagro: confira no SAP se a nota de crédito existe antes de registrar de novo.";

    public const string CustomerReturnSaveFailedMessage =
        "Não foi possível gravar a devolução do cliente depois de lançada no SAP. O Siagro tenta cancelar a nota de crédito: confira no SAP antes de registrar de novo.";

    public const string CustomerReturnAlreadyHasNoteMessage = "A devolução do cliente já tem nota no SAP.";

    /// <summary>
    /// Devolução do cliente (GAC-1226 parte B): lança a nota do cliente como nota de crédito externa, SEM esboço baseado
    /// (a devolução fiscal do cliente não tem esboço do Siagro nem, às vezes, venda de origem emitida por ele): cria o
    /// externo e o efetiva na hora. <b>Não abre, confirma nem desfaz transação e não toma a trava de emissão</b>: o
    /// documento só existe na transação de quem chama, que a desfaz e chama <see cref="CompensateNewAsync"/> se falhar.
    /// Os pedidos ao SAP seguem pelo <see cref="SapDocumentRequestLog"/> (conexão própria: sobrevivem ao desfazer e
    /// alimentam a limpeza de órfãos). Os <c>SaveChanges</c> daqui (ponteiro do esboço, nota) participam da transação do
    /// chamador. Recusa do SAP ao esboço sobe como está: nada é recriado.
    /// </summary>
    public async Task RegisterNewAsync(SalesInvoice returnInvoice, SalesInvoice? origin, InformTaxDocumentRequest request,
        string userName)
    {
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        if (returnInvoice.SapDraftEntry is not null || returnInvoice.SapDocEntry is not null)
            throw new DefaultException(CustomerReturnAlreadyHasNoteMessage);

        if (returnInvoice.Items.Count == 0)
            await db.Context.Entry(returnInvoice).Collection(i => i.Items).LoadAsync();
        var branch = await db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == returnInvoice.BranchCode);
        var reference = SapDocumentRequestLog.NewExternalReference();
        var draft = SapSalesReturnDraftBuilder.BuildExternal(returnInvoice, origin, branch, request, reference,
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        var draftEntry = await CreateExternalDraftAsync(returnInvoice, draft, reference, userName, restoreBased: false);
        var converted = await CustomerReturnTextAsync(
            () => issue.ConvertDraftAsync(returnInvoice, draftEntry, reference, userName));
        await StoreAsync(returnInvoice, converted.RequestKey, draftEntry, converted.Found, userName,
            CustomerReturnSaveFailedMessage);
    }

    /// <summary>
    /// Os textos do núcleo da efetivação (incerteza, sem esboço, esboço fechado fora) são de documento existente; na
    /// devolução do cliente o chamador desfaz o documento, então todos viram <see cref="CustomerReturnUnconfirmedMessage"/>.
    /// A recusa do SAP, com o motivo dele, passa como está.
    /// </summary>
    private async Task<T> CustomerReturnTextAsync<T>(Func<Task<T>> core)
    {
        try
        {
            return await core();
        }
        catch (DefaultException e) when (e.Message == SapSalesInvoiceIssueService.UnconfirmedMessage
                                         || e.Message == SapSalesInvoiceIssueService.ReturnNoDraftMessage
                                         || e.Message == SapInvoiceSyncService.DraftClosedOutsideMessage)
        {
            logger.LogWarning(e, "Efetivação da nota de crédito da devolução do cliente sem confirmação: {Reason}", e.Message);
            throw new DefaultException(CustomerReturnUnconfirmedMessage);
        }
    }

    /// <summary>
    /// Desfaz no SAP o que <see cref="RegisterNewAsync"/> deixou, pelo que o documento em memória guarda (a gravação do
    /// banco é desfeita por quem chama). Melhor esforço: nunca lança. Nota efetivada: é cancelada. Só o esboço: ANTES de
    /// apagar confere no SAP se ele já virou nota (apagar o esboço efetivado o SAP aceita e a nota ficaria viva, sem
    /// documento): achou a nota, cancela; esboço lido aberto, apaga; qualquer outra situação (leitura falhou, fechado
    /// sem nota achada) NÃO apaga e vai para o log, para conferência no SAP. Os pedidos ao SAP ficam registrados: o
    /// <c>DeleteDraft</c> bem-sucedido, ou o <c>CreateDraft</c> fechado com a nota, tiram o pedido da limpeza de órfãos;
    /// o que fica incerto continua candidato dela (que acha a nota e pede análise).
    /// </summary>
    public async Task CompensateNewAsync(SalesInvoice returnInvoice, string userName)
    {
        try
        {
            if (returnInvoice.SapDocEntry is { } docEntry)
            {
                string? reference = null;
                try
                {
                    // Só para fechar o pedido depois: a leitura falhar nunca impede o cancelamento.
                    if (returnInvoice.SapDraftEntry is { } entry)
                        reference = await log.FindDraftReferenceAsync(returnInvoice.Key, entry,
                            SapRequestDocumentType.SalesReturn);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Não foi possível ler a referência do esboço da devolução do cliente {Key}.",
                        returnInvoice.Key);
                }

                await CancelCreditMemoQuietlyAsync(returnInvoice, docEntry, returnInvoice.SapDraftEntry, reference);
            }
            else if (returnInvoice.SapDraftEntry is { } draftEntry)
            {
                await CompensateDraftAsync(returnInvoice, draftEntry, userName);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao desfazer no SAP a nota da devolução do cliente {Key}.", returnInvoice.Key);
        }
    }

    private async Task CompensateDraftAsync(SalesInvoice invoice, int draftEntry, string userName)
    {
        string? reference = null;
        SapDocumentResult? found;
        SapDraftState state = SapDraftState.NotFound;
        try
        {
            reference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry, SapRequestDocumentType.SalesReturn);
            found = (reference is null
                        ? null
                        : await sap.FindDocumentByReferenceAsync(SapMarketingDocument.CreditMemo, reference, invoice.CardCode))
                    ?? await issue.FindByDraftKeyAsync(invoice, draftEntry);
            if (found is null)
                state = await sap.GetDraftStateAsync(draftEntry);
        }
        catch (Exception e)
        {
            LogUncertainDraft(e, invoice, draftEntry);
            return;
        }

        if (found is not null)
        {
            await CancelCreditMemoQuietlyAsync(invoice, found.DocEntry, draftEntry, reference);
            return;
        }

        switch (state)
        {
            case SapDraftState.Open:
                await DeleteDraftQuietlyAsync(invoice, draftEntry, reference, userName);
                break;
            case SapDraftState.NotFound:
                break; // já não existe: nada a desfazer
            default:
                LogUncertainDraft(null, invoice, draftEntry);
                break;
        }
    }

    private void LogUncertainDraft(Exception? e, SalesInvoice invoice, int draftEntry) =>
        logger.LogError(e,
            "Esboço {DraftEntry} da devolução do cliente {Key} ficou no SAP com resultado incerto: confira no SAP se virou nota de crédito e cancele-a.",
            draftEntry, invoice.Key);

    private async Task<bool> CancelCreditMemoQuietlyAsync(SalesInvoice invoice, int docEntry, int? draftEntry, string? reference)
    {
        try
        {
            await sap.CancelDocumentAsync(SapMarketingDocument.CreditMemo, docEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Nota de crédito {DocEntry} da devolução do cliente {Key} ficou no SAP sem documento no Siagro: cancele-a no SAP.",
                docEntry, invoice.Key);
            return false;
        }

        // Cancelada: o pedido CreateDraft sai da limpeza de órfãos (ela veria a nota cancelada sem documento no Siagro).
        if (reference is null)
            return true;
        try
        {
            var create = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.CreateDraft,
                SapRequestDocumentType.SalesReturn, reference);
            if (create is not null)
                await log.CloseAsync(create.Key, SapRequestStatus.Succeeded, draftEntry, docEntry,
                    $"Nota de crédito {docEntry} cancelada ao desfazer a devolução do cliente.");
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível fechar o pedido do esboço {Reference} da devolução do cliente {Key}.",
                reference, invoice.Key);
        }

        return true;
    }

    private async Task DeleteDraftQuietlyAsync(SalesInvoice invoice, int draftEntry, string? reference, string userName)
    {
        Guid? requestKey = null;
        try
        {
            requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft,
                reference ?? SapDocumentRequestLog.NewReference(), userName, SapRequestDocumentType.SalesReturn);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível registrar a exclusão do esboço {DraftEntry} da devolução do cliente {Key}.",
                draftEntry, invoice.Key);
        }

        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Esboço {DraftEntry} da nota de crédito da devolução do cliente {Key} ficou no SAP sem documento no Siagro: apague-o no SAP.",
                draftEntry, invoice.Key);
            if (requestKey is { } failed)
                await CloseQuietlyAsync(failed, e is SapResultUnknownException ? SapRequestStatus.Unknown : SapRequestStatus.Failed,
                    draftEntry, error: e.Message);
            return;
        }

        // O SAP apaga até esboço efetivado: a efetivação incerta pode ter terminado entre a sonda e o DELETE. Reconfere;
        // só "nada achado" fecha o DeleteDraft como Succeeded (o que tira o CreateDraft da limpeza de órfãos).
        // (Efetivação que termine depois desta reconferência é residual aceito.)
        SapDocumentResult? appeared;
        try
        {
            appeared = (reference is null
                           ? null
                           : await sap.FindDocumentByReferenceAsync(SapMarketingDocument.CreditMemo, reference, invoice.CardCode))
                       ?? await issue.FindByDraftKeyAsync(invoice, draftEntry);
        }
        catch (Exception e)
        {
            LogUncertainDraft(e, invoice, draftEntry);
            if (requestKey is { } unsure)
                await CloseQuietlyAsync(unsure, SapRequestStatus.Unknown, draftEntry,
                    error: "Esboço apagado, mas a nota não pôde ser reconferida no SAP.");
            return;
        }

        if (appeared is not null)
        {
            var cancelled = await CancelCreditMemoQuietlyAsync(invoice, appeared.DocEntry, draftEntry, reference);
            if (requestKey is { } closing)
                await CloseQuietlyAsync(closing, cancelled ? SapRequestStatus.Succeeded : SapRequestStatus.Unknown, draftEntry,
                    appeared.DocEntry, cancelled ? null : $"O esboço virou a nota {appeared.DocEntry} antes de ser apagado.");
            return;
        }

        if (requestKey is { } ok)
            await CloseQuietlyAsync(ok, SapRequestStatus.Succeeded, draftEntry);
    }

    /// <summary>A troca de esboço comum ao "Transmitir" (<see cref="SapSalesReturnDraftSwap"/>), com os textos do "Informar".</summary>
    private SapSalesReturnDraftSwap Swap() =>
        new(db, sap, log, issue, basedDraft, clock, logger,
            new SapSalesReturnDraftSwap.Texts(UnconfirmedMessage, DeleteUnconfirmedMessage, CreateUnconfirmedMessage));

    /// <summary>
    /// O núcleo do "Transmitir" responde a incerteza mandando "Atualizar situação antes de transmitir de novo"; aqui a
    /// saída é informar de novo (a sonda adota a nota antes de qualquer gravação).
    /// </summary>
    private static async Task<T> InformTextAsync<T>(Func<Task<T>> core)
    {
        try
        {
            return await core();
        }
        catch (DefaultException e) when (e.Message == SapSalesInvoiceIssueService.UnconfirmedMessage)
        {
            throw new DefaultException(UnconfirmedMessage);
        }
    }

    private static void EnsureState(SalesInvoice invoice)
    {
        // GAC-1226 I3: a devolução fiscal sai pela nota do SAP (esboço baseado); a nota do cliente é da parte B.
        if (invoice.InvoiceType == SalesInvoiceType.FiscalReturn)
            throw new DefaultException(SalesReturnInformTaxDocumentService.FiscalReturnMessage);

        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(SalesReturnInformTaxDocumentService.NotConfirmedMessage);

        switch (SalesReturnTaxDocument.StateOf(invoice))
        {
            case SalesReturnTaxDocumentState.NotTracked:
                throw new DefaultException(SalesReturnInformTaxDocumentService.NotTrackedMessage);
            case SalesReturnTaxDocumentState.Informed:
                throw new DefaultException(SalesReturnInformTaxDocumentService.AlreadyInformedMessage);
            case SalesReturnTaxDocumentState.Issued:
                throw new DefaultException(SalesReturnInformTaxDocumentService.IssuedMessage);
            case SalesReturnTaxDocumentState.Processing:
                throw new DefaultException(SalesReturnInformTaxDocumentService.ProcessingMessage);
        }
    }

    /// <summary>
    /// <c>SapDocEntry</c> já gravado: aceita só a nota de crédito do esboço EXTERNO atual, achada pela referência dele ou,
    /// com o <c>Comments</c> editado no SAP, pelo <c>ORIN.draftKey</c> do esboço (revisão final B-M4, como o resto do
    /// código), com o mesmo DocEntry e o número/série digitados. Qualquer outra coisa (a NF-e própria transmitida) recusa.
    /// </summary>
    private async Task EnsureOwnCreditMemoAsync(SalesInvoice invoice, InformTaxDocumentRequest request, int docEntry)
    {
        var draft = invoice.SapDraftEntry;
        var reference = draft is not null
            ? await log.FindDraftReferenceAsync(invoice.Key, draft.Value, SapRequestDocumentType.SalesReturn)
            : null;
        if (!SapDocumentRequestLog.IsExternalReference(reference))
            throw new DefaultException(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        SapDocumentResult? found;
        try
        {
            found = await sap.FindDocumentByReferenceAsync(SapMarketingDocument.CreditMemo, reference!, invoice.CardCode)
                    ?? await issue.FindByDraftKeyAsync(invoice, draft!.Value);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a nota de crédito {DocEntry} da devolução {Key}.", docEntry, invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (found is null || found.DocEntry != docEntry)
            throw new DefaultException(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        EnsureMatches(found, request);
    }

    /// <summary>
    /// O esboço atual já virou nota de crédito. Só a do esboço EXTERNO com o número/série digitados é adotada (a
    /// efetivação de uma tentativa anterior cujo fim falhou); a do esboço baseado é a NF-e própria e recusa.
    /// </summary>
    private async Task AdoptAsync(SalesInvoice invoice, InformTaxDocumentRequest request, int draftEntry,
        string? reference, Guid? requestKey, SapDocumentResult found, string userName)
    {
        if (!SapDocumentRequestLog.IsExternalReference(reference))
        {
            logger.LogError("Esboço {DraftEntry} da devolução {Key} já virou a nota de crédito {DocEntry}: nada informado.",
                draftEntry, invoice.Key, found.DocEntry);
            throw new DefaultException(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);
        }

        EnsureMatches(found, request);

        requestKey ??= await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference!, userName,
            SapRequestDocumentType.SalesReturn);
        await StoreAsync(invoice, requestKey.Value, draftEntry, found, userName);
    }

    private static void EnsureMatches(SapDocumentResult found, InformTaxDocumentRequest request)
    {
        var sameNumber = found.SequenceSerial is { } serial && int.TryParse(request.Number, out var number) && serial == number;
        var sameSeries = int.TryParse(found.SeriesString, out var sapSeries) && int.TryParse(request.Series, out var series)
                         && sapSeries == series;
        if (!sameNumber || !sameSeries)
            throw new DefaultException(string.Format(CreditMemoMismatchMessage, found.SequenceSerial, found.SeriesString));
    }

    /// <summary>
    /// Cria o esboço externo. Recusa do SAP: o baseado é recriado (melhor esforço) e o erro sobe — a devolução segue com
    /// nota pendente. Sem resposta: o esboço é procurado pela referência; não achado, o pedido fica incerto e NADA é
    /// recriado (o externo ainda pode aparecer: dois esboços vivos), e a próxima tentativa o procura antes de criar.
    /// </summary>
    private async Task<int> CreateExternalDraftAsync(SalesInvoice invoice, SapDraftRequest draft, string reference,
        string userName, bool restoreBased = true)
    {
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, reference, userName,
            SapRequestDocumentType.SalesReturn);

        SapDocumentResult created;
        try
        {
            created = await sap.CreateDraftAsync(draft);
        }
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço externo {Reference}; procurando.", reference);
            created = await FindCreatedAsync(invoice, requestKey, reference)
                      ?? throw new DefaultException(restoreBased ? CreateUnconfirmedMessage : CustomerReturnUnconfirmedMessage);
        }
        catch (Exception e)
        {
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, error: e.Message);
            // Devolução do cliente: não houve esboço baseado a restaurar.
            if (!restoreBased)
                throw;
            var restored = await RestoreBasedDraftAsync(invoice, userName);
            if (restored || e is not DefaultException)
                throw;
            throw new DefaultException(e.Message + BasedDraftNotRestoredSuffix);
        }

        invoice.SapDraftEntry = created.DocEntry;
        if (!restoreBased)
        {
            // Como a parte A (SapSalesInvoiceDraftService): o CFOP que o SAP decidiu volta para a linha, na mesma ordem.
            var items = invoice.Items.ToList();
            for (var i = 0; i < Math.Min(items.Count, created.DocumentLines.Count); i++)
                if (!string.IsNullOrWhiteSpace(created.DocumentLines[i].CFOPCode))
                    items[i].Cfop = created.DocumentLines[i].CFOPCode;
        }
        await db.SaveChangesAsync();
        // Estrito: é por esta linha que a efetivação e as próximas tentativas acham a referência do esboço.
        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, draftEntry: created.DocEntry);
        return created.DocEntry;
    }

    private async Task<SapDocumentResult?> FindCreatedAsync(SalesInvoice invoice, Guid requestKey, string reference)
    {
        SapDocumentResult? found = null;
        string? error = null;
        try
        {
            found = await sap.FindDraftByReferenceAsync(reference, invoice.CardCode, SapMarketingDocument.CreditMemo);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar o esboço externo {Reference} da devolução {Key}.", reference, invoice.Key);
            error = e.Message;
        }

        if (found is null)
            // Unknown, não Failed: um POST lento ainda pode criar o esboço depois desta busca.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown,
                error: error is null ? CreateUnconfirmedMessage : $"{CreateUnconfirmedMessage} ({error})");
        return found;
    }

    /// <summary>Recria o esboço baseado (o da NF-e própria) depois de apagá-lo para nada; falha só vai para o log.</summary>
    private async Task<bool> RestoreBasedDraftAsync(SalesInvoice invoice, string userName)
    {
        try
        {
            await basedDraft.CreateAsync(invoice, userName);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço externo recusado e o baseado da devolução {Key} não foi recriado.", invoice.Key);
        }

        return invoice.SapDraftEntry is not null;
    }

    /// <summary>Grava a nota de crédito na devolução numa gravação própria (o "Transmitir" passa a recusá-la).</summary>
    private async Task StoreAsync(SalesInvoice invoice, Guid requestKey, int draftEntry, SapDocumentResult found,
        string userName, string saveFailedMessage = SaveFailedMessage)
    {
        invoice.SapDocEntry = found.DocEntry;
        invoice.SapDocNum = found.DocNum;
        if (invoice.SapCancelPending && SapInvoiceSyncService.IsDraftPendency(invoice.SapCancelPendingReason))
        {
            invoice.SapCancelPending = false;
            invoice.SapCancelPendingReason = null;
            invoice.SapCancelDetectedAt = null;
        }
        ClearCustomerNotePendency(invoice);
        invoice.UpdatedBy = userName;
        invoice.UpdatedAt = DateTime.Now;

        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            // A nota existe no SAP e a devolução não a tem: o pedido fica Unknown com a nota, e a próxima tentativa a acha
            // pela referência e a adota — nunca efetiva de novo.
            logger.LogError(e, "Nota de crédito {DocEntry} lançada no SAP, mas a devolução {Key} não foi gravada.",
                found.DocEntry, invoice.Key);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry, found.DocEntry,
                $"{saveFailedMessage} ({e.Message})");
            throw new DefaultException(saveFailedMessage);
        }

        await CloseQuietlyAsync(requestKey, SapRequestStatus.Succeeded, draftEntry, found.DocEntry);
    }

    /// <summary>
    /// A nota do cliente informada de novo resolve a pendência "lançada no SAP, mas não concluída no Siagro" que a
    /// sincronização marca (<see cref="SapInvoiceSyncService.IncompleteCustomerNoteMessage"/>): ela sai aqui, sem esperar a
    /// próxima rodada. Só altera a entidade; quem grava é quem chama.
    /// </summary>
    private static void ClearCustomerNotePendency(SalesInvoice invoice)
    {
        if (!invoice.SapCancelPending
            || invoice.SapCancelPendingReason != SapInvoiceSyncService.IncompleteCustomerNoteMessage)
            return;

        invoice.SapCancelPending = false;
        invoice.SapCancelPendingReason = null;
        invoice.SapCancelDetectedAt = null;
    }

    private async Task CloseQuietlyAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null,
        int? docEntry = null, string? error = null)
    {
        try
        {
            await log.CloseAsync(requestKey, status, draftEntry, docEntry, error);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível atualizar o pedido {RequestKey} ao SAP para {Status}.", requestKey, status);
        }
    }
}
