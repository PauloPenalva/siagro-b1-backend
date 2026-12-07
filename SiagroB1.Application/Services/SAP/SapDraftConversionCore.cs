using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// O que o núcleo da efetivação precisa saber do documento do Siagro — nada de <c>SalesInvoice</c>.
/// </summary>
/// <param name="DocumentKey">Chave do documento no Siagro: a dos pedidos do registro e dos logs.</param>
/// <param name="CardCode">Parceiro da nota no SAP: a busca pela referência filtra por ele.</param>
/// <param name="Kind">Em que entidade/tabela do SAP o documento nasce; o tipo dos pedidos é
/// <see cref="SapDocumentRequestLog.TypeOf(SapMarketingDocument)"/> dele.</param>
/// <param name="NoDraftMessage">Recusa quando o esboço não existe no SAP (o texto muda com o tipo do documento).</param>
/// <param name="UnconfirmedMessage">Recusa quando o SAP não confirmou (falha de leitura, resultado desconhecido).</param>
/// <param name="BusinessErrorOnly">O pedido incerto grava só <paramref name="UnconfirmedMessage"/>, sem o texto técnico da
/// exceção (a nota de entrada, revisão final BR-C1b: a faixa do documento nunca mostra texto técnico). A venda e a
/// devolução continuam como antes.</param>
internal sealed record SapDraftTarget(Guid DocumentKey, string? CardCode, SapMarketingDocument Kind,
    string NoDraftMessage, string UnconfirmedMessage, bool BusinessErrorOnly = false);

/// <summary>
/// Núcleo guardado de efetivar o esboço em nota no SAP e de adotar a nota que já existe (GAC-1226), extraído de
/// <see cref="SapSalesInvoiceIssueService"/> para servir à venda, à devolução e à nota de entrada de terceiro. As
/// proteções (conferidas no SAP real) estão descritas nos comentários de <see cref="SapSalesInvoiceIssueService"/>:
/// nunca efetivar duas vezes, adotar a nota de uma tentativa anterior, nota pelo <c>draftKey</c> e esboço lido como
/// ABERTO imediatamente antes de toda efetivação, pedido incerto só superado pelo tempo mínimo.
/// <para>
/// Não grava nada no documento do Siagro: quem chama grava a nota e fecha o pedido devolvido. Chamado com a trava de
/// emissão do documento tomada.
/// </para>
/// </summary>
internal sealed class SapDraftConversionCore(ISapServiceLayerClient sap, SapDocumentRequestLog log, TimeProvider clock,
    ILogger logger, SapInvoiceDraftKeyLookup? draftKeyLookup)
{
    /// <summary>
    /// Nota que existe (ou pode existir) no SAP para o esboço, sem efetivar nada: a de uma tentativa anterior incerta
    /// (<see cref="AdoptPreviousAsync"/>), a do <c>draftKey</c> ou, com o esboço fechado, a da referência. Sem nota:
    /// <see cref="SapSalesInvoiceIssueService.ExistingDocument.DraftState"/> diz se o esboço está aberto ou não existe.
    /// Recusa (sem efetivar) quando não dá para saber: pedido incerto recente, esboço fechado sem nota achada, falha de
    /// leitura.
    /// </summary>
    internal async Task<SapSalesInvoiceIssueService.ExistingDocument> FindExistingDocumentAsync(SapDraftTarget target,
        int draftEntry, string reference)
    {
        var (requestKey, found, settled) = await AdoptPreviousAsync(target, draftEntry, reference);
        if (found is not null)
            return new SapSalesInvoiceIssueService.ExistingDocument(requestKey, found, SapDraftState.Closed);

        // P5: o SAP efetiva de novo um esboço já efetivado e cria a segunda nota. A nota pelo draftKey e a situação do
        // esboço decidem.
        var (byDraft, state) = await FindBeforeConvertingAsync(target, draftEntry, reference);
        return new SapSalesInvoiceIssueService.ExistingDocument(null, byDraft, state, byDraft is null ? settled : null);
    }

    /// <summary>
    /// Sonda (<see cref="FindExistingDocumentAsync"/>) e efetivação guardada: adota a nota de uma tentativa anterior ou
    /// achada pelo draftKey/esboço fechado; senão, com o esboço ABERTO, roda <paramref name="beforeNewConversion"/>, abre
    /// o pedido, efetiva e acha a nota.
    /// </summary>
    internal async Task<(Guid RequestKey, SapDocumentResult Found)> ConvertDraftAsync(SapDraftTarget target,
        int draftEntry, string reference, string userName, Func<Task>? beforeNewConversion = null) =>
        await ConvertProbedAsync(target, draftEntry, reference, userName,
            await FindExistingDocumentAsync(target, draftEntry, reference), beforeNewConversion);

    /// <summary><see cref="ConvertDraftAsync"/> com a sonda já feita por quem chama.</summary>
    internal async Task<(Guid RequestKey, SapDocumentResult Found)> ConvertProbedAsync(SapDraftTarget target,
        int draftEntry, string reference, string userName, SapSalesInvoiceIssueService.ExistingDocument existing,
        Func<Task>? beforeNewConversion)
    {
        if (existing.Found is { } found)
        {
            // Nota achada sem pedido de efetivação incerto (esboço efetivado no SAP fora do Siagro): o pedido registra a
            // adoção e quem chama o fecha com a nota.
            var adoption = existing.RequestKey ?? await log.OpenAsync(target.DocumentKey, SapRequestOperation.ConvertDraft,
                reference, userName, TypeOf(target));
            return (adoption, found);
        }

        if (existing.DraftState != SapDraftState.Open)
            throw new DefaultException(target.NoDraftMessage);

        if (beforeNewConversion is not null)
            await beforeNewConversion();

        var requestKey = await log.OpenAsync(target.DocumentKey, SapRequestOperation.ConvertDraft, reference, userName,
            TypeOf(target));
        return (requestKey, await ConvertAndFindAsync(target, requestKey, draftEntry, reference));
    }

    /// <summary>
    /// Depois de apagar um esboço cuja efetivação incerta foi superada pelo tempo mínimo
    /// (<see cref="SapSalesInvoiceIssueService.ExistingDocument.SettledUncertain"/>): a efetivação pode ter terminado
    /// entre a sonda e o DELETE. A nota é procurada pelas mesmas fontes da sonda (referência na entidade do tipo e
    /// draftKey). Falha da busca → "não confirmou" (nada mais é gravado no SAP).
    /// </summary>
    internal async Task<SapDocumentResult?> FindAfterDeleteAsync(SapDraftTarget target, int draftEntry, string reference)
    {
        try
        {
            return await FindByReferenceAsync(target, reference) ?? await FindByDraftKeyAsync(target, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} apagado, mas a busca da nota {Reference} depois da exclusão falhou.",
                draftEntry, reference);
            throw new DefaultException(target.UnconfirmedMessage);
        }
    }

    /// <summary>
    /// Nota pela referência do esboço na entidade do tipo: <c>Invoices</c> pela chamada de sempre (a que os clientes de
    /// teste antigos implementam); <c>CreditNotes</c>, <c>PurchaseInvoices</c> e <c>PurchaseCreditNotes</c> pela chamada por tipo.
    /// </summary>
    internal Task<SapDocumentResult?> FindByReferenceAsync(SapDraftTarget target, string reference) => target.Kind switch
    {
        SapMarketingDocument.Invoice => sap.FindInvoiceByReferenceAsync(reference, target.CardCode),
        SapMarketingDocument.CreditMemo or SapMarketingDocument.PurchaseInvoice or SapMarketingDocument.PurchaseCreditNote =>
            sap.FindDocumentByReferenceAsync(target.Kind, reference, target.CardCode),
        _ => throw new ArgumentOutOfRangeException(nameof(target), target.Kind, null),
    };

    /// <summary>
    /// Nota pelo <c>draftKey</c> na tabela do tipo (<c>OINV</c>, <c>ORIN</c>, <c>OPCH</c>); sem a leitura (STANDALONE,
    /// testes antigos), nada.
    /// </summary>
    internal async Task<SapDocumentResult?> FindByDraftKeyAsync(SapDraftTarget target, int draftEntry)
    {
        if (draftKeyLookup is null)
            return null;

        var found = await draftKeyLookup.FindByDraftKeyAsync(target.Kind, draftEntry);
        if (found is not null)
            logger.LogWarning("Nota {DocEntry} do esboço {DraftEntry} (documento {Key}) achada pelo draftKey.",
                found.DocEntry, draftEntry, target.DocumentKey);
        return found;
    }

    /// <summary>Tipo dos pedidos do documento: as consultas ao registro nunca misturam os tipos.</summary>
    private static SapRequestDocumentType TypeOf(SapDraftTarget target) => SapDocumentRequestLog.TypeOf(target.Kind);

    /// <summary>
    /// Imediatamente antes de efetivar: nota pelo <c>draftKey</c> (quando a leitura existe) → adota; senão o esboço
    /// pelo DocEntry: aberto → sem nota, estado aberto (a efetivação pode seguir); fechado → nota pela referência (achou,
    /// adota; não achou, recusa como "fechado fora do Siagro"); inexistente → sem nota, estado inexistente (quem efetiva
    /// recusa "não tem esboço"). Falha de leitura → nada é efetivado.
    /// </summary>
    private async Task<(SapDocumentResult? Found, SapDraftState State)> FindBeforeConvertingAsync(SapDraftTarget target,
        int draftEntry, string reference)
    {
        SapDocumentResult? found = null;
        SapDraftState state;
        try
        {
            var byDraftKey = await FindByDraftKeyAsync(target, draftEntry);
            if (byDraftKey is not null)
                return (byDraftKey, SapDraftState.Closed);

            state = await sap.GetDraftStateAsync(draftEntry);
            if (state == SapDraftState.Closed)
                found = await FindByReferenceAsync(target, reference);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir o esboço {DraftEntry} do documento {Key} antes de efetivar.", draftEntry,
                target.DocumentKey);
            throw new DefaultException(target.UnconfirmedMessage);
        }

        switch (state)
        {
            case SapDraftState.Closed when found is not null:
                logger.LogWarning(
                    "Esboço {DraftEntry} do documento {Key} já efetivado na nota {DocEntry}: adotada, sem nova efetivação.",
                    draftEntry, target.DocumentKey, found.DocEntry);
                return (found, state);
            case SapDraftState.Closed:
                logger.LogError("Esboço {DraftEntry} do documento {Key} fechado no SAP sem nota achada; não efetivado.",
                    draftEntry, target.DocumentKey);
                throw new DefaultException(SapInvoiceSyncService.DraftClosedOutsideMessage);
            default:
                // Aberto ou inexistente: quem chama decide (efetivar só o aberto).
                return (null, state);
        }
    }

    /// <summary>
    /// Último pedido de efetivação sem <c>Succeeded</c>: a nota pode existir no SAP sem estar no documento (queda
    /// entre a resposta e a gravação, timeout). Procura antes de efetivar; achou, adota pelo mesmo pedido.
    /// </summary>
    private async Task<(Guid? RequestKey, SapDocumentResult? Found, SapDocumentRequest? Settled)> AdoptPreviousAsync(
        SapDraftTarget target, int draftEntry, string reference)
    {
        var previous = await log.LastAsync(target.DocumentKey, SapRequestOperation.ConvertDraft, TypeOf(target));
        // Pedido de um esboço anterior (outra referência) não diz nada sobre o esboço atual: a nota dele, se existisse,
        // teria recusado o estorno que apagou aquele esboço (SapSalesInvoiceDraftService.DeleteAsync).
        if (previous is null || previous.Status == SapRequestStatus.Succeeded || previous.Reference != reference)
            return (null, null, null);

        SapDocumentResult? found;
        try
        {
            // Pela referência e, sem nota por ela, pelo draftKey (o Comments pode ter sido editado no SAP).
            found = await FindByReferenceAsync(target, reference)
                    ?? await FindByDraftKeyAsync(target, draftEntry);
        }
        catch (Exception e)
        {
            // Sem saber se a nota existe, efetivar de novo poderia criar a segunda.
            logger.LogError(e, "Falha ao procurar a nota {Reference} do documento {Key} antes de efetivar de novo.",
                reference, target.DocumentKey);
            throw new DefaultException(target.UnconfirmedMessage);
        }

        if (found is null)
        {
            // Pendente/incerto sem nota achada não basta: o SAP pode estar atrasado ou ainda efetivando (esboço aberto só
            // prova que a efetivação não terminou AINDA). Mesmo tempo mínimo do estorno. Recusa (Failed) é definitiva.
            if (previous.Status != SapRequestStatus.Failed && !SapSalesInvoiceDraftService.HasSettled(previous, clock))
                throw new DefaultException(target.UnconfirmedMessage);

            // Passado o tempo mínimo e sem nota por nenhuma das fontes, a efetivação não aconteceu. Se pode efetivar de
            // novo quem decide é a situação do esboço pelo DocEntry, lida logo antes da efetivação
            // (FindBeforeConvertingAsync): aberto efetiva; fechado recusa como fechado fora do Siagro; inexistente manda
            // estornar (o estorno segue nesse caso e a reconfirmação cria outro esboço).
            // Pendente/incerto superado pelo tempo: quem apagar o esboço confere de novo depois do DELETE.
            return (null, null, previous.Status == SapRequestStatus.Failed ? null : previous);
        }

        logger.LogWarning("Nota {DocEntry} do documento {Key} adotada (referência {Reference}), sem nova efetivação.",
            found.DocEntry, target.DocumentKey, reference);
        return (previous.Key, found, null);
    }

    private async Task<SapDocumentResult> ConvertAndFindAsync(SapDraftTarget target, Guid requestKey, int draftEntry,
        string reference)
    {
        try
        {
            await sap.ConvertDraftAsync(draftEntry);
        }
        catch (DefaultException e)
        {
            // Recusa definitiva do SAP (ex.: estoque insuficiente): nada foi efetivado. O documento segue com o esboço, e
            // o erro fica no pedido para a tela mostrar.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            // Timeout/queda (SapResultUnknownException) ou qualquer falha que não seja recusa: a nota pode ter sido
            // criada. Unknown faz a próxima tentativa procurar antes de efetivar.
            logger.LogWarning(e, "Resultado desconhecido ao efetivar o esboço {DraftEntry} ({Reference}).", draftEntry, reference);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry,
                error: target.BusinessErrorOnly ? target.UnconfirmedMessage : $"{target.UnconfirmedMessage} ({e.Message})");
            throw new DefaultException(target.UnconfirmedMessage);
        }

        SapDocumentResult? found;
        try
        {
            found = await FindByReferenceAsync(target, reference)
                    ?? await FindByDraftKeyAsync(target, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} efetivado, mas a busca da nota {Reference} falhou.", draftEntry, reference);
            found = null;
        }

        if (found is null)
        {
            // A efetivação ACONTECEU (204): Unknown, nunca Failed — a próxima tentativa adota a nota, não efetiva.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry,
                error: $"{target.UnconfirmedMessage} (esboço efetivado; nota ainda não localizada pela referência {reference})");
            throw new DefaultException(target.UnconfirmedMessage);
        }

        return found;
    }

    /// <summary>Fecha o pedido sem mascarar o erro original: falha do registro só vai para o log.</summary>
    internal async Task CloseQuietlyAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null,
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
