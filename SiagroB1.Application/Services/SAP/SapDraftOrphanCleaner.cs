using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
/// <item>o esboço atual de qualquer documento (<c>SalesInvoice.SapDraftEntry</c>);</item>
/// <item>um esboço que virou nota (achada pela referência ou pelo <c>OINV.draftKey</c>, R24): fica para uma pessoa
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
/// </remarks>
public class SapDraftOrphanCleaner(AppDbContext context, ISapServiceLayerClient serviceLayer, SapDocumentRequestLog requests,
    TimeProvider clock, ILogger<SapDraftOrphanCleaner> logger, SapServiceLayerOptions options,
    SapInvoiceDraftKeyLookup? draftKeyLookup = null)
{
    /// <summary>Idade mínima do pedido: protege o faturamento em andamento (chamada ao SAP + commit).</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(15);

    private const string CleanerUser = SapInvoiceSyncService.SyncUser;

    /// <summary>Começo do <c>LastError</c> do pedido já tratado por esta limpeza: marca de "resolvido", sem coluna nova.</summary>
    public const string ResolvedPrefix = "Limpeza de esboços:";

    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (options.WriteBlockReason is not null)
            return;

        // O registro grava CreatedAt com DateTime.Now (hora local do servidor): a comparação é em hora local.
        var cutoff = clock.GetLocalNow().DateTime - MinimumAge;

        var candidates = await context.SapDocumentRequests.AsNoTracking()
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
            .Where(r => r.SapDraftEntry == null || !context.SalesInvoices.Any(s => s.SapDraftEntry == r.SapDraftEntry))
            // Já apagado (pelo estorno/cancelamento/exclusão ou por esta limpeza).
            .Where(r => !context.SapDocumentRequests.Any(d =>
                d.Operation == SapRequestOperation.DeleteDraft && d.Status == SapRequestStatus.Succeeded
                && d.DocumentKey == r.DocumentKey && d.Reference == r.Reference))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);

        for (var i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var request = candidates[i];

            try
            {
                await CleanAsync(request, ct);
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

    private async Task CleanAsync(SapDocumentRequest request, CancellationToken ct)
    {
        var document = await context.SalesInvoices.AsNoTracking()
            .Where(s => s.Key == request.DocumentKey)
            .Select(s => new { s.CardCode, s.SapDraftEntry, s.SapDocEntry, s.InvoiceNumber })
            .FirstOrDefaultAsync(ct);
        var cardCode = string.IsNullOrWhiteSpace(document?.CardCode) ? null : document.CardCode;

        // Devolução (GAC-1226 fatia 2): o esboço é de nota de crédito, e é em CreditNotes que ele vira nota.
        var kind = request.DocumentType == SapRequestDocumentType.SalesReturn
            ? SapMarketingDocument.CreditMemo
            : SapMarketingDocument.Invoice;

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
        if (draft is null)
        {
            // Nada a apagar. O status fica: um pedido Succeeded criou mesmo o esboço (apagado depois por outro caminho).
            await requests.CloseAsync(request.Key, request.Status,
                error: $"{ResolvedPrefix} nenhum esboço aberto nem nota com esta referência no SAP; nada a apagar.");
            return;
        }

        // Pedido incerto cujo esboço é o atual de um documento (a gravação do pedido se perdeu): não é órfão.
        if (await context.SalesInvoices.AsNoTracking().AnyAsync(s => s.SapDraftEntry == draft.DocEntry, ct))
        {
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, draftEntry: draft.DocEntry);
            return;
        }

        // O texto do Comments da nota pode ter sido editado no SAP: o draftKey ainda liga a nota ao esboço. Nota achada
        // → nunca apaga (o SAP apagaria até o esboço efetivado); fica para conferência. A leitura é do OINV: não vale
        // para o esboço de nota de crédito (achado acima entre os esboços ABERTOS, ainda não efetivado).
        if (kind == SapMarketingDocument.Invoice && draftKeyLookup is not null
            && await draftKeyLookup.FindInvoiceByDraftKeyAsync(draft.DocEntry, ct) is { } converted)
        {
            logger.LogError(
                "Esboço órfão {DraftEntry} do pedido {RequestKey} (referência {Reference}) já virou a nota {DocEntry}/{DocNum} no SAP (draftKey): precisa de conferência.",
                draft.DocEntry, request.Key, request.Reference, converted.DocEntry, converted.DocNum);
            await requests.CloseAsync(request.Key, SapRequestStatus.Succeeded, docEntry: converted.DocEntry, error:
                $"{ResolvedPrefix} o esboço {draft.DocEntry} virou a nota {converted.DocNum} (DocEntry {converted.DocEntry}) no SAP (draftKey); nada apagado. Precisa de conferência.");
            return;
        }

        await DeleteAsync(request, draft.DocEntry, ct);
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

    private async Task DeleteAsync(SapDocumentRequest request, int draftEntry, CancellationToken ct)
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
            await requests.CloseAsync(deletion, status, draftEntry, error: $"Limpeza de esboços: {e.Message}");
            throw;
        }

        await requests.CloseAsync(deletion, SapRequestStatus.Succeeded, draftEntry);
        logger.LogWarning("Esboço órfão {DraftEntry} (referência {Reference}) apagado no SAP.", draftEntry, request.Reference);
    }
}
