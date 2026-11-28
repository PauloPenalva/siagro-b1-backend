using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Nota fiscal (OINV) nascida de um esboço, pelo <c>OINV.draftKey</c> (R24, coluna conferida no banco real em
/// 28/11/2026). Segunda fonte, ao lado da busca pela referência em <c>Comments</c> (que alguém pode editar no SAP):
/// sincronização, "Transmitir" e estorno/cancelamento/exclusão a usam quando a referência não acha a nota.
/// </summary>
/// <remarks>
/// Lê por SQL o banco da própria empresa (<see cref="SapErpDbContext"/>, o <c>ConnectionStrings:SapDB</c>), sem Service
/// Layer. Por isso não precisa da guarda de ambiente das leituras pela Service Layer: o SapDB é, por definição, a
/// empresa do Siagro — a guarda existe justamente para a Service Layer não responder por outra empresa.
/// </remarks>
public class SapInvoiceDraftKeyLookup(SapErpDbContext sap)
{
    /// <summary>
    /// A nota do esboço <paramref name="draftEntry"/>, nunca o documento de cancelamento (<c>CANCELED = 'C'</c>). Se houver
    /// mais de uma, a não cancelada; depois a de maior DocEntry. Filial (<c>BPLId</c>) conferida quando o código do Siagro
    /// é numérico (o Branch.Code é o BPLId como texto). Linhas não lidas: só o necessário para a adoção.
    /// </summary>
    public virtual async Task<SapDocumentResult?> FindInvoiceByDraftKeyAsync(int draftEntry, string? branchCode,
        CancellationToken ct = default)
    {
        var query = sap.SapInvoices.AsNoTracking()
            .Where(i => i.DraftKey == draftEntry && (i.Canceled == null || i.Canceled != "C"));

        // Mesma leitura do código da filial do esboço (SapSalesInvoiceDraftBuilder): "01" é o BPLId 1.
        if (int.TryParse(branchCode?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            query = query.Where(i => i.BPLId == branchId);

        var row = await query
            .OrderBy(i => i.Canceled == "N" ? 0 : 1)
            .ThenByDescending(i => i.DocEntry)
            .Select(i => new { i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr })
            .FirstOrDefaultAsync(ct);

        return row is null
            ? null
            : new SapDocumentResult(row.DocEntry, row.DocNum, row.DocTotal, row.Serial, row.SeriesStr, []);
    }
}
