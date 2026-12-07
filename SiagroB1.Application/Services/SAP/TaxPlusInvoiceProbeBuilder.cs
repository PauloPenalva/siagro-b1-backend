using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta, para cada nota do SAP, os dados que o <see cref="TaxPlusBatchResolver"/> usa para confirmar a entidade
/// emissora: cliente e número (OINV; ORIN para a nota de crédito da devolução; OPCH para a contra-nota) e CNPJ da filial (<c>Branch.Code</c> é o
/// <c>BPLId</c> em texto). A chave de acesso fica vazia: quem a conhece a preenche com <c>with</c>.
/// </summary>
public class TaxPlusInvoiceProbeBuilder(SapErpDbContext sap, AppDbContext app)
{
    /// <summary>Uma sonda por DocEntry pedido; nota que o SAP não devolve fica só com DocEntry e filial.</summary>
    public Task<IReadOnlyDictionary<int, TaxPlusInvoiceProbe>> BuildAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
        BuildAsync(invoices, SapMarketingDocument.Invoice, ct);

    /// <summary>
    /// O mesmo, para o tipo pedido: a nota de crédito (GAC-1226 fatia 2) tem DocEntry próprio e os dados vêm do ORIN, nunca
    /// do OINV com o mesmo número.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, TaxPlusInvoiceProbe>> BuildAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, SapMarketingDocument document, CancellationToken ct = default)
    {
        var result = new Dictionary<int, TaxPlusInvoiceProbe>();
        if (invoices.Count == 0) return result;

        var docEntries = invoices.Select(i => i.DocEntry).Distinct().ToList();
        var rows = (await BuildRowsQuery(sap, document, docEntries).ToListAsync(ct))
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
                row?.Serial?.ToString(), null, string.IsNullOrWhiteSpace(taxId) ? null : taxId, document);
        }

        return result;
    }

    /// <summary>Consulta dos dados da sonda na tabela do tipo pedido (OINV, ORIN, OPCH ou ORPC).</summary>
    internal static IQueryable<ProbeRow> BuildRowsQuery(SapErpDbContext sap, SapMarketingDocument document,
        List<int> docEntries) => document switch
    {
        SapMarketingDocument.CreditMemo => sap.SapCreditMemos.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry)).Select(i => new ProbeRow(i.DocEntry, i.CardCode, i.Serial)),
        SapMarketingDocument.PurchaseInvoice => sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry)).Select(i => new ProbeRow(i.DocEntry, i.CardCode, i.Serial)),
        SapMarketingDocument.PurchaseCreditNote => sap.SapPurchaseCreditNotes.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry)).Select(i => new ProbeRow(i.DocEntry, i.CardCode, i.Serial)),
        SapMarketingDocument.Invoice => sap.SapInvoices.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry)).Select(i => new ProbeRow(i.DocEntry, i.CardCode, i.Serial)),
        _ => throw new ArgumentOutOfRangeException(nameof(document), document, "Tipo de documento do SAP sem sonda do TaxPlus."),
    };

    internal sealed record ProbeRow(int DocEntry, string? CardCode, int? Serial);

    /// <summary>
    /// Sonda da nota de um documento de saída do Siagro (XML/DANFE e cancelamento): a filial é o <c>BranchCode</c> do
    /// documento (o <c>BPLId</c> em texto) e a chave de acesso é a já gravada nele.
    /// </summary>
    public Task<TaxPlusInvoiceProbe> BuildForSalesInvoiceAsync(int docEntry, string? branchCode, string? accessKey,
        CancellationToken ct = default) =>
        BuildForSalesInvoiceAsync(docEntry, branchCode, accessKey, SapMarketingDocument.Invoice, ct);

    /// <summary>O mesmo, para o documento do SAP do tipo pedido (nota de crédito da devolução).</summary>
    public async Task<TaxPlusInvoiceProbe> BuildForSalesInvoiceAsync(int docEntry, string? branchCode, string? accessKey,
        SapMarketingDocument document, CancellationToken ct = default)
    {
        int? branchId = int.TryParse(branchCode?.Trim(), out var branch) ? branch : null;
        var probe = (await BuildAsync([new SapInvoiceRef(docEntry, branchId)], document, ct))[docEntry];
        return probe with { AccessKey = string.IsNullOrWhiteSpace(accessKey) ? null : accessKey.Trim() };
    }
}
