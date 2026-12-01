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
/// novo numa conexão própria e se recusaria.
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
        var origin = await IssuedOriginAsync(returnInvoice);
        var branch = await db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == returnInvoice.BranchCode);
        var reference = SapDocumentRequestLog.NewExternalReference();
        var draft = SapSalesReturnDraftBuilder.BuildExternal(returnInvoice, origin, branch, request, reference);

        await AdoptPendingExternalDraftAsync(returnInvoice, userName);

        // (3) Esboço atual (baseado, ou externo de uma tentativa anterior): nota que ele já virou é adotada ou recusa.
        if (returnInvoice.SapDraftEntry is { } current)
        {
            var currentReference = await log.FindDraftReferenceAsync(returnInvoice.Key, current, SapRequestDocumentType.SalesReturn);
            var existing = await ProbeAsync(returnInvoice, current, currentReference);

            if (existing?.Found is { } found)
            {
                await AdoptAsync(returnInvoice, request, current, currentReference, existing.RequestKey, found, userName);
                return;
            }

            // (4a) Apaga: aberto, ou que a sonda não pôde ler pela falta da referência (lido como aberto pelo DocEntry).
            if (existing is null || existing.DraftState == SapDraftState.Open)
            {
                var deleteKey = await DeleteDraftAsync(returnInvoice, current, currentReference, userName);

                // Depois de TODA exclusão a nota é procurada de novo (o SAP apaga até esboço efetivado): a efetivação pode
                // ter terminado entre a sonda e o DELETE. Mesmo cuidado de SapSalesInvoiceDraftService.DeleteAsync —
                // efetivação incerta superada só pelo tempo mínimo: referência e draftKey; senão, o draftKey.
                var settled = existing?.SettledUncertain;
                var appeared = await ConvertedMeanwhileAsync(returnInvoice, deleteKey, current, settled);
                if (appeared is not null)
                {
                    // Externo: é a nota do cliente, adotada pelo próprio pedido incerto (ou por um pedido de adoção).
                    // Baseado: recusa (AdoptAsync), com o ponteiro no esboço que virou a nota, para o Transmitir/sincronização.
                    await AdoptAsync(returnInvoice, request, current, currentReference, settled?.Key, appeared, userName);
                    return;
                }

                if (settled is not null)
                    await CloseQuietlyAsync(settled.Key, SapRequestStatus.Failed, current,
                        error: $"Esboço {current} apagado no SAP ainda aberto: a efetivação não aconteceu.");

                await CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, current);
            }

            returnInvoice.SapDraftEntry = null;
            await db.SaveChangesAsync();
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
    /// <c>SapDocEntry</c> já gravado: aceita só a nota de crédito do esboço EXTERNO atual, achada pela referência dele,
    /// com o mesmo DocEntry e o número/série digitados. Qualquer outra coisa (a NF-e própria transmitida) recusa.
    /// </summary>
    private async Task EnsureOwnCreditMemoAsync(SalesInvoice invoice, InformTaxDocumentRequest request, int docEntry)
    {
        var reference = invoice.SapDraftEntry is { } draft
            ? await log.FindDraftReferenceAsync(invoice.Key, draft, SapRequestDocumentType.SalesReturn)
            : null;
        if (!SapDocumentRequestLog.IsExternalReference(reference))
            throw new DefaultException(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        SapDocumentResult? found;
        try
        {
            found = await sap.FindDocumentByReferenceAsync(SapMarketingDocument.CreditMemo, reference!, invoice.CardCode);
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
    /// Esboço externo criado por uma tentativa anterior sem resposta (pedido <c>CreateDraft</c> pendente/incerto, sem o
    /// ponteiro na devolução): procurado pela referência ANTES de criar outro. Achado, vira o esboço atual (e a sequência
    /// o trata como qualquer esboço anterior); não achado, só segue passado o tempo mínimo.
    /// </summary>
    private async Task AdoptPendingExternalDraftAsync(SalesInvoice invoice, string userName)
    {
        if (invoice.SapDraftEntry is not null)
            return;

        var last = await log.LastAsync(invoice.Key, SapRequestOperation.CreateDraft, SapRequestDocumentType.SalesReturn);
        if (last is null || last.Status is not (SapRequestStatus.Pending or SapRequestStatus.Unknown)
            || !SapDocumentRequestLog.IsExternalReference(last.Reference))
            return;

        SapDocumentResult? found;
        try
        {
            found = await sap.FindDraftByReferenceAsync(last.Reference, invoice.CardCode, SapMarketingDocument.CreditMemo);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar o esboço {Reference} da devolução {Key}.", last.Reference, invoice.Key);
            throw new DefaultException(CreateUnconfirmedMessage);
        }

        if (found is null)
        {
            if (!SapSalesInvoiceDraftService.HasSettled(last, clock))
                throw new DefaultException(CreateUnconfirmedMessage);
            return;
        }

        logger.LogWarning("Esboço {DraftEntry} da devolução {Key} (pedido incerto {Reference}) adotado antes de criar outro.",
            found.DocEntry, invoice.Key, last.Reference);
        invoice.SapDraftEntry = found.DocEntry;
        await db.SaveChangesAsync();
        await log.CloseAsync(last.Key, SapRequestStatus.Succeeded, draftEntry: found.DocEntry);
    }

    /// <summary>
    /// A sonda do "Transmitir" sobre o esboço atual. Sem a referência do pedido que o criou (não deveria acontecer), a
    /// sonda pelas referências não roda: só o draftKey e a situação pelo DocEntry decidem.
    /// </summary>
    private async Task<SapSalesInvoiceIssueService.ExistingDocument?> ProbeAsync(SalesInvoice invoice, int draftEntry,
        string? reference)
    {
        if (reference is not null)
            return await InformTextAsync(() => issue.FindExistingDocumentAsync(invoice, draftEntry, reference));

        SapDraftState state;
        try
        {
            state = await sap.GetDraftStateAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler a situação do esboço {DraftEntry} da devolução {Key}.", draftEntry, invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (state == SapDraftState.Closed)
            throw new DefaultException(SapInvoiceSyncService.DraftClosedOutsideMessage);
        return state == SapDraftState.Open ? null : new SapSalesInvoiceIssueService.ExistingDocument(null, null, state);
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
    /// Nota aparecida depois do DELETE: com efetivação incerta superada (<paramref name="settled"/>), pelas fontes da sonda
    /// (<see cref="SapSalesInvoiceIssueService.FindAfterDeleteAsync"/>); sem ela, pelo draftKey
    /// (<see cref="SapSalesInvoiceIssueService.FindByDraftKeyAfterDeleteAsync"/>), como a venda depois de todo DELETE. Achou →
    /// pedido de exclusão <c>Failed</c> ("já tinha virado a nota"); a busca falhou → exclusão <c>Unknown</c> e "não confirmou".
    /// </summary>
    private async Task<SapDocumentResult?> ConvertedMeanwhileAsync(SalesInvoice invoice, Guid deleteKey, int draftEntry,
        SapDocumentRequest? settled)
    {
        SapDocumentResult? appeared;
        try
        {
            appeared = await InformTextAsync(() => settled is not null
                ? issue.FindAfterDeleteAsync(invoice, draftEntry, settled.Reference)
                : issue.FindByDraftKeyAfterDeleteAsync(invoice, draftEntry));
        }
        catch (DefaultException e)
        {
            await CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry,
                error: $"{e.Message} (busca da nota depois da exclusão falhou)");
            throw;
        }

        if (appeared is not null)
        {
            logger.LogError("Esboço {DraftEntry} da devolução {Key} já tinha virado a nota de crédito {DocEntry} antes da exclusão.",
                draftEntry, invoice.Key, appeared.DocEntry);
            await CloseQuietlyAsync(deleteKey, SapRequestStatus.Failed, draftEntry,
                error: $"O esboço {draftEntry} já tinha virado a nota {appeared.DocEntry} no SAP antes da exclusão.");
        }

        return appeared;
    }

    /// <summary>Apaga o esboço; quem chama fecha o pedido devolvido (<c>Succeeded</c>, ou <c>Failed</c> se a nota apareceu).</summary>
    private async Task<Guid> DeleteDraftAsync(SalesInvoice invoice, int draftEntry, string? reference, string userName)
    {
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft,
            reference ?? SapDocumentRequestLog.NewReference(), userName, SapRequestDocumentType.SalesReturn);
        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (SapResultUnknownException e)
        {
            // Apagado ou não: a próxima tentativa lê a situação pelo DocEntry (inexistente segue; aberto apaga de novo).
            logger.LogWarning(e, "Resultado desconhecido ao apagar o esboço {DraftEntry} da devolução {Key}.", draftEntry,
                invoice.Key);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry, error: e.Message);
            throw new DefaultException(DeleteUnconfirmedMessage);
        }
        catch (Exception e)
        {
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, error: e.Message);
            throw;
        }

        return requestKey;
    }

    /// <summary>
    /// Cria o esboço externo. Recusa do SAP: o baseado é recriado (melhor esforço) e o erro sobe — a devolução segue com
    /// nota pendente. Sem resposta: o esboço é procurado pela referência; não achado, o pedido fica incerto e NADA é
    /// recriado (o externo ainda pode aparecer: dois esboços vivos), e a próxima tentativa o procura antes de criar.
    /// </summary>
    private async Task<int> CreateExternalDraftAsync(SalesInvoice invoice, SapDraftRequest draft, string reference,
        string userName)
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
                      ?? throw new DefaultException(CreateUnconfirmedMessage);
        }
        catch (Exception e)
        {
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, error: e.Message);
            var restored = await RestoreBasedDraftAsync(invoice, userName);
            if (restored || e is not DefaultException)
                throw;
            throw new DefaultException(e.Message + BasedDraftNotRestoredSuffix);
        }

        invoice.SapDraftEntry = created.DocEntry;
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
        string userName)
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
                $"{SaveFailedMessage} ({e.Message})");
            throw new DefaultException(SaveFailedMessage);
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

    /// <summary>Venda de origem emitida pelo Siagro no SAP (esboço e nota): a única que tem nota a acompanhar em SAPB1.</summary>
    private async Task<SalesInvoice> IssuedOriginAsync(SalesInvoice returnInvoice)
    {
        var origin = returnInvoice.SalesInvoiceOriginKey is { } originKey
            ? await db.Context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == originKey)
            : null;
        return origin is { SapDraftEntry: not null, SapDocEntry: not null }
            ? origin
            : throw new DefaultException(OriginNotIssuedMessage);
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
