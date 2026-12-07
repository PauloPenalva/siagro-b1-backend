using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Limpeza dos esboços de nota órfãos no SAP (GAC-1226 parte B, spec §8.6): esboço criado pelo faturamento que ficou
/// no SAP sem documento no Siagro — faturamento desfeito cuja compensação falhou, timeout na criação, queda do processo
/// entre a resposta do SAP e o commit. Roda no fim de cada rodada da sincronização, por empresa, só com a Service Layer
/// liberada para gravar.
/// </summary>
/// <remarks>
/// <b>Nunca apaga:</b>
/// <list type="bullet">
/// <item>o esboço de um faturamento em andamento: só pedidos com mais de <see cref="MinimumAge"/>;</item>
/// <item>o esboço atual de qualquer documento do tipo do pedido (<c>SalesInvoice.SapDraftEntry</c>,
/// <c>PurchaseInvoice.SapDraftEntry</c>);</item>
/// <item>um esboço que virou nota (achada pela referência ou pelo <c>draftKey</c> do OINV/ORIN/OPCH, R24): fica para uma pessoa
/// olhar.</item>
/// </list>
/// <para>
/// Candidatos: pedidos <c>CreateDraft</c> <c>Succeeded</c> com esboço e, também, <c>Pending</c>/<c>Unknown</c> (o esboço
/// pode existir sem o Siagro saber o número). "Resolvido" fica gravado no próprio registro de pedidos, sem coluna nova,
/// para cada órfão ser tratado uma vez só:
/// </para>
/// <list type="bullet">
/// <item>esboço apagado → pedido <c>DeleteDraft</c> <c>Succeeded</c> com a mesma referência e documento (o mesmo rastro
/// que o estorno deixa, e por isso o esboço apagado pelo estorno também não é candidato);</item>
/// <item>virou nota → <c>SapDocEntry</c> gravado no próprio pedido de criação (com o aviso em <c>LastError</c> quando
/// a nota não é a do documento);</item>
/// <item>é o esboço atual do documento → pedido de criação completado (<c>Succeeded</c> com o esboço);</item>
/// <item>nada no SAP → o status do pedido fica como está (o esboço FOI criado, se era Succeeded) e o <c>LastError</c>
/// recebe o texto começando por <see cref="ResolvedPrefix"/>, que a consulta dos candidatos exclui.</item>
/// </list>
/// <para>
/// O cliente do documento estreita a busca pela referência; sem documento (faturamento desfeito) a busca é só pela
/// referência, que é aleatória e única por pedido.
/// </para>
/// <para>
/// O pedido da devolução (<see cref="SapRequestDocumentType.SalesReturn"/>, GAC-1226 fatia 2) é de nota de crédito: o
/// esboço é procurado entre os esboços de nota de crédito e a nota em <c>CreditNotes</c>, nunca em <c>Invoices</c>.
/// </para>
/// <para>
/// O pedido da nota de entrada de terceiro (<see cref="SapRequestDocumentType.PurchaseInvoice"/>, GAC-1226 fatia 3): o
/// esboço é procurado entre os esboços <c>oPurchaseInvoices</c>, a nota em OPCH (referência e <c>draftKey</c>), e o
/// documento e o "esboço atual" em <c>PurchaseInvoices</c> — nunca em <c>SalesInvoices</c>. Três regras a mais, só dele:
/// </para>
/// <list type="bullet">
/// <item>o pedido só é tratado com a trava <c>nfe:{DocumentKey}</c> tomada (a do Confirmar, Estornar, Cancelar e Excluir):
/// um Confirmar que a segura pode estar prestes a efetivar aquele esboço. Ocupada → fica para a próxima rodada, sem
/// erro. A trava é de sessão e não reentrante: nada que roda sob ela aqui a toma de novo;</item>
/// <item>depois do DELETE a nota é procurada de novo (referência e <c>draftKey</c>), como na exclusão guardada do
/// Confirmar: achada, ou procura falhada → o pedido <c>DeleteDraft</c> fica <c>Unknown</c> (o ciclo segue aberto e o
/// Confirmar/sincronização adota a nota; a limpeza nunca recria nada);</item>
/// <item>esboço apagado e conferido → <c>DeleteDraft</c> <c>Succeeded</c> com a referência do ciclo, que FECHA o ciclo para
/// a sonda da tentativa anterior do Confirmar (<see cref="SapDocumentRequestLog.LastOpenCreateAsync"/>).</item>
/// </list>
/// </remarks>
public class SapDraftOrphanCleaner(AppDbContext context, ISapServiceLayerClient serviceLayer, SapDocumentRequestLog requests,
    TimeProvider clock, ILogger<SapDraftOrphanCleaner> logger, SapServiceLayerOptions options,
    SapInvoiceDraftKeyLookup? draftKeyLookup = null, NfeNumberReservationService? emissionLock = null)
{
    /// <summary>Idade mínima do pedido: protege o faturamento em andamento (chamada ao SAP + commit).</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(15);

    private const string CleanerUser = SapInvoiceSyncService.SyncUser;

    /// <summary>Começo do <c>LastError</c> do pedido já tratado por esta limpeza: marca de "resolvido", sem coluna nova.</summary>
    public const string ResolvedPrefix = "Limpeza de esboços:";

    /// <summary>
    /// RR3: DELETE de esboço de nota de entrada que falhou sem recusa do SAP (sem resposta, rede) — texto de negócio no
    /// pedido; o técnico vai para o log. A venda e a devolução continuam com o texto de sempre.
    /// </summary>
    public const string PurchaseDeleteFailedError =
        ResolvedPrefix + " o SAP não respondeu ao pedido de exclusão do esboço; tentado de novo na próxima rodada.";

    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (options.WriteBlockReason is not null)
            return;

        // O registro grava CreatedAt com DateTime.Now (hora local do servidor): a comparação é em hora local.
        var cutoff = clock.GetLocalNow().DateTime - MinimumAge;

        var candidates = (await SaleCandidatesQuery(context, cutoff).ToListAsync(ct))
            .Concat(await PurchaseCandidatesQuery(context, cutoff).ToListAsync(ct))
            .Concat(await PurchaseCandidatesQuery(context, cutoff, SapRequestDocumentType.PurchaseReturn).ToListAsync(ct))
            .OrderBy(r => r.CreatedAt)
            .ToList();

        for (var i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var request = candidates[i];

            try
            {
                await CleanAsync(request, cutoff, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && SapServiceLayerError.StopsTheRound(e))
            {
                // Service Layer fora do ar ou login recusado: os demais ficam para a próxima rodada, com um log só —
                // repetir o login a cada pedido pode bloquear o usuário do SAP.
                logger.LogWarning(e, "Service Layer indisponível: {Count} esboço(s) órfão(s) ficam para a próxima rodada.",
                    candidates.Count - i);
                break;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Erro ligado a este pedido: não para os outros; ele continua candidato na próxima rodada.
                logger.LogError(e, "Falha ao conferir o esboço órfão do pedido {RequestKey} (referência {Reference}).",
                    request.Key, request.Reference);
            }
        }
    }

    /// <summary>A trava do documento chegou pelo DI (teste de registro).</summary>
    internal bool TakesDocumentLock => emissionLock is not null;

    /// <summary>
    /// Candidatos da nota de saída e da devolução, mais antigo primeiro (a consulta de antes da fatia 3, sem mudança);
    /// estática para o teste de tradução.
    /// </summary>
    internal static IQueryable<SapDocumentRequest> SaleCandidatesQuery(AppDbContext db, DateTime cutoff) =>
        db.SapDocumentRequests.AsNoTracking()
            .Where(r => (r.DocumentType == SapRequestDocumentType.SalesInvoice
                         || r.DocumentType == SapRequestDocumentType.SalesReturn)
                        && r.Operation == SapRequestOperation.CreateDraft
                        && r.CreatedAt <= cutoff
                        && r.SapDocEntry == null
                        && (r.LastError == null || !r.LastError.StartsWith(ResolvedPrefix))
                        && ((r.Status == SapRequestStatus.Succeeded && r.SapDraftEntry != null)
                            || r.Status == SapRequestStatus.Pending
                            || r.Status == SapRequestStatus.Unknown))
            // Esboço atual de algum documento: nem pergunta ao SAP.
            .Where(r => r.SapDraftEntry == null || !db.SalesInvoices.Any(s => s.SapDraftEntry == r.SapDraftEntry))
            // Já apagado (pelo estorno/cancelamento/exclusão ou por esta limpeza).
            .Where(r => !db.SapDocumentRequests.Any(d =>
                d.Operation == SapRequestOperation.DeleteDraft && d.Status == SapRequestStatus.Succeeded
                && d.DocumentKey == r.DocumentKey && d.Reference == r.Reference))
            .OrderBy(r => r.CreatedAt);

    /// <summary>
    /// Candidatos da nota de entrada, mais antigo primeiro; estática para o teste de tradução. Só ciclo ABERTO, pela regra
    /// de <see cref="SapDocumentRequestLog.OpenCycleCreatesQuery"/> (a mesma da sonda do Confirmar): estornar ou cancelar
    /// o documento — pelo Siagro ou pela sincronização depois do cancelamento no SAP — grava <c>CancelInvoice</c>
    /// <c>Succeeded</c> com a referência do ciclo e o tira daqui, como o <c>DeleteDraft</c> <c>Succeeded</c>. O "esboço
    /// atual" é conferido em <c>PurchaseInvoices</c>.
    /// </summary>
    internal static IQueryable<SapDocumentRequest> PurchaseCandidatesQuery(AppDbContext db, DateTime cutoff,
        SapRequestDocumentType type = SapRequestDocumentType.PurchaseInvoice) =>
        SapDocumentRequestLog.OpenCycleCreatesQuery(db, type)
            .Where(r => r.CreatedAt <= cutoff
                        && r.SapDocEntry == null
                        && (r.LastError == null || !r.LastError.StartsWith(ResolvedPrefix))
                        && ((r.Status == SapRequestStatus.Succeeded && r.SapDraftEntry != null)
                            || r.Status == SapRequestStatus.Pending
                            || r.Status == SapRequestStatus.Unknown))
            .Where(r => r.SapDraftEntry == null || !db.PurchaseInvoices.Any(p => p.SapDraftEntry == r.SapDraftEntry))
            .OrderBy(r => r.CreatedAt);

    private async Task CleanAsync(SapDocumentRequest request, DateTime cutoff, CancellationToken ct)
    {
        if (!IsPurchase(request.DocumentType))
        {
            await CleanUnlockedAsync(request, ct);
            return;
        }

        // Nota de entrada: a trava do documento ANTES de ler o documento (o que um Confirmar acabou de gravar já aparece
        // na leitura). Tomada também sem documento: o Excluir a segura enquanto apaga o esboço dele.
        var (acquired, held) = await TryLockDocumentAsync(request.DocumentKey);
        if (!acquired)
        {
            logger.LogInformation(
                "Esboço do pedido {RequestKey} (referência {Reference}): o documento {DocumentKey} está em uso por outra operação; fica para a próxima rodada.",
                request.Key, request.Reference, request.DocumentKey);
            return;
        }

        await using var _ = held;

        // A lista foi lida antes da trava: quem a segurava (Confirmar, Excluir) pode ter fechado o ciclo ou mudado o
        // pedido. Relido sob a trava; deixou de ser candidato → nada (e nada sobrescrito com o status lido antes).
        var current = await PurchaseCandidatesQuery(context, cutoff, request.DocumentType)
            .FirstOrDefaultAsync(r => r.Key == request.Key, ct);
        if (current is null)
            return;

        await CleanUnlockedAsync(current, ct);
    }

    /// <summary>
    /// A trava <c>nfe:{Key}</c> do documento. Ocupada: <c>Acquired = false</c>. Sem o serviço de trava (testes antigos),
    /// segue sem ela. Falha ao abrir a trava (banco fora) sobe: o pedido continua candidato na próxima rodada.
    /// </summary>
    private async Task<(bool Acquired, IAsyncDisposable? Lock)> TryLockDocumentAsync(Guid documentKey)
    {
        if (emissionLock is null)
            return (true, null);

        try
        {
            return (true, await emissionLock.AcquireEmissionLockAsync(documentKey));
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            return (false, null);
        }
    }

    /// <summary>
    /// Pedido do Documento de Entrada: a nota de entrada de terceiro, a contra-nota e a devolução de compra (GAC-1226
    /// fatia 5) — documento em <c>PurchaseInvoices</c>, esboço em <c>oPurchase...</c>.
    /// </summary>
    private static bool IsPurchase(SapRequestDocumentType type) =>
        type is SapRequestDocumentType.PurchaseInvoice or SapRequestDocumentType.PurchaseReturn;

    private static bool IsPurchase(SapMarketingDocument kind) =>
        kind is SapMarketingDocument.PurchaseInvoice or SapMarketingDocument.PurchaseCreditNote;

    private sealed record DocumentSnapshot(string? CardCode, int? SapDraftEntry, int? SapDocEntry, string? InvoiceNumber);

    /// <summary>
    /// O documento do pedido na tabela do tipo: <c>PurchaseInvoices</c> para a nota de entrada, <c>SalesInvoices</c> para
    /// a saída e a devolução.
    /// </summary>
    private Task<DocumentSnapshot?> DocumentOfAsync(SapDocumentRequest request, CancellationToken ct) =>
        IsPurchase(request.DocumentType)
            ? context.PurchaseInvoices.AsNoTracking()
                .Where(p => p.Key == request.DocumentKey)
                .Select(p => new DocumentSnapshot(p.CardCode, p.SapDraftEntry, p.SapDocEntry, p.InvoiceNumber))
                .FirstOrDefaultAsync(ct)
            : context.SalesInvoices.AsNoTracking()
                .Where(s => s.Key == request.DocumentKey)
                .Select(s => new DocumentSnapshot(s.CardCode, s.SapDraftEntry, s.SapDocEntry, s.InvoiceNumber))
                .FirstOrDefaultAsync(ct);

    /// <summary>O esboço é o atual de algum documento do mesmo tipo do pedido.</summary>
    private Task<bool> IsCurrentDraftAsync(SapRequestDocumentType type, int draftEntry, CancellationToken ct) =>
        IsPurchase(type)
            ? context.PurchaseInvoices.AsNoTracking().AnyAsync(p => p.SapDraftEntry == draftEntry, ct)
            : context.SalesInvoices.AsNoTracking().AnyAsync(s => s.SapDraftEntry == draftEntry, ct);

    private async Task CleanUnlockedAsync(SapDocumentRequest request, CancellationToken ct)
    {
        var document = await DocumentOfAsync(request, ct);
        var cardCode = string.IsNullOrWhiteSpace(document?.CardCode) ? null : document.CardCode;

        // Devolução (GAC-1226 fatia 2): o esboço é de nota de crédito, e é em CreditNotes que ele vira nota; nota de
        // entrada (fatia 3): esboço oPurchaseInvoices, nota em PurchaseInvoices. O mapeamento é o do registro de pedidos.
        var kind = SapDocumentRequestLog.KindOf(request.DocumentType);

        var invoice = kind == SapMarketingDocument.Invoice
            ? await serviceLayer.FindInvoiceByReferenceAsync(request.Reference, cardCode, ct)
            : await serviceLayer.FindDocumentByReferenceAsync(kind, request.Reference, cardCode, ct);
        if (invoice is not null)
        {
            if (document is null)
                await InvoiceWithoutDocumentAsync(request, invoice);
            else
                await InvoiceOfExistingDocumentAsync(request, invoice, document.SapDocEntry, document.SapDraftEntry,
                    document.InvoiceNumber);
            return;
        }

        var draft = kind == SapMarketingDocument.Invoice
            ? await serviceLayer.FindDraftByReferenceAsync(request.Reference, cardCode, ct)
            : await serviceLayer.FindDraftByReferenceAsync(request.Reference, cardCode, kind, ct);
        if (draft is null && IsPurchase(kind))
        {
            await NothingLeftOfPurchaseDraftAsync(request, kind, cardCode, ct);
            return;
        }

        if (draft is null)
        {
            // Nada a apagar. O status fica: um pedido Succeeded criou mesmo o esboço (apagado depois por outro caminho).
            await requests.CloseAsync(request.Key, request.Status,
                error: $"{ResolvedPrefix} nenhum esboço aberto nem nota com esta referência no SAP; nada a apagar.");
            return;
        }

        // Pedido incerto cujo esboço é o atual de um documento (a gravação do pedido se perdeu): não é órfão.
        if (await IsCurrentDraftAsync(request.DocumentType, draft.DocEntry, ct))
        {
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, draftEntry: draft.DocEntry);
            return;
        }

        // O texto do Comments da nota pode ter sido editado no SAP: o draftKey ainda liga a nota ao esboço. Nota achada
        // → nunca apaga (o SAP apagaria até o esboço efetivado); fica para conferência. A leitura é da tabela do tipo:
        // OINV para o esboço de nota de saída, ORIN para o de nota de crédito da devolução, OPCH para o da nota de entrada.
        if (draftKeyLookup is not null
            && await draftKeyLookup.FindByDraftKeyAsync(kind, draft.DocEntry, ct) is { } converted)
        {
            logger.LogError(
                "Esboço órfão {DraftEntry} do pedido {RequestKey} (referência {Reference}) já virou a nota {DocEntry}/{DocNum} no SAP (draftKey): precisa de conferência.",
                draft.DocEntry, request.Key, request.Reference, converted.DocEntry, converted.DocNum);
            // Nota de entrada: o esboço fica no pedido — é pelo draftKey dele que a sonda do Confirmar acha a nota.
            var convertedDraft = IsPurchase(kind) ? draft.DocEntry : (int?)null;
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, convertedDraft, converted.DocEntry, error:
                $"{ResolvedPrefix} o esboço {draft.DocEntry} virou a nota {converted.DocNum} (DocEntry {converted.DocEntry}) no SAP (draftKey); nada apagado. Precisa de conferência.");
            return;
        }

        await DeleteAsync(request, kind, cardCode, draft.DocEntry, ct);
    }

    /// <summary>
    /// Nota de entrada sem esboço aberto nem nota pela referência. O esboço conhecido (do pedido de criação ou do
    /// <c>DeleteDraft</c> do ciclo) ainda é conferido pelo <c>draftKey</c> em OPCH: nota achada → o pedido de criação
    /// recebe esboço e nota com o aviso de conferência, e o ciclo segue aberto para a adoção. Nada → o pedido é marcado
    /// resolvido como na venda — com prova (esboço conhecido e leitura por draftKey), Failed: o ciclo fecha (BE-M1) — e, se a exclusão do ciclo ficou <c>Unknown</c> (conferência de depois do DELETE que
    /// falhou), ela fecha <c>Succeeded</c>: o esboço sumiu sem virar nota, o ciclo fecha e a faixa do documento some — só
    /// quando o esboço é conhecido e a leitura por draftKey existe (sem isso o ciclo fica aberto).
    /// </summary>
    private async Task NothingLeftOfPurchaseDraftAsync(SapDocumentRequest request, SapMarketingDocument kind,
        string? cardCode, CancellationToken ct)
    {
        var deletion = await requests.LastOfReferenceAsync(request.DocumentKey, SapRequestOperation.DeleteDraft,
            request.DocumentType, request.Reference);
        var draftEntry = request.SapDraftEntry ?? deletion?.SapDraftEntry;

        if (draftEntry is { } entry && draftKeyLookup is not null
            && await draftKeyLookup.FindByDraftKeyAsync(kind, entry, ct) is { } converted)
        {
            logger.LogError(
                "Esboço {DraftEntry} do pedido {RequestKey} (referência {Reference}) já virou a nota {DocEntry}/{DocNum} no SAP (draftKey): precisa de conferência.",
                entry, request.Key, request.Reference, converted.DocEntry, converted.DocNum);
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, entry, converted.DocEntry,
                error: $"{ResolvedPrefix} o esboço {entry} virou a nota {converted.DocNum} (DocEntry {converted.DocEntry}) no SAP (draftKey); nada apagado. Precisa de conferência.");
            return;
        }

        // RR4: a busca pela referência usa o fornecedor ATUAL e o Comments; trocado um ou outro, o esboço aberto não aparece
        // por ela. Pelo DocEntry ele ainda está aberto → nunca "nada sobrou": vai para a exclusão guardada. N2: aqui a busca
        // pela referência sabidamente falha, então a leitura por draftKey é a ÚNICA conferência da nota antes/depois do
        // DELETE — sem ela nada é apagado e o ciclo fica aberto (abaixo, sem prova, como P5).
        if (draftEntry is { } open && draftKeyLookup is not null
            && await serviceLayer.GetDraftStateAsync(open, ct) == SapDraftState.Open)
        {
            logger.LogWarning("Esboço {DraftEntry} do pedido {RequestKey} aberto no SAP, mas não achado pela referência: apagado.",
                open, request.Key);
            await DeleteAsync(request, kind, cardCode, open, ct);
            return;
        }

        // BE-M1: com prova (o esboço conhecido, não aberto, e a leitura por draftKey disponível), o ciclo resolvido FECHA: o
        // pedido de criação fica Failed (o esboço sumiu sem virar nota). Sem prova, o status fica e o ciclo segue aberto (P5).
        var proven = draftEntry is not null && draftKeyLookup is not null;
        await requests.CloseAsync(request.Key, proven ? SapRequestStatus.Failed : request.Status,
            error: $"{ResolvedPrefix} nenhum esboço aberto nem nota com esta referência no SAP; nada a apagar.");

        // Só com prova (P5): o esboço conhecido E a leitura por draftKey disponível. Sem um dos dois, "nada pela referência"
        // não prova que o esboço não virou nota — o DeleteDraft fica Unknown e o ciclo, para a sonda do Confirmar.
        if (deletion is { Status: SapRequestStatus.Unknown } && draftEntry is not null && draftKeyLookup is not null)
            await requests.CloseAsync(deletion.Key, SapRequestStatus.Succeeded,
                error: $"{ResolvedPrefix} conferido depois: o esboço {draftEntry} não existe mais e não virou nota no SAP.");
    }

    /// <summary>Nunca apaga: uma nota existe no SAP sem documento no Siagro. Só uma pessoa resolve.</summary>
    private async Task InvoiceWithoutDocumentAsync(SapDocumentRequest request, SapDocumentResult invoice)
    {
        logger.LogError(
            "Esboço do pedido {RequestKey} (referência {Reference}) virou a nota {DocEntry}/{DocNum} no SAP sem documento no Siagro: precisa de análise.",
            request.Key, request.Reference, invoice.DocEntry, invoice.DocNum);
        // Succeeded: o esboço foi criado (e virou nota); o SapDocEntry no pedido o tira dos candidatos.
        await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, docEntry: invoice.DocEntry,
            error: $"{ResolvedPrefix} o esboço virou a nota {invoice.DocNum} (DocEntry {invoice.DocEntry}) no SAP sem documento no Siagro. Precisa de análise.");
    }

    /// <summary>
    /// O documento existe. A nota é dele quando já está nele, ou quando ele ainda não tem nota e a referência do esboço
    /// atual dele é a deste pedido (a sincronização a adota). Senão — inclusive quando a referência do esboço atual é
    /// desconhecida —, é uma nota a conferir: só uma pessoa resolve.
    /// </summary>
    private async Task InvoiceOfExistingDocumentAsync(SapDocumentRequest request, SapDocumentResult invoice,
        int? documentDocEntry, int? documentDraftEntry, string? invoiceNumber)
    {
        // "Do documento" só com prova: a nota já está nele, ou a referência deste pedido É a do esboço atual dele (casamento
        // não nulo). Referência do esboço atual desconhecida (o pedido dele perdeu o esboço) NÃO prova nada: carimbar o
        // esboço atual neste pedido faria a sincronização adotar esta nota com o esboço atual talvez ainda aberto — uma
        // segunda NF. Nunca se grava esboço no pedido daqui.
        var own = documentDocEntry == invoice.DocEntry;
        if (!own && documentDocEntry is null && documentDraftEntry is { } current)
            own = await requests.FindDraftReferenceAsync(request.DocumentKey, current, request.DocumentType) is { } currentReference
                  && currentReference == request.Reference;

        if (own)
        {
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, docEntry: invoice.DocEntry);
            return;
        }

        logger.LogError(
            "Esboço do pedido {RequestKey} (referência {Reference}) virou a nota {DocEntry}/{DocNum} no SAP, que não se sabe ser a do documento {Document}: precisa de conferência.",
            request.Key, request.Reference, invoice.DocEntry, invoice.DocNum, invoiceNumber);
        await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, docEntry: invoice.DocEntry,
            error: $"{ResolvedPrefix} o esboço virou a nota {invoice.DocNum} (DocEntry {invoice.DocEntry}) no SAP, que não se sabe ser a do documento {invoiceNumber}. Precisa de conferência.");
    }

    private async Task DeleteAsync(SapDocumentRequest request, SapMarketingDocument kind, string? cardCode, int draftEntry,
        CancellationToken ct)
    {
        var deletion = await requests.OpenAsync(request.DocumentKey, SapRequestOperation.DeleteDraft, request.Reference,
            CleanerUser, request.DocumentType);

        try
        {
            await serviceLayer.DeleteDraftAsync(draftEntry, ct);
        }
        catch (Exception e)
        {
            var status = e is SapResultUnknownException ? SapRequestStatus.Unknown : SapRequestStatus.Failed;
            // RR3: na nota de entrada só a recusa do SAP (DefaultException) vai como está; o resto vira texto de negócio.
            var error = IsPurchase(request.DocumentType) && e is not DefaultException
                ? PurchaseDeleteFailedError
                : $"Limpeza de esboços: {e.Message}";
            logger.LogWarning(e, "Limpeza: esboço {DraftEntry} (referência {Reference}) não apagado.", draftEntry, request.Reference);
            await requests.CloseAsync(deletion, status, draftEntry, error: error);
            throw;
        }

        if (IsPurchase(kind)
            && !await NoNoteAfterDeleteAsync(request, deletion, kind, cardCode, draftEntry, ct))
            return;

        await requests.CloseAsync(deletion, SapRequestStatus.Succeeded, draftEntry);
        logger.LogWarning("Esboço órfão {DraftEntry} (referência {Reference}) apagado no SAP.", draftEntry, request.Reference);
    }

    /// <summary>
    /// Nota de entrada, depois do DELETE: a nota do esboço procurada de novo, pela referência e pelo <c>draftKey</c> (a
    /// efetivação de um Confirmar pode ter terminado no SAP antes do DELETE, que então "apaga" o esboço já efetivado).
    /// Nada achado → verdadeiro (a exclusão fecha <c>Succeeded</c>, e com ela o ciclo). Nota achada → o pedido
    /// <c>DeleteDraft</c> fica <c>Unknown</c> (ciclo aberto, para o Confirmar/sincronização adotarem a nota) e o de criação
    /// recebe o esboço e a nota com o aviso de conferência. Procura falhada → <c>DeleteDraft</c> <c>Unknown</c> e a exceção
    /// sobe: o pedido de criação continua candidato e é conferido de novo na próxima rodada.
    /// </summary>
    private async Task<bool> NoNoteAfterDeleteAsync(SapDocumentRequest request, Guid deletion, SapMarketingDocument kind,
        string? cardCode, int draftEntry, CancellationToken ct)
    {
        SapDocumentResult? note;
        try
        {
            note = await serviceLayer.FindDocumentByReferenceAsync(kind, request.Reference, cardCode, ct);
            if (note is null && draftKeyLookup is not null)
                note = await draftKeyLookup.FindByDraftKeyAsync(kind, draftEntry, ct);
        }
        catch (Exception e)
        {
            // RR3: sem o texto técnico da exceção (vai para o log; a exceção sobe para a rodada).
            logger.LogWarning(e, "Limpeza: esboço {DraftEntry} apagado sem conferir se virou nota.", draftEntry);
            await requests.CloseAsync(deletion, SapRequestStatus.Unknown, draftEntry,
                error: $"{ResolvedPrefix} o esboço {draftEntry} foi apagado, mas não foi possível conferir no SAP se ele já tinha virado nota.");
            throw;
        }

        if (note is null)
            return true;

        logger.LogError(
            "Esboço órfão {DraftEntry} do pedido {RequestKey} (referência {Reference}) já tinha virado a nota {DocEntry}/{DocNum} no SAP quando foi apagado: precisa de conferência.",
            draftEntry, request.Key, request.Reference, note.DocEntry, note.DocNum);
        await requests.CloseAsync(deletion, SapRequestStatus.Unknown, draftEntry, note.DocEntry,
            // N1: este pedido é o mais recente do documento — pede conferência para aparecer na faixa (a regra RR2 esconde só o
            // resolvido). Só a nota de entrada passa por aqui.
            error: $"{ResolvedPrefix} o esboço {draftEntry} já tinha virado a nota {note.DocNum} (DocEntry {note.DocEntry}) no SAP. Precisa de conferência.");
        await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, draftEntry, note.DocEntry,
            error: $"{ResolvedPrefix} o esboço {draftEntry} virou a nota {note.DocNum} (DocEntry {note.DocEntry}) no SAP antes da exclusão; nada recriado. Precisa de conferência.");
        return false;
    }
}
