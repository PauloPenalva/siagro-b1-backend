using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Nota viva (não cancelada) de um esboço: DocEntry e número da NF (OINV.Serial).</summary>
public sealed record SapDraftKeyInvoice(int DocEntry, int? Serial);

/// <summary>Notas nascidas de um esboço: a escolhida para adotar e todas as vivas (não canceladas) do esboço.</summary>
/// <param name="Invoice">A nota a adotar (não cancelada primeiro, depois a de maior DocEntry).</param>
/// <param name="LiveInvoices">TODAS as notas não canceladas do esboço, por DocEntry; mais de uma = duplicada.</param>
public sealed record SapDraftKeyMatch(SapDocumentResult Invoice, IReadOnlyList<SapDraftKeyInvoice> LiveInvoices)
{
    /// <summary>DocEntry das notas vivas, em ordem.</summary>
    public IReadOnlyList<int> LiveDocEntries => LiveInvoices.Select(i => i.DocEntry).ToList();

    /// <summary>Mais de uma nota viva para o mesmo esboço (o SAP efetiva de novo um esboço já efetivado).</summary>
    public bool HasDuplicates => LiveInvoices.Count > 1;
}

/// <summary>
/// Nota fiscal (OINV) nascida de um esboço, pelo <c>OINV.draftKey</c> (R24, coluna conferida no banco real em
/// 27/11/2026). Segunda fonte, ao lado da busca pela referência em <c>Comments</c> (que alguém pode editar no SAP):
/// sincronização, "Transmitir", estorno/cancelamento/exclusão e a limpeza de órfãos a usam.
/// </summary>
/// <remarks>
/// Lê por SQL o banco da própria empresa (<see cref="SapErpDbContext"/>, o <c>ConnectionStrings:SapDB</c>), sem Service
/// Layer. Por isso não precisa da guarda de ambiente das leituras pela Service Layer: o SapDB é, por definição, a
/// empresa do Siagro — a guarda existe justamente para a Service Layer não responder por outra empresa.
/// <para>
/// Sem filtro de filial: DocEntry do esboço e draftKey são únicos no banco da empresa; filtrar só daria falso negativo.
/// </para>
/// <para>
/// Conferido na base de teste em 27/11/2026: o SAP efetiva de novo um esboço já efetivado e cria outra nota com o mesmo
/// draftKey (notas 310026 e 310027 do esboço 131416). Por isso o resultado traz todas as notas vivas do esboço.
/// </para>
/// </remarks>
public class SapInvoiceDraftKeyLookup(SapErpDbContext sap)
{
    /// <summary>A nota a adotar do esboço, ou nulo. Ver <see cref="FindInvoicesByDraftKeyAsync"/>.</summary>
    public async Task<SapDocumentResult?> FindInvoiceByDraftKeyAsync(int draftEntry, CancellationToken ct = default) =>
        (await FindInvoicesByDraftKeyAsync(draftEntry, ct))?.Invoice;

    /// <summary>
    /// O documento a adotar do esboço na tabela do tipo (<c>OINV</c> para nota de saída, <c>ORIN</c> para nota de
    /// crédito), ou nulo. Nunca procura na tabela do outro tipo.
    /// </summary>
    public async Task<SapDocumentResult?> FindByDraftKeyAsync(SapMarketingDocument document, int draftEntry,
        CancellationToken ct = default) =>
        (await FindAllByDraftKeyAsync(document, draftEntry, ct))?.Invoice;

    /// <summary>
    /// Documentos do esboço na tabela do tipo. A nota de saída passa por <see cref="FindInvoicesByDraftKeyAsync"/> (que os
    /// testes sobrescrevem para simular falha); a nota de crédito por <see cref="FindCreditMemosByDraftKeyAsync"/>; a
    /// nota de entrada de terceiro por <see cref="FindPurchaseInvoicesByDraftKeyAsync"/>.
    /// </summary>
    public Task<SapDraftKeyMatch?> FindAllByDraftKeyAsync(SapMarketingDocument document, int draftEntry,
        CancellationToken ct = default) =>
        document switch
        {
            SapMarketingDocument.Invoice => FindInvoicesByDraftKeyAsync(draftEntry, ct),
            SapMarketingDocument.CreditMemo => FindCreditMemosByDraftKeyAsync(draftEntry, ct),
            SapMarketingDocument.PurchaseInvoice => FindPurchaseInvoicesByDraftKeyAsync(draftEntry, ct),
            SapMarketingDocument.PurchaseCreditNote => FindPurchaseCreditNotesByDraftKeyAsync(draftEntry, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(document), document, null),
        };

    /// <summary>
    /// Notas do esboço <paramref name="draftEntry"/>, nunca o documento de cancelamento (<c>CANCELED = 'C'</c>). A
    /// escolhida: a não cancelada; depois a de maior DocEntry (a original cancelada só se for a única). Linhas não lidas.
    /// <c>DocTotal</c> nulo no banco vira <see cref="SapDocumentResult.TotalUnknown"/>: a adoção pula a conferência do
    /// total em vez de estourar na leitura.
    /// </summary>
    public virtual async Task<SapDraftKeyMatch?> FindInvoicesByDraftKeyAsync(int draftEntry, CancellationToken ct = default) =>
        Pick(await sap.SapInvoices.AsNoTracking()
            .Where(i => i.DraftKey == draftEntry && (i.Canceled == null || i.Canceled != "C"))
            .Select(i => new DraftKeyRow(i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr, i.Canceled))
            .ToListAsync(ct));

    /// <summary>
    /// Notas de crédito (ORIN) do esboço da devolução, com a mesma regra de <see cref="FindInvoicesByDraftKeyAsync"/>: o
    /// estorno (<c>CANCELED = 'C'</c>) nunca é a nota da devolução.
    /// </summary>
    public virtual async Task<SapDraftKeyMatch?> FindCreditMemosByDraftKeyAsync(int draftEntry, CancellationToken ct = default) =>
        Pick(await sap.SapCreditMemos.AsNoTracking()
            .Where(i => i.DraftKey == draftEntry && (i.Canceled == null || i.Canceled != "C"))
            .Select(i => new DraftKeyRow(i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr, i.Canceled))
            .ToListAsync(ct));

    /// <summary>
    /// Notas de entrada de terceiro (OPCH) do esboço, com a mesma regra de <see cref="FindInvoicesByDraftKeyAsync"/>: a
    /// linha de estorno (<c>CANCELED = 'C'</c>, draftKey nulo no SAP real) nunca é a nota (GAC-1226 fatia 3).
    /// </summary>
    public virtual async Task<SapDraftKeyMatch?> FindPurchaseInvoicesByDraftKeyAsync(int draftEntry,
        CancellationToken ct = default) =>
        Pick(await PurchaseInvoicesByDraftKeyQuery(sap, draftEntry).ToListAsync(ct));

    /// <summary>Consulta de <see cref="FindPurchaseInvoicesByDraftKeyAsync"/>, estática para o teste de tradução.</summary>
    internal static IQueryable<DraftKeyRow> PurchaseInvoicesByDraftKeyQuery(SapErpDbContext sap, int draftEntry) =>
        sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => i.DraftKey == draftEntry && (i.Canceled == null || i.Canceled != "C"))
            .Select(i => new DraftKeyRow(i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr, i.Canceled));

    /// <summary>
    /// Notas de crédito de fornecedor (ORPC) do esboço da devolução de compra, com a mesma regra das demais: o estorno
    /// (<c>CANCELED = 'C'</c>) nunca é a nota (GAC-1226 fatia 5).
    /// </summary>
    public virtual async Task<SapDraftKeyMatch?> FindPurchaseCreditNotesByDraftKeyAsync(int draftEntry,
        CancellationToken ct = default) =>
        Pick(await PurchaseCreditNotesByDraftKeyQuery(sap, draftEntry).ToListAsync(ct));

    /// <summary>Consulta de <see cref="FindPurchaseCreditNotesByDraftKeyAsync"/>, estática para o teste de tradução.</summary>
    internal static IQueryable<DraftKeyRow> PurchaseCreditNotesByDraftKeyQuery(SapErpDbContext sap, int draftEntry) =>
        sap.SapPurchaseCreditNotes.AsNoTracking()
            .Where(i => i.DraftKey == draftEntry && (i.Canceled == null || i.Canceled != "C"))
            .Select(i => new DraftKeyRow(i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr, i.Canceled));

    internal sealed record DraftKeyRow(int DocEntry, int DocNum, decimal? DocTotal, int? Serial, string? SeriesStr,
        string? Canceled);

    private static SapDraftKeyMatch? Pick(List<DraftKeyRow> rows)
    {
        if (rows.Count == 0)
            return null;

        var chosen = rows
            .OrderBy(i => i.Canceled == "Y" ? 1 : 0)
            .ThenByDescending(i => i.DocEntry)
            .First();
        var live = rows.Where(i => i.Canceled != "Y").OrderBy(i => i.DocEntry)
            .Select(i => new SapDraftKeyInvoice(i.DocEntry, i.Serial)).ToList();

        return new SapDraftKeyMatch(
            new SapDocumentResult(chosen.DocEntry, chosen.DocNum, chosen.DocTotal ?? 0m, chosen.Serial, chosen.SeriesStr, [],
                TotalUnknown: chosen.DocTotal is null),
            live);
    }
}
