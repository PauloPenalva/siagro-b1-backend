using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Troca do esboço de nota de crédito da devolução em SAPB1 (GAC-1226 fatia 2): a máquina que o "Informar Nota Fiscal"
/// (<see cref="SapSalesReturnTaxDocumentService"/>, esboço baseado → externo) e o "Transmitir NF-e" da devolução
/// (<see cref="SapSalesInvoiceIssueService"/>, esboço de outro dia, externo ou sumido → baseado de hoje; revisão final D1)
/// usam do mesmo jeito. Um lugar só para as regras que não podem divergir entre as duas entradas.
/// </summary>
/// <remarks>
/// <para>
/// <b>Chamada com a trava de emissão do documento já tomada</b> pela entrada (<c>nfe:{Key}</c>, a mesma do "Transmitir"),
/// e com o documento lido sob ela. Por isso as exclusões daqui não passam por <see cref="SapSalesInvoiceDraftService.DeleteAsync"/>,
/// que tomaria a trava de novo numa conexão própria e se recusaria.
/// </para>
/// <para>Invariantes: nunca dois esboços vivos (o esboço atual sai — com o ponteiro zerado numa gravação própria — antes de
/// qualquer criação, e a criação incerta de uma tentativa anterior é procurada antes de criar outro); só se apaga esboço
/// que a sonda do "Transmitir" (<see cref="SapSalesInvoiceIssueService.FindExistingDocumentAsync"/>) devolve aberto e sem
/// nota; depois de TODO DELETE a nota é procurada de novo (referência e draftKey), porque o SAP apaga até esboço já
/// efetivado — esboço que virou nota de crédito é devolvido para a entrada ADOTAR (ou recusar), nunca recriado.</para>
/// <para>Os textos de "sem resposta" são os da entrada (<see cref="Texts"/>): o "Informar" manda informar de novo, o
/// "Transmitir" manda transmitir de novo.</para>
/// </remarks>
public sealed class SapSalesReturnDraftSwap(IUnitOfWork db, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapSalesInvoiceIssueService issue, ISalesInvoiceErpDraft? basedDraft, TimeProvider clock, ILogger logger,
    SapSalesReturnDraftSwap.Texts texts)
{
    /// <param name="Unconfirmed">Sonda ou busca sem resposta (a do núcleo do "Transmitir" é trocada por esta).</param>
    /// <param name="DeleteUnconfirmed">Exclusão do esboço sem resposta.</param>
    /// <param name="CreateUnconfirmed">Criação de uma tentativa anterior sem resposta e ainda não achada.</param>
    public sealed record Texts(string Unconfirmed, string DeleteUnconfirmed, string CreateUnconfirmed);

    /// <summary>Esboço atual: o DocEntry, a referência do pedido que o criou e o resultado da sonda.</summary>
    /// <param name="Existing">Nulo: esboço lido ABERTO pelo DocEntry, sem a referência do pedido que o criou (a sonda pelas
    /// referências não roda).</param>
    internal sealed record CurrentDraft(int DraftEntry, string? Reference, SapSalesInvoiceIssueService.ExistingDocument? Existing);

    /// <summary>O esboço atual já tinha virado nota de crédito: a entrada adota (ou recusa) — nada foi recriado.</summary>
    /// <param name="RequestKey">Pedido de efetivação incerto que a nota resolve, quando houver.</param>
    internal sealed record ConvertedDraft(int DraftEntry, string? Reference, Guid? RequestKey, SapDocumentResult Found);

    private const SapRequestDocumentType ReturnType = SapRequestDocumentType.SalesReturn;

    /// <summary>
    /// Esboço criado por uma tentativa anterior sem resposta (último pedido <c>CreateDraft</c> pendente/incerto, sem o
    /// ponteiro na devolução) — o externo do "Informar" ou o baseado do "Transmitir": procurado pela referência ANTES de
    /// criar outro. Achado, vira o esboço atual (a sequência o trata como qualquer esboço anterior); não achado, só segue
    /// passado o tempo mínimo.
    /// </summary>
    internal async Task AdoptPendingCreatedDraftAsync(SalesInvoice invoice)
    {
        if (invoice.SapDraftEntry is not null)
            return;

        var last = await log.LastAsync(invoice.Key, SapRequestOperation.CreateDraft, ReturnType);
        if (last is null || last.Status is not (SapRequestStatus.Pending or SapRequestStatus.Unknown))
            return;

        SapDocumentResult? found;
        try
        {
            found = await sap.FindDraftByReferenceAsync(last.Reference, invoice.CardCode, SapMarketingDocument.CreditMemo);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar o esboço {Reference} da devolução {Key}.", last.Reference, invoice.Key);
            throw new DefaultException(texts.CreateUnconfirmed);
        }

        if (found is null)
        {
            if (!SapSalesInvoiceDraftService.HasSettled(last, clock))
                throw new DefaultException(texts.CreateUnconfirmed);
            return;
        }

        logger.LogWarning("Esboço {DraftEntry} da devolução {Key} (pedido incerto {Reference}) adotado antes de criar outro.",
            found.DocEntry, invoice.Key, last.Reference);
        invoice.SapDraftEntry = found.DocEntry;
        await db.SaveChangesAsync();
        await log.CloseAsync(last.Key, SapRequestStatus.Succeeded, draftEntry: found.DocEntry);
    }

    /// <summary>
    /// A sonda do "Transmitir" sobre o esboço atual (o documento precisa ter <c>SapDraftEntry</c>). Sem a referência do
    /// pedido que o criou (não deveria acontecer), só a situação pelo DocEntry decide: fechado recusa ("fechado fora do
    /// Siagro"), aberto devolve <see cref="CurrentDraft.Existing"/> nulo, inexistente devolve o estado.
    /// </summary>
    internal async Task<CurrentDraft> ProbeCurrentAsync(SalesInvoice invoice)
    {
        var draftEntry = invoice.SapDraftEntry
                         ?? throw new InvalidOperationException("A devolução não tem esboço para sondar.");
        var reference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry, ReturnType);

        if (reference is not null)
            return new CurrentDraft(draftEntry, reference,
                await WithTextsAsync(() => issue.FindExistingDocumentAsync(invoice, draftEntry, reference)));

        SapDraftState state;
        try
        {
            state = await sap.GetDraftStateAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler a situação do esboço {DraftEntry} da devolução {Key}.", draftEntry, invoice.Key);
            throw new DefaultException(texts.Unconfirmed);
        }

        if (state == SapDraftState.Closed)
            throw new DefaultException(SapInvoiceSyncService.DraftClosedOutsideMessage);
        return new CurrentDraft(draftEntry, null,
            state == SapDraftState.Open ? null : new SapSalesInvoiceIssueService.ExistingDocument(null, null, state));
    }

    /// <summary>
    /// <see cref="ProbeCurrentAsync"/> e <see cref="ReleaseProbedAsync"/> juntos: tira o esboço atual do caminho. Sem
    /// esboço, nada.
    /// </summary>
    internal async Task<ConvertedDraft?> ReleaseCurrentDraftAsync(SalesInvoice invoice, string userName) =>
        invoice.SapDraftEntry is null ? null : await ReleaseProbedAsync(invoice, await ProbeCurrentAsync(invoice), userName);

    /// <summary>
    /// Tira o esboço sondado do caminho: nota achada pela sonda → devolvida (nada apagado); aberto (ou sem referência,
    /// lido aberto) → apagado, com a nota procurada de novo depois do DELETE (aparecida → devolvida, o ponteiro continua no
    /// esboço que virou a nota); inexistente → nada a apagar. Sem nota, o ponteiro é zerado numa gravação própria — uma
    /// queda daqui em diante deixa a devolução sem esboço, estado que as duas entradas sabem continuar.
    /// </summary>
    internal async Task<ConvertedDraft?> ReleaseProbedAsync(SalesInvoice invoice, CurrentDraft current, string userName)
    {
        var (draftEntry, reference, existing) = current;

        if (existing?.Found is { } found)
            return new ConvertedDraft(draftEntry, reference, existing.RequestKey, found);

        if (existing is null || existing.DraftState == SapDraftState.Open)
        {
            var deleteKey = await DeleteDraftAsync(invoice, draftEntry, reference, userName);

            // Depois de TODA exclusão a nota é procurada de novo (o SAP apaga até esboço efetivado): a efetivação pode ter
            // terminado entre a sonda e o DELETE. Mesmo cuidado de SapSalesInvoiceDraftService.DeleteAsync — efetivação
            // incerta superada só pelo tempo mínimo: referência e draftKey; senão, o draftKey.
            var settled = existing?.SettledUncertain;
            var appeared = await ConvertedMeanwhileAsync(invoice, deleteKey, draftEntry, settled);
            if (appeared is not null)
                return new ConvertedDraft(draftEntry, reference, settled?.Key, appeared);

            if (settled is not null)
                await CloseQuietlyAsync(settled.Key, SapRequestStatus.Failed, draftEntry,
                    error: $"Esboço {draftEntry} apagado no SAP ainda aberto: a efetivação não aconteceu.");

            await CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, draftEntry);
        }

        invoice.SapDraftEntry = null;
        // A pendência do esboço (sumido / fechado fora do Siagro) era sobre o esboço que acabou de sair: fica velha se a
        // entrada falhar depois daqui (revisão final B-M5). Outra pendência do documento fica.
        if (invoice.SapCancelPending && SapInvoiceSyncService.IsDraftPendency(invoice.SapCancelPendingReason))
        {
            invoice.SapCancelPending = false;
            invoice.SapCancelPendingReason = null;
            invoice.SapCancelDetectedAt = null;
        }

        await db.SaveChangesAsync();
        return null;
    }

    private SapSalesInvoiceDraftService Drafts => basedDraft as SapSalesInvoiceDraftService
        ?? throw new InvalidOperationException("O esboço baseado da devolução só é criado pelo SapSalesInvoiceDraftService (SAPB1).");

    /// <summary>
    /// Monta o esboço baseado de hoje SEM gravar nada no SAP (rodada residual R1): as leituras do INV1 e as recusas da
    /// montagem (sequência da filial, linha da nota não achada ou ambígua, natureza) acontecem com o esboço antigo intacto.
    /// Fora de escopo para o esboço (as pré-condições da entrada já o excluem): "não tem esboço".
    /// </summary>
    internal async Task<SapSalesInvoiceDraftService.PreparedDraft> PrepareBasedDraftAsync(SalesInvoice invoice,
        DateOnly documentDate) =>
        await Drafts.PrepareDatedReturnDraftAsync(invoice, documentDate)
        ?? throw new DefaultException(SapSalesInvoiceIssueService.ReturnNoDraftMessage);

    /// <summary>
    /// Cria no SAP o esboço montado por <see cref="PrepareBasedDraftAsync"/> na devolução sem esboço, com o ponteiro gravado
    /// numa gravação própria. Devolve o DocEntry e a referência (datada).
    /// </summary>
    internal async Task<(int DraftEntry, string Reference)> CreateBasedDraftAsync(SalesInvoice invoice, string userName,
        SapSalesInvoiceDraftService.PreparedDraft prepared)
    {
        await Drafts.CreatePreparedReturnDraftAsync(invoice, prepared, userName);

        // Fora de escopo para o esboço (as pré-condições da entrada já o excluem): nada criado.
        var draftEntry = invoice.SapDraftEntry
                         ?? throw new DefaultException(SapSalesInvoiceIssueService.ReturnNoDraftMessage);
        var reference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry, ReturnType)
                        ?? throw new DefaultException(SapSalesInvoiceIssueService.ReturnNoDraftMessage);
        return (draftEntry, reference);
    }

    /// <summary>
    /// Venda de origem emitida pelo Siagro no SAP (esboço e nota): a única que tem nota a acompanhar em SAPB1, e a base de
    /// todo esboço baseado. Conferida antes de qualquer gravação no SAP.
    /// </summary>
    internal async Task<SalesInvoice> IssuedOriginAsync(SalesInvoice returnInvoice)
    {
        var origin = returnInvoice.SalesInvoiceOriginKey is { } originKey
            ? await db.Context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == originKey)
            : null;
        return origin is { SapDraftEntry: not null, SapDocEntry: not null }
            ? origin
            : throw new DefaultException(SapSalesReturnTaxDocumentService.OriginNotIssuedMessage);
    }

    /// <summary>O núcleo do "Transmitir" responde a incerteza com o texto dele; aqui vale o da entrada.</summary>
    private async Task<T> WithTextsAsync<T>(Func<Task<T>> core)
    {
        try
        {
            return await core();
        }
        catch (DefaultException e) when (e.Message == SapSalesInvoiceIssueService.UnconfirmedMessage)
        {
            throw new DefaultException(texts.Unconfirmed);
        }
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
            appeared = await WithTextsAsync(() => settled is not null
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
            reference ?? SapDocumentRequestLog.NewReference(), userName, ReturnType);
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
            throw new DefaultException(texts.DeleteUnconfirmed);
        }
        catch (Exception e)
        {
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, error: e.Message);
            throw;
        }

        return requestKey;
    }

    private async Task CloseQuietlyAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null,
        string? error = null)
    {
        try
        {
            await log.CloseAsync(requestKey, status, draftEntry, error: error);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível atualizar o pedido {RequestKey} ao SAP para {Status}.", requestKey, status);
        }
    }
}
