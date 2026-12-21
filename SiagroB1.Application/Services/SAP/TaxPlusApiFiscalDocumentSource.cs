using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Situação da NF-e lida pela API do TaxPlus (GAC-1226), uma chamada por nota e em sequência: a API só consulta por
/// lote. A situação vem do <c>statusId</c> do documento, nunca da linha mais recente do histórico. Falha da API em
/// uma nota deixa só ela de fora do resultado (nota sem informação = não autorizada, tenta-se na rodada seguinte).
/// </summary>
public class TaxPlusApiFiscalDocumentSource(ITaxPlusApiClient api, TaxPlusBatchResolver resolver,
    TaxPlusInvoiceProbeBuilder probes, ILogger<TaxPlusApiFiscalDocumentSource> logger) : ISapFiscalDocumentSource
{
    /// <summary>Falhas transitórias seguidas numa mesma consulta que param as perguntas do restante (API pendurada).</summary>
    public const int ConsecutiveTransientFailureLimit = 3;

    public bool IsAvailable => true;

    public bool QueriesPerDocument => true;

    private readonly List<int> _failed = [];

    /// <inheritdoc />
    public IReadOnlyCollection<int> LastFailedDocEntries => _failed;

    public async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, SapFiscalDocumentInfo>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(invoices, ct))
            result[docEntry] = Map(resolved.Document);
        return result;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(invoices, ct))
            result[docEntry] = [Map(resolved.Document)];
        return result;
    }

    /// <summary>
    /// Notas de crédito das devoluções (ORIN, GAC-1226 fatia 2): lote de tipo 14 (<c>&lt;entidade&gt;14&lt;DocEntry&gt;</c>),
    /// confirmado com cliente e número do ORIN. Mesmas regras da nota de saída: uma chamada por nota, o disjuntor das
    /// falhas transitórias, mais de uma entidade confirmando = sem informação.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
        IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default)
    {
        var result = new Dictionary<int, SapFiscalDocumentInfo>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(creditMemos, ct, SapMarketingDocument.CreditMemo))
            result[docEntry] = Map(resolved.Document);
        return result;
    }

    /// <summary>
    /// Notas de entrada próprias (OPCH, contra-nota do produtor, GAC-1226 fatia 4): lote de tipo 18
    /// (<c>&lt;entidade&gt;18&lt;DocEntry&gt;</c>), confirmado com fornecedor e número do OPCH. Mesmas regras da nota de crédito.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> purchaseInvoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, SapFiscalDocumentInfo>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(purchaseInvoices, ct, SapMarketingDocument.PurchaseInvoice))
            result[docEntry] = Map(resolved.Document);
        return result;
    }

    public bool KnowsPurchaseInvoices => true;

    /// <summary>
    /// Notas de crédito de fornecedor (ORPC, GAC-1226 fatia 5): lote de tipo 19 (<c>&lt;entidade&gt;19&lt;DocEntry&gt;</c>, ex.:
    /// 93191687), confirmado com fornecedor e número do ORPC. Mesmas regras da nota de entrada.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseCreditNotesAsync(
        IReadOnlyCollection<SapInvoiceRef> creditNotes, CancellationToken ct = default)
    {
        var result = new Dictionary<int, SapFiscalDocumentInfo>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(creditNotes, ct, SapMarketingDocument.PurchaseCreditNote))
            result[docEntry] = Map(resolved.Document);
        return result;
    }

    public bool KnowsPurchaseCreditNotes => true;

    public async Task<IReadOnlyDictionary<int, string>> GetInvoicePurposesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, string>();
        await foreach (var (docEntry, resolved) in ResolveAllAsync(invoices, ct))
        {
            if (resolved.Document.StatusId != TaxPlusStatus.Authorized) continue;
            try
            {
                var purpose = InvOneFiscalDocumentSource.ReadPurposeFromXml(await api.GetXmlAsync(resolved.BatchId, ct));
                if (purpose != null) result[docEntry] = purpose;
            }
            catch (TaxPlusApiException ex)
            {
                logger.LogWarning(ex, "TaxPlus: XML da nota {DocEntry} indisponível; finalidade não lida.", docEntry);
            }
        }

        return result;
    }

    /// <summary>Documento do TaxPlus no formato da fonte fiscal (também usado pelo cancelamento).</summary>
    public static SapFiscalDocumentInfo Map(TaxPlusDocument document)
    {
        var status = document.StatusId;
        var authorization = document.History
            .Where(h => h.StatusId == TaxPlusStatus.Authorized && !string.IsNullOrWhiteSpace(h.Protocol))
            .OrderByDescending(h => h.ReturnedAt ?? h.AddedAt ?? DateTime.MinValue)
            .FirstOrDefault();
        var rejected = TaxPlusStatus.IsRejected(status);

        string? reason = null;
        if (rejected)
            reason = document.History.Where(h => h.StatusId == status)
                .OrderByDescending(h => h.AddedAt ?? DateTime.MinValue)
                .Select(h => h.Text?.Trim()).FirstOrDefault(t => !string.IsNullOrEmpty(t));
        else if (status == TaxPlusStatus.Authorized)
            reason = authorization?.Text?.Split('\n')[0].Trim();

        return new SapFiscalDocumentInfo(document.DocEntry, document.AccessKey, status == TaxPlusStatus.Authorized,
            TaxPlusStatus.IsCancelled(status), authorization?.Protocol, rejected, reason,
            authorization == null ? null : authorization.ReturnedAt ?? authorization.AddedAt,
            CompanyScoped: true, Denied: status == TaxPlusStatus.Denied);
    }

    /// <summary>
    /// Uma nota por vez; falha da API é registrada (sem token) e a nota fica de fora. Disjuntor: depois de
    /// <see cref="ConsecutiveTransientFailureLimit"/> falhas transitórias seguidas, as notas restantes nem são perguntadas
    /// (ficam sem informação), com um log só: cada pergunta à API pendurada esperaria o timeout inteiro. Resposta (mesmo
    /// nota não encontrada) zera a contagem; falha não transitória (recusa) não conta.
    /// </summary>
    private async IAsyncEnumerable<(int DocEntry, (string BatchId, TaxPlusDocument Document) Resolved)> ResolveAllAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, [EnumeratorCancellation] CancellationToken ct,
        SapMarketingDocument document = SapMarketingDocument.Invoice)
    {
        // Falhas desta consulta (só a consulta na hora as lê): o resultado da rodada não muda.
        _failed.Clear();
        var built = (await probes.BuildAsync(invoices, document, ct)).Values.ToList();
        var transientInARow = 0;
        for (var i = 0; i < built.Count; i++)
        {
            var probe = built[i];
            (string BatchId, TaxPlusDocument Document)? resolved;
            try
            {
                resolved = await resolver.ResolveAsync(api, probe, ct);
                transientInARow = 0;
            }
            catch (TaxPlusApiException ex)
            {
                logger.LogWarning(ex, "TaxPlus: consulta da nota {DocEntry} falhou (transitória: {Transient}).",
                    probe.DocEntry, ex.Transient);
                _failed.Add(probe.DocEntry);
                if (ex.Transient && ++transientInARow >= ConsecutiveTransientFailureLimit)
                {
                    // Disjuntor aberto: as que nem foram perguntadas também ficaram sem resposta por falha.
                    _failed.AddRange(built.Skip(i + 1).Select(p => p.DocEntry));
                    logger.LogWarning(
                        "TaxPlus: {Failures} falhas transitórias seguidas; as {Remaining} nota(s) restante(s) ficam sem informação nesta consulta.",
                        transientInARow, built.Count - i - 1);
                    break;
                }

                continue;
            }

            if (resolved is { } value) yield return (probe.DocEntry, value);
        }
    }
}
