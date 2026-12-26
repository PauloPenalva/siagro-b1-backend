using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;
using PreviousAttempt = SiagroB1.Application.Services.SAP.SapPurchaseInvoicePostService.PreviousAttempt;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Textos que mudam entre o Terceiro ("confirme de novo") e a contra-nota ("emita de novo").</summary>
internal sealed record SapPurchaseInvoiceCycleTexts(string Unconfirmed, string NoDraft, string CreateUnconfirmed,
    string SaveFailed, string CancelledNote, string DraftDeleteRefused, string AdoptOnlyNoLiveNote, string CancelUnconfirmed);

/// <summary>
/// Textos do Excluir/Cancelar do documento Pendente (<see cref="SapPurchaseInvoiceDocumentCycle.ClearLeftoverAsync"/>):
/// <see cref="LiveNoteOnDelete"/> é a recusa de nota viva do Excluir; os outros três, as recusas do resto da tentativa.
/// </summary>
internal sealed record SapPurchaseInvoiceCycleLeftoverTexts(string LiveNoteOnDelete, string LeftoverDraftDeleteRefused,
    string DraftNotDeleted, string LeftoverUnconfirmed);

/// <summary>
/// O ciclo de uma nota de entrada no SAP para um documento do Siagro: sonda da tentativa anterior, criação com conferência,
/// exclusão guardada, efetivação pelo núcleo, adoção, memória do lançamento até a gravação, cancelamento da nota e limpeza
/// do resto de tentativa. Criado com <c>new</c> pelo serviço que o usa (sem DI), como o <see cref="SapDraftConversionCore"/>.
/// As regras de quem usa (duplicidade, o que impede adotar, leitura de volta) chegam como delegados.
/// </summary>
/// <remarks>
/// Todo esboço que esta classe apaga é procurado como nota (referência e draftKey) ANTES e DEPOIS do DELETE: o SAP apaga
/// até esboço já efetivado. Nota achada → nada é apagado (ou, se já foi, o pedido de efetivação fica Unknown com a nota) e
/// a recusa é "não confirmou": nunca apagar-e-recriar uma nota viva.
/// </remarks>
internal sealed class SapPurchaseInvoiceDocumentCycle(IUnitOfWork db, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapPurchaseInvoiceReader reader, TimeProvider clock, ILogger logger,
    SapInvoiceDraftKeyLookup? draftKeyLookup, SapPurchaseInvoiceCycleTexts texts,
    SapMarketingDocument kind = SapMarketingDocument.PurchaseInvoice)
{
    /// <summary>Tipo do pedido no registro: nota de entrada (OPCH) ou devolução de compra (ORPC), pelo <c>kind</c>.</summary>
    private readonly SapRequestDocumentType RequestType = SapDocumentRequestLog.TypeOf(kind);

    /// <summary>O documento no SAP, para o log: nota de entrada (OPCH) ou devolução (ORPC).</summary>
    private readonly string Noun = kind == SapMarketingDocument.PurchaseCreditNote ? "devolução" : "nota de entrada";

    /// <summary>
    /// Releitura do documento na tabela do tipo. A nota de entrada passa pela chamada de sempre (a que os leitores de teste
    /// sobrescrevem); a devolução de compra, pela chamada por tipo (ORPC).
    /// </summary>
    private Task<SapPurchaseInvoiceRef?> ReadByDocEntryAsync(int docEntry) =>
        kind == SapMarketingDocument.PurchaseInvoice
            ? reader.FindByDocEntryAsync(docEntry)
            : reader.FindByDocEntryAsync(kind, docEntry);

    /// <summary>Erro gravado no pedido de criação incerto que o tempo mínimo provou não ter acontecido.</summary>
    private const string CreateDidNotHappenError =
        "A criação do esboço não aconteceu no SAP: nada achado pela referência depois do tempo mínimo.";

    /// <summary>Motivo gravado quando o DELETE do esboço falhou sem recusa do SAP (sem resposta, rede).</summary>
    internal const string DeleteUnansweredReason = "o SAP não respondeu ao pedido de exclusão do esboço";

    /// <summary>
    /// Marca (em <see cref="Exception.Data"/>) da recusa "não confirmou" da exclusão guardada que achou o esboço já virado
    /// nota (ou não conseguiu conferir depois do DELETE). Quem chama reconhece o caso pela marca, nunca pelo texto (G4). A
    /// exceção continua sendo uma <c>DefaultException</c> comum para quem não olha a marca.
    /// </summary>
    private const string DraftBecameNoteMark = "SiagroB1.Sap.PurchaseInvoice.DraftBecameNote";

    /// <summary>
    /// Marca da recusa "não confirmou" da sonda que não conseguiu ler o SAP. No Confirmar a mensagem é a de sempre;
    /// Cancelar e Excluir a trocam pela recusa de leitura (G1).
    /// </summary>
    private const string ProbeReadFailedMark = "SiagroB1.Sap.PurchaseInvoice.ProbeReadFailed";

    private DefaultException Marked(string mark)
    {
        var refusal = new DefaultException(texts.Unconfirmed);
        refusal.Data[mark] = true;
        return refusal;
    }

    private static bool HasMark(Exception e, string mark) => e.Data[mark] is true;

    /// <summary>Por que a exclusão guardada não apagou o esboço; <paramref name="RefusedBySap"/> = o SAP avaliou e recusou o DELETE.</summary>
    private sealed record NotDeleted(string Reason, bool RefusedBySap);

    /// <summary>O núcleo de efetivar e adotar da venda (<see cref="SapDraftConversionCore"/>), sem registro próprio no DI.</summary>
    private readonly SapDraftConversionCore _core = new(sap, log, clock, logger, draftKeyLookup);

    /// <summary>Pedido de efetivação, esboço e nota do lançamento desta requisição, até a gravação do Siagro.</summary>
    private Posted? _posted;

    private sealed record Posted(Guid RequestKey, int? DraftEntry, int DocEntry);

    /// <summary>Pedido e nota do <see cref="CancelNoteAsync"/> desta requisição, até a gravação do Siagro.</summary>
    private Cancelled? _cancelled;

    private sealed record Cancelled(Guid RequestKey, int DocEntry, int? DocNum);

    /// <summary>O documento visto pelo núcleo da efetivação, com os textos de quem usa o ciclo.</summary>
    internal SapDraftTarget TargetOf(PurchaseInvoice invoice) =>
        new(invoice.Key, invoice.CardCode, kind, texts.NoDraft, texts.Unconfirmed,
            BusinessErrorOnly: true);

    // ---------- tentativa anterior (resultado incerto) ----------

    /// <summary>
    /// O que a tentativa anterior deixou no SAP, pela referência e pelo esboço DELA (do registro de pedidos, que sobrevive
    /// ao rollback do Siagro), nunca pela referência da tentativa nova. Sem ciclo aberto: nulo. Só leitura. Toda nota
    /// achada é relida pelo DocEntry na tabela do tipo (OPCH ou ORPC) e só vale viva. Falha de qualquer leitura → <see cref="SapPurchaseInvoiceCycleTexts.Unconfirmed"/>.
    /// </summary>
    internal async Task<PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice invoice)
    {
        try
        {
            var create = await log.LastOpenCreateAsync(invoice.Key, RequestType);
            if (create is null)
                return null;

            var target = TargetOf(invoice);
            var reference = create.Reference;
            // Timeout na criação: o esboço, se nasceu, só se acha pela referência.
            var draftEntry = create.SapDraftEntry
                             ?? (await sap.FindDraftByReferenceAsync(reference, invoice.CardCode,
                                 kind))?.DocEntry;

            if (await LiveNoteOfAttemptAsync(target, draftEntry, reference) is { } live)
                return new PreviousAttempt(create, draftEntry ?? live.DraftKey, live, SapDraftState.Closed);

            if (draftEntry is not { } entry)
                return new PreviousAttempt(create, null, null, SapDraftState.NotFound);

            return new PreviousAttempt(create, entry, null, await sap.GetDraftStateAsync(entry));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao sondar a tentativa anterior da " + Noun + " do documento {Key}.", invoice.Key);
            throw Marked(ProbeReadFailedMark);
        }
    }

    /// <summary>
    /// A nota viva do ciclo: pelo draftKey (primeira viva) quando o esboço é conhecido e, sem ela, pela referência. Cada
    /// candidata é relida por DocEntry e só vale com <see cref="SapPurchaseInvoiceRef.IsLive"/> — a busca pela referência
    /// devolve a original cancelada quando ela é a única.
    /// </summary>
    private async Task<SapPurchaseInvoiceRef?> LiveNoteOfAttemptAsync(SapDraftTarget target, int? draftEntry, string reference)
    {
        if (draftEntry is { } entry && draftKeyLookup is not null
            && (await draftKeyLookup.FindAllByDraftKeyAsync(kind, entry))?.LiveInvoices is [var first, ..]
            && await ReadByDocEntryAsync(first.DocEntry) is { IsLive: true } byDraftKey)
            return byDraftKey;

        if (await _core.FindByReferenceAsync(target, reference) is { } byReference
            && await ReadByDocEntryAsync(byReference.DocEntry) is { IsLive: true } live)
            return live;

        return null;
    }

    /// <summary>
    /// Recusas da tentativa anterior, antes de qualquer efeito: nota viva que não pode ser adotada
    /// (<paramref name="adoptionRefusal"/>, nulo = pode adotar); pedido incerto ainda dentro do tempo mínimo
    /// (<see cref="SapSalesInvoiceDraftService.HasSettled"/>, o mesmo da venda) — efetivação incerta →
    /// <see cref="SapPurchaseInvoiceCycleTexts.Unconfirmed"/>; criação incerta sem esboço →
    /// <see cref="SapPurchaseInvoiceCycleTexts.CreateUnconfirmed"/>.
    /// </summary>
    internal async Task EnsureAttemptCanContinueAsync(PurchaseInvoice invoice, PreviousAttempt attempt,
        Func<SapPurchaseInvoiceRef, Task<string?>> adoptionRefusal)
    {
        if (attempt.LiveNote is { } live)
        {
            if (await adoptionRefusal(live) is { } refusal)
                throw new DefaultException(refusal);
            return;
        }

        SapDocumentRequest? conversion;
        try
        {
            conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
                attempt.Create.Reference);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler o pedido de efetivação anterior do documento {Key}.", invoice.Key);
            throw new DefaultException(texts.Unconfirmed);
        }

        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            throw new DefaultException(texts.Unconfirmed);

        if (attempt.DraftState != SapDraftState.Open
            && attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
            && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock))
            throw new DefaultException(texts.CreateUnconfirmed);
    }

    /// <summary>
    /// Passado o tempo mínimo (<see cref="EnsureAttemptCanContinueAsync"/>) sem esboço nem nota: a criação incerta da
    /// tentativa anterior não aconteceu e o pedido fecha Failed, melhor esforço.
    /// </summary>
    internal Task CloseCreateDidNotHappenAsync(PreviousAttempt attempt) =>
        _core.CloseQuietlyAsync(attempt.Create.Key, SapRequestStatus.Failed, error: CreateDidNotHappenError);

    /// <summary>
    /// O pedido da adoção da nota viva da tentativa anterior: nada é criado nem efetivado. O pedido de efetivação incerto do
    /// ciclo é o da adoção (sem ele, um novo com a referência do ciclo). O lançamento fica memorizado até a gravação.
    /// </summary>
    internal async Task<Guid> AdoptionRequestAsync(PurchaseInvoice invoice, PreviousAttempt attempt,
        SapPurchaseInvoiceRef note, string userName)
    {
        var reference = attempt.Create.Reference;
        var previous = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType, reference);
        var requestKey = previous is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            ? previous.Key
            : await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference, userName, RequestType);
        var draftEntry = attempt.DraftEntry ?? note.DraftKey;

        logger.LogWarning("Nota de entrada {DocEntry} da tentativa {Reference} adotada pelo documento {Key}, sem novo lançamento.",
            note.DocEntry, reference, invoice.Key);
        _posted = new Posted(requestKey, draftEntry, note.DocEntry);
        return requestKey;
    }

    /// <summary>
    /// Esboço aberto de tentativa anterior (nunca efetivado, F1): apagado pela exclusão guardada (nunca apaga uma nota).
    /// Apagou → false (quem chama cria outro do documento atual). O esboço virou nota (antes ou depois do DELETE) → a nota é
    /// tratada como nota viva: adotada por <paramref name="adopt"/> (true) se <paramref name="adoptionRefusal"/> não recusa,
    /// senão a recusa dele. Não apagou → recusa.
    /// </summary>
    internal async Task<bool> ReplaceLeftoverDraftAsync(PurchaseInvoice invoice, SapDraftTarget target,
        PreviousAttempt attempt, int draftEntry, string userName,
        Func<SapPurchaseInvoiceRef, Task<string?>> adoptionRefusal, Func<SapPurchaseInvoiceRef, Task> adopt)
    {
        var reference = attempt.Create.Reference;
        logger.LogWarning("Esboço {DraftEntry} da tentativa {Reference} do documento {Key} sobrou aberto: será trocado.",
            draftEntry, reference, invoice.Key);
        var deleteKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
        NotDeleted? notDeleted;
        try
        {
            notDeleted = await DiscardDraftDetailedAsync(target, draftEntry, reference, userName);
        }
        catch (DefaultException e) when (HasMark(e, DraftBecameNoteMark))
        {
            // Unknown: o ciclo segue aberto (o pedido de efetivação Unknown com a nota já foi gravado).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: texts.Unconfirmed);
            if (await ProbePreviousAttemptAsync(invoice) is { LiveNote: { } live } again && again.Create.Key == attempt.Create.Key)
            {
                if (await adoptionRefusal(live) is { } refusal)
                    throw new DefaultException(refusal);
                await adopt(live);
                return true;
            }

            throw;
        }
        catch
        {
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: texts.Unconfirmed);
            throw;
        }

        if (notDeleted is not null)
        {
            // O esboço velho continua lá: não cria outro por cima. Recusa do SAP → o motivo dele e o que fazer (H3); procura
            // ou resposta que falhou → "não confirmou" (fica para a limpeza ou a próxima tentativa).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Failed, draftEntry, error: notDeleted.Reason);
            throw new DefaultException(notDeleted.RefusedBySap
                ? string.Format(texts.DraftDeleteRefused, draftEntry, notDeleted.Reason.TrimEnd('.', ' '))
                : texts.Unconfirmed);
        }

        await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, draftEntry);
        return false;
    }

    // ---------- criação, efetivação, memória do lançamento ----------

    /// <summary>
    /// Cria o esboço e confere o total por <paramref name="totalCheck"/> (nulo = confere; senão a recusa, e o esboço é
    /// apagado pela exclusão guardada). Recusa do SAP: pedido Failed; sem resposta: Unknown ("não confirmou").
    /// </summary>
    internal async Task<int> CreateDraftAsync(SapDraftTarget target, SapDraftRequest draft,
        Func<SapDocumentResult, string?> totalCheck, string reference, string userName)
    {
        var createKey = await log.OpenAsync(target.DocumentKey, SapRequestOperation.CreateDraft, reference, userName, RequestType);

        SapDocumentResult created;
        try
        {
            created = await sap.CreateDraftAsync(draft);
        }
        catch (DefaultException e)
        {
            // Recusa do SAP: nada foi criado lá; a mensagem fica no pedido para a faixa do documento.
            await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Failed, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            // Timeout/queda: o esboço pode ter sido criado. Procura pela referência na hora; achou, segue com ele.
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço da " + Noun + " {Reference}.", reference);
            SapDocumentResult? found = null;
            try
            {
                found = await sap.FindDraftByReferenceAsync(reference, target.CardCode, kind);
            }
            catch (Exception lookup)
            {
                logger.LogError(lookup, "Falha ao procurar o esboço {Reference} depois da criação sem resposta.", reference);
            }

            if (found is null)
            {
                // Unknown, nunca Failed: a próxima tentativa sonda pela referência e espera o tempo mínimo.
                // BR-C1b: só a mensagem de negócio; a exceção foi para o log acima.
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Unknown, error: texts.CreateUnconfirmed);
                throw new DefaultException(texts.CreateUnconfirmed);
            }

            created = found;
        }

        var mismatch = totalCheck(created);
        if (mismatch is not null)
        {
            string? notDeleted;
            try
            {
                notDeleted = await DiscardDraftAsync(target, created.DocEntry, reference, userName);
            }
            catch
            {
                // O esboço existiu: a linha do pedido o registra (a efetivação achada fica no pedido de efetivação).
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Succeeded, created.DocEntry, error: mismatch);
                throw;
            }

            if (notDeleted is null)
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Failed, created.DocEntry, error: mismatch);
            else
                // Esboço existe e o documento não: Succeeded com o esboço o deixa para a limpeza de órfãos.
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Succeeded, created.DocEntry,
                    error: $"{mismatch} O esboço não foi apagado no SAP: {notDeleted}");
            throw new DefaultException(mismatch);
        }

        // Estrito (como na venda): é por esta linha que se acha a referência do esboço.
        await log.CloseAsync(createKey, SapRequestStatus.Succeeded, draftEntry: created.DocEntry);
        return created.DocEntry;
    }

    /// <summary>
    /// Efetiva o esboço pelo núcleo (<paramref name="beforeNewConversion"/> imediatamente antes de uma efetivação nova).
    /// Recusa definitiva → o esboço é apagado, melhor esforço. O lançamento fica memorizado assim que a nota é achada: o que
    /// falhar depois disso deixa o rastro "nota existe, Siagro não gravou".
    /// </summary>
    internal async Task<(Guid RequestKey, SapDocumentResult Found)> ConvertAsync(PurchaseInvoice invoice,
        SapDraftTarget target, int draftEntry, string reference, string userName, Func<Task>? beforeNewConversion)
    {
        Guid requestKey;
        SapDocumentResult found;
        try
        {
            (requestKey, found) = await _core.ConvertDraftAsync(target, draftEntry, reference, userName, beforeNewConversion);
        }
        catch (DefaultException)
        {
            await DiscardRefusedConversionAsync(invoice, target, draftEntry, reference, userName);
            throw;
        }

        _posted = new Posted(requestKey, draftEntry, found.DocEntry);
        return (requestKey, found);
    }

    /// <summary>
    /// Início de um lançamento: esquece o de uma chamada anterior desta requisição, para que uma recusa antes da nota
    /// nunca feche (em <see cref="PostNotSavedAsync"/>) o pedido de outro lançamento.
    /// </summary>
    internal void ForgetPosted() => _posted = null;

    /// <summary>
    /// A nota achada para o lançamento está cancelada: o pedido fecha Failed (nunca adotada por uma tentativa seguinte) e
    /// sai da memória do lançamento.
    /// </summary>
    internal async Task FailPostedAsync(Guid requestKey, int? draftEntry, int docEntry, string message)
    {
        _posted = null;
        await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, docEntry, message);
    }

    internal async Task PostSavedAsync()
    {
        if (_posted is not { } posted)
            return;

        _posted = null;
        // Quietly: o documento já tem a nota e é ele quem bloqueia um novo lançamento; o pedido é só registro.
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Succeeded, posted.DraftEntry, posted.DocEntry);
    }

    internal async Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure)
    {
        if (_posted is not { } posted)
            return false;

        _posted = null;
        // A nota existe no SAP e o documento não a tem: Unknown (com a nota) faz a próxima tentativa adotá-la, nunca lançar.
        logger.LogError(failure, "Nota de entrada {DocEntry} lançada no SAP, mas o documento {Key} não foi gravado.",
            posted.DocEntry, invoice.Key);
        // BR-C1b: o pedido (a faixa do documento) leva só a mensagem de negócio; o texto técnico (EF, banco) fica no log.
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Unknown, posted.DraftEntry, posted.DocEntry,
            texts.SaveFailed);
        return true;
    }

    // ---------- exclusão guardada ----------

    /// <summary>
    /// A exclusão guardada com o pedido <c>DeleteDraft</c> da <paramref name="reference"/>: Succeeded se apagou, Failed com
    /// o motivo se não apagou (devolvido), Unknown se lançou (relançado). Usada pela reconferência de duplicidade
    /// imediatamente antes de efetivar.
    /// </summary>
    internal async Task<string?> DiscardDraftWithRequestAsync(SapDraftTarget target, int draftEntry, string reference,
        string userName)
    {
        var deleteKey = await log.OpenAsync(target.DocumentKey, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
        string? notDeleted;
        try
        {
            notDeleted = await DiscardDraftAsync(target, draftEntry, reference, userName);
        }
        catch
        {
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: texts.Unconfirmed);
            throw;
        }

        await _core.CloseQuietlyAsync(deleteKey, notDeleted is null ? SapRequestStatus.Succeeded : SapRequestStatus.Failed,
            draftEntry, error: notDeleted);
        return notDeleted;
    }

    /// <summary>
    /// Apaga um esboço deste documento sem nunca apagar uma nota viva: procura a nota do esboço (referência e draftKey)
    /// antes e depois do DELETE. Devolve nulo se apagou, ou o motivo de não ter apagado (recusa/falha do SAP, ou a
    /// procura de antes falhou — o esboço fica para a limpeza de órfãos). Nota achada (antes ou depois), ou procura de
    /// depois falhada: registra um pedido de efetivação Unknown com o esboço (e a nota) e recusa com
    /// <see cref="SapPurchaseInvoiceCycleTexts.Unconfirmed"/>.
    /// </summary>
    private async Task<string?> DiscardDraftAsync(SapDraftTarget target, int draftEntry, string reference, string userName) =>
        (await DiscardDraftDetailedAsync(target, draftEntry, reference, userName))?.Reason;

    /// <summary>
    /// <see cref="DiscardDraftAsync"/> dizendo também se o SAP RECUSOU o DELETE (<see cref="NotDeleted.RefusedBySap"/>:
    /// <c>DefaultException</c> do cliente) ou se foi uma procura/resposta que falhou. Esboço virado nota →
    /// a recusa marcada <see cref="DraftBecameNoteMark"/>.
    /// </summary>
    private async Task<NotDeleted?> DiscardDraftDetailedAsync(SapDraftTarget target, int draftEntry, string reference,
        string userName)
    {
        var (readBefore, before) = await NoteOfDraftAsync(target, draftEntry, reference);
        if (!readBefore)
            return new NotDeleted("não foi possível conferir no SAP se o esboço já virou nota; nada apagado.", false);
        if (before is not null)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, before, "antes da exclusão");

        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} da " + Noun + " do documento {Key} não foi apagado no SAP.", draftEntry,
                target.DocumentKey);
            // Recusa do SAP: o motivo dele (de negócio). Qualquer outra falha (sem resposta, rede): texto de negócio — o
            // motivo vai ao pedido e à mensagem do usuário, e o técnico ficou no log acima (BR-C1b).
            return e is DefaultException
                ? new NotDeleted(e.Message, true)
                : new NotDeleted(DeleteUnansweredReason, false);
        }

        var (readAfter, after) = await NoteOfDraftAsync(target, draftEntry, reference);
        if (!readAfter)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, null, "depois da exclusão");
        if (after is not null)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, after, "depois da exclusão");

        logger.LogWarning("Esboço {DraftEntry} da " + Noun + " do documento {Key} apagado no SAP.", draftEntry,
            target.DocumentKey);
        return null;
    }

    /// <summary>A nota do esboço pela referência e pelo draftKey; falha da procura → (false, null).</summary>
    private async Task<(bool Read, SapDocumentResult? Note)> NoteOfDraftAsync(SapDraftTarget target, int draftEntry,
        string reference)
    {
        try
        {
            return (true, await _core.FindByReferenceAsync(target, reference) ?? await _core.FindByDraftKeyAsync(target, draftEntry));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar a nota do esboço {DraftEntry} ({Reference}) no SAP.", draftEntry, reference);
            return (false, null);
        }
    }

    /// <summary>
    /// O esboço virou (ou pode ter virado) nota sem o Siagro saber: um pedido de efetivação Unknown com o esboço e a nota é
    /// o que faz a próxima tentativa, a sincronização e a limpeza procurarem a nota antes de lançar de novo. Recusa.
    /// </summary>
    private async Task RecordConvertedDraftAsync(SapDraftTarget target, int draftEntry, string reference, string userName,
        SapDocumentResult? note, string when)
    {
        logger.LogError("Esboço {DraftEntry} do documento {Key}: nota {DocEntry} achada (ou procura falhou) {When}.",
            draftEntry, target.DocumentKey, note?.DocEntry, when);
        try
        {
            var key = await log.OpenAsync(target.DocumentKey, SapRequestOperation.ConvertDraft, reference, userName, RequestType);
            await _core.CloseQuietlyAsync(key, SapRequestStatus.Unknown, draftEntry, note?.DocEntry,
                note is null
                    ? $"{texts.Unconfirmed} (não foi possível conferir se o esboço {draftEntry} virou nota {when})"
                    // BR-M3: o número que o usuário vê no SAP é o DocNum; o DocEntry fica no pedido (SapDocEntry) e no log.
                    : $"{texts.Unconfirmed} (o esboço {draftEntry} já tinha virado a nota {note.DocNum ?? note.DocEntry} no SAP, {when})");
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível registrar a nota do esboço {DraftEntry} do documento {Key}.", draftEntry,
                target.DocumentKey);
        }

        throw Marked(DraftBecameNoteMark);
    }

    /// <summary>
    /// Recusa DEFINITIVA da efetivação (o núcleo fechou o pedido desta referência como Failed): o esboço é apagado,
    /// melhor esforço. Qualquer outra recusa do núcleo (incerto, esboço fechado fora, sem esboço, duplicidade já tratada)
    /// não apaga nada.
    /// </summary>
    private async Task DiscardRefusedConversionAsync(PurchaseInvoice invoice, SapDraftTarget target, int draftEntry,
        string reference, string userName)
    {
        SapDocumentRequest? conversion;
        try
        {
            conversion = await log.LastAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler o pedido de efetivação do documento {Key}; esboço {DraftEntry} mantido.",
                invoice.Key, draftEntry);
            return;
        }

        if (conversion is not { Status: SapRequestStatus.Failed } || conversion.Reference != reference)
            return;

        var notDeleted = await DiscardDraftAsync(target, draftEntry, reference, userName);
        if (notDeleted is not null)
        {
            logger.LogError("Efetivação recusada pelo SAP e o esboço {DraftEntry} do documento {Key} não foi apagado: {Reason}",
                draftEntry, invoice.Key, notDeleted);
            return;
        }

        // BE-M1: esboço apagado e nunca efetivado — o ciclo está resolvido e fecha para todos os leitores (sonda do
        // Confirmar, Cancelar/Excluir, sincronização, limpeza): o próprio CreateDraft do ciclo fecha Failed, sem linha nova
        // — a efetivação recusada continua o pedido mais recente e a faixa do documento segue mostrando a recusa do SAP.
        try
        {
            if (await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.CreateDraft, RequestType, reference) is { } create)
                await _core.CloseQuietlyAsync(create.Key, SapRequestStatus.Failed);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Ciclo do esboço {DraftEntry} do documento {Key} não fechado depois da recusa da efetivação.",
                draftEntry, invoice.Key);
        }
    }

    // ---------- cancelar a nota (spec §6.3) ----------

    /// <summary>
    /// <c>PurchaseInvoices(n)/Cancel</c> da nota do documento. O pedido <c>CancelInvoice</c> leva a referência do ciclo
    /// (<see cref="SapDocumentRequestLog.LastOpenCreateAsync"/>, a mesma que a sonda do Confirmar lê): Succeeded, ele
    /// ENCERRA o ciclo e o próximo Confirmar nunca sonda a nota cancelada. Recusa do SAP (título pago, período fechado):
    /// Failed com a mensagem do SAP, relança. Sem resposta: relê OPCH — cancelada (<c>'Y'</c>) vale como sucesso; viva ou
    /// ilegível → Unknown e <see cref="SapPurchaseInvoiceCycleTexts.CancelUnconfirmed"/>. A resposta "-5002 já
    /// cancelada" o cliente da Service Layer só aceita depois de reler <c>Cancelled = tYES</c>; aqui ela chega como sucesso
    /// (a próxima tentativa depois de uma gravação do Siagro que falhou cai nela).
    /// </summary>
    internal async Task CancelNoteAsync(PurchaseInvoice invoice, string userName)
    {
        _cancelled = null;
        // GAC-1226 A2: a última porta antes da Service Layer. Quem chama já não deveria trazer um documento adotado.
        PurchaseInvoiceSapLock.EnsureNotAdopted(invoice);
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var docEntry = invoice.SapDocEntry
                       ?? throw new InvalidOperationException("Documento de entrada sem nota no SAP para cancelar.");

        // Sem ciclo aberto (ex.: o cancelamento anterior deu certo no SAP e o Siagro não gravou): referência nova.
        var reference = (await log.LastOpenCreateAsync(invoice.Key, RequestType))?.Reference
                        ?? SapDocumentRequestLog.NewReference();
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelInvoice, reference, userName, RequestType);

        try
        {
            await sap.CancelDocumentAsync(kind, docEntry);
        }
        catch (DefaultException e)
        {
            // O SAP avaliou e recusou: a nota continua viva; a mensagem dele fica na faixa do documento.
            await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "SAP não confirmou o cancelamento da " + Noun + " {DocEntry} do documento {Key}.",
                docEntry, invoice.Key);
            if (!await IsCancelledInSapAsync(docEntry))
            {
                // BR-C1b: a faixa mostra só a mensagem de negócio; a exceção foi para o log acima.
                await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, docEntry: docEntry,
                    error: texts.CancelUnconfirmed);
                throw new DefaultException(texts.CancelUnconfirmed);
            }
        }

        // É esta linha que encerra o ciclo para a sonda do Confirmar. Quietly: a nota JÁ está cancelada e o documento tem de
        // acompanhar; se o registro falhar, o ciclo fica aberto e a sonda relê a nota cancelada (nunca a adota) e cria outra.
        await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Succeeded, docEntry: docEntry);
        _cancelled = new Cancelled(requestKey, docEntry, invoice.SapDocNum);
        logger.LogWarning("Nota de entrada {DocEntry} do documento {Key} cancelada no SAP.", docEntry, invoice.Key);
    }

    /// <summary>Releitura (OPCH ou ORPC) depois de um cancelamento sem resposta: só <c>'Y'</c> conta; falha da leitura = não.</summary>
    private async Task<bool> IsCancelledInSapAsync(int docEntry)
    {
        try
        {
            return (await ReadByDocEntryAsync(docEntry))?.Canceled == "Y";
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao reler a " + Noun + " {DocEntry} depois do cancelamento sem resposta.", docEntry);
            return false;
        }
    }

    /// <summary>
    /// A nota foi cancelada no SAP e a gravação do Siagro falhou (o chamador já fez o rollback): o documento continua
    /// Confirmado apontando a nota cancelada. Rastro em dois lugares: o pedido <c>CancelInvoice</c> (continua Succeeded —
    /// a nota ESTÁ cancelada — com o motivo no erro) e o aviso no documento, gravado à parte. Se até o aviso falhar, a
    /// sincronização (nota cancelada no SAP com o documento Confirmado) ou o próximo Estornar/Cancelar concluem.
    /// </summary>
    /// <param name="message">O texto do rastro, com <c>{0}</c> = DocNum da nota (DocEntry sem ele).</param>
    internal async Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure, string message)
    {
        if (_cancelled is not { } cancelled)
            return;

        _cancelled = null;
        var text = string.Format(message, cancelled.DocNum ?? cancelled.DocEntry);
        logger.LogError(failure, "Nota de entrada {DocEntry} cancelada no SAP, mas o documento {Key} não foi gravado.",
            cancelled.DocEntry, invoice.Key);
        // BR-C1b: só a mensagem de negócio no pedido; o texto técnico da falha foi para o log acima.
        await _core.CloseQuietlyAsync(cancelled.RequestKey, SapRequestStatus.Succeeded, docEntry: cancelled.DocEntry,
            error: text);

        try
        {
            // O rollback não desfaz o rastreador: descarta tudo e grava só o aviso, relendo o documento.
            db.Context.ChangeTracker.Clear();
            var reloaded = await db.Context.PurchaseInvoices.FirstAsync(i => i.Key == invoice.Key);
            // Commit ambíguo (G5): o banco gravou e o cliente recebeu erro — o documento já não aponta a nota (estornado ou
            // cancelado de verdade). Nada a avisar nele.
            if (reloaded.SapDocEntry != cancelled.DocEntry)
                return;
            PurchaseInvoiceSapTracking.SetPending(reloaded, text, clock.GetLocalNow().DateTime);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível gravar o aviso de nota cancelada no documento {Key}.", invoice.Key);
        }
        finally
        {
            db.Context.ChangeTracker.Clear();
        }
    }

    // ---------- excluir/cancelar o documento Pendente (spec §6.4) ----------

    /// <summary>
    /// O resto da tentativa anterior de um documento Pendente que vai sair (Excluir/Cancelar). Sem ciclo aberto, nada
    /// (nenhuma leitura no SAP). Com ciclo: escrita bloqueada recusa; a sonda (só leitura) decide — falha de leitura →
    /// <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/> (nunca segue às cegas); nota viva →
    /// <paramref name="liveNoteRefusal"/>; pedido incerto ainda dentro do tempo mínimo →
    /// <see cref="SapPurchaseInvoiceCycleLeftoverTexts.LeftoverUnconfirmed"/>; esboço aberto → apagado pela exclusão
    /// guardada (pedido <c>DeleteDraft</c> com a referência do ciclo; virou nota antes/depois do DELETE →
    /// <paramref name="liveNoteRefusal"/>, ou <see cref="SapPurchaseInvoiceCycleLeftoverTexts.LeftoverUnconfirmed"/> se não
    /// deu para conferir; o SAP recusou o DELETE → <see cref="SapPurchaseInvoiceCycleLeftoverTexts.LeftoverDraftDeleteRefused"/>
    /// com <paramref name="retryVerb"/>; procura/resposta que falhou → <see cref="SapPurchaseInvoiceCycleLeftoverTexts.DraftNotDeleted"/>).
    /// Os textos nunca mandam "confirmar" nem citam a outra operação (P1).
    /// </summary>
    /// <param name="retryVerb">O verbo da operação no "… de novo" ("exclua", "cancele").</param>
    internal async Task ClearLeftoverAsync(PurchaseInvoice invoice, string userName,
        Func<SapPurchaseInvoiceRef, string> liveNoteRefusal, string retryVerb, SapPurchaseInvoiceCycleLeftoverTexts leftoverTexts)
    {
        if (await log.LastOpenCreateAsync(invoice.Key, RequestType) is null)
            return;

        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        if (await ProbeForLeftoverAsync(invoice) is not { } attempt)
            return;
        if (attempt.LiveNote is { } live)
            throw new DefaultException(liveNoteRefusal(live));

        // Efetivação (ou criação sem esboço) incerta e recente: pode estar acontecendo agora; nada é apagado.
        var conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
            attempt.Create.Reference);
        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            throw new DefaultException(leftoverTexts.LeftoverUnconfirmed);
        if (attempt.DraftState != SapDraftState.Open
            && attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
            && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock))
            throw new DefaultException(leftoverTexts.LeftoverUnconfirmed);

        if (attempt is not { DraftState: SapDraftState.Open, DraftEntry: { } draftEntry })
            return;

        var reference = attempt.Create.Reference;
        var deleteKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
        NotDeleted? notDeleted;
        try
        {
            notDeleted = await DiscardDraftDetailedAsync(TargetOf(invoice), draftEntry, reference, userName);
        }
        catch (DefaultException e) when (HasMark(e, DraftBecameNoteMark))
        {
            // O esboço virou nota (ou não deu para conferir): o ciclo segue aberto; nota viva → a recusa dela.
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: texts.Unconfirmed);
            if (await ProbeForLeftoverAsync(invoice) is { LiveNote: { } becameLive })
                throw new DefaultException(liveNoteRefusal(becameLive));
            throw new DefaultException(leftoverTexts.LeftoverUnconfirmed);
        }
        catch
        {
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: texts.Unconfirmed);
            throw;
        }

        if (notDeleted is not null)
        {
            // O esboço velho continua lá. Recusa do SAP → o motivo dele e o que fazer; procura ou resposta que falhou →
            // texto neutro (fica para a limpeza ou a próxima tentativa).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Failed, draftEntry, error: notDeleted.Reason);
            throw new DefaultException(notDeleted.RefusedBySap
                ? string.Format(leftoverTexts.LeftoverDraftDeleteRefused, draftEntry, notDeleted.Reason.TrimEnd('.', ' '), retryVerb)
                : string.Format(leftoverTexts.DraftNotDeleted, notDeleted.Reason.TrimEnd('.', ' ')));
        }

        await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, draftEntry);
    }

    /// <summary>
    /// RR1: só o ciclo mais recente conta, e só quando ainda há algo pendente no SAP — nota viva, esboço aberto, efetivação
    /// ou criação incerta dentro do tempo mínimo. Ciclo que nada mais fecha (criação que expirou sem esboço, esboço que
    /// sumiu) não trava. Sem ciclo aberto, nenhuma leitura no SAP; escrita bloqueada ou leitura que falha → recusa (não
    /// dá para conferir).
    /// </summary>
    internal async Task<bool> HasPendingAttemptAsync(PurchaseInvoice invoice)
    {
        if (await log.LastOpenCreateAsync(invoice.Key, RequestType) is null)
            return false;

        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        if (await ProbeForLeftoverAsync(invoice) is not { } attempt)
            return false;
        if (attempt.LiveNote is not null || attempt.DraftState == SapDraftState.Open)
            return true;

        var conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
            attempt.Create.Reference);
        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            return true;

        return attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
               && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock);
    }

    /// <summary>A sonda para Excluir/Cancelar: falha de leitura vira a recusa de leitura do SAP (G1).</summary>
    private async Task<PreviousAttempt?> ProbeForLeftoverAsync(PurchaseInvoice invoice)
    {
        try
        {
            return await ProbePreviousAttemptAsync(invoice);
        }
        catch (DefaultException e) when (HasMark(e, ProbeReadFailedMark))
        {
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    // ---------- leituras ----------

    /// <summary>Leitura do banco do SAP: falha de conexão/tempo vira a recusa de negócio, sem nada lançado.</summary>
    internal async Task<T> ReadSapAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao ler o banco do SAP para a " + Noun + ".");
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    /// <summary>Utilizações sem cobrança (<c>OUSG.FreeChrgBP = 'Y'</c>) das linhas.</summary>
    internal Task<IReadOnlySet<int>> FreeOfChargeAsync(IReadOnlyList<PurchaseInvoiceItem> ordered)
    {
        var usages = ordered.Where(l => l.UsageCode is not null).Select(l => l.UsageCode!.Value).ToList();
        return ReadSapAsync(() => reader.FreeOfChargeUsagesAsync(usages));
    }

    internal Task<Branch> BranchAsync(string? branchCode) =>
        db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == branchCode);

    /// <summary>UF do veículo do documento (o mesmo campo que a venda envia).</summary>
    internal async Task<string?> VehicleStateAsync(string? truckCode)
    {
        if (string.IsNullOrWhiteSpace(truckCode))
            return null;

        var truck = await db.Context.Trucks.AsNoTracking().Include(t => t.State).FirstOrDefaultAsync(t => t.Code == truckCode);
        return truck?.State?.Abbreviation;
    }
}
