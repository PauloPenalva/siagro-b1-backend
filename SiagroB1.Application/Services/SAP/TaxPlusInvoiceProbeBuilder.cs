using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta, para cada nota do SAP, os dados que o <see cref="TaxPlusBatchResolver"/> usa para confirmar a entidade
/// emissora: cliente e número (OINV) e CNPJ da filial (<c>Branch.Code</c> é o <c>OINV.BPLId</c> em texto). A chave de
/// acesso fica vazia: quem a conhece a preenche com <c>with</c>.
/// </summary>
public class TaxPlusInvoiceProbeBuilder(SapErpDbContext sap, AppDbContext app)
{
    /// <summary>Uma sonda por DocEntry pedido; nota que o SAP não devolve fica só com DocEntry e filial.</summary>
    public async Task<IReadOnlyDictionary<int, TaxPlusInvoiceProbe>> BuildAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, TaxPlusInvoiceProbe>();
        if (invoices.Count == 0) return result;

        var docEntries = invoices.Select(i => i.DocEntry).Distinct().ToList();
        var rows = (await sap.SapInvoices.AsNoTracking()
                .Where(i => docEntries.Contains(i.DocEntry))
                .Select(i => new { i.DocEntry, i.CardCode, i.Serial })
                .ToListAsync(ct))
            .ToDictionary(r => r.DocEntry);

        var codes = invoices.Where(i => i.BranchId.HasValue).Select(i => i.BranchId!.Value.ToString()).Distinct().ToList();
        var taxIds = (await app.Branchs.AsNoTracking()
                .Where(b => codes.Contains(b.Code!))
                .Select(b => new { b.Code, b.TaxId })
                .ToListAsync(ct))
            .ToDictionary(b => b.Code!, b => b.TaxId);

        foreach (var invoice in invoices)
        {
            rows.TryGetValue(invoice.DocEntry, out var row);
            string? taxId = null;
            if (invoice.BranchId is int branch) taxIds.TryGetValue(branch.ToString(), out taxId);
            result[invoice.DocEntry] = new TaxPlusInvoiceProbe(invoice.DocEntry, invoice.BranchId, row?.CardCode,
                row?.Serial?.ToString(), null, string.IsNullOrWhiteSpace(taxId) ? null : taxId);
        }

        return result;
    }

    /// <summary>
    /// Sonda da nota de um documento de saída do Siagro (XML/DANFE e cancelamento): a filial é o <c>BranchCode</c> do
    /// documento (o <c>OINV.BPLId</c> em texto) e a chave de acesso é a já gravada nele.
    /// </summary>
    public async Task<TaxPlusInvoiceProbe> BuildForSalesInvoiceAsync(int docEntry, string? branchCode, string? accessKey,
        CancellationToken ct = default)
    {
        int? branchId = int.TryParse(branchCode?.Trim(), out var branch) ? branch : null;
        var probe = (await BuildAsync([new SapInvoiceRef(docEntry, branchId)], ct))[docEntry];
        return probe with { AccessKey = string.IsNullOrWhiteSpace(accessKey) ? null : accessKey.Trim() };
    }
}
