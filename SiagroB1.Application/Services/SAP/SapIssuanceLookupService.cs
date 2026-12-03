using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Listas lidas do banco do SAP (somente leitura) para a filial que emite NF-e pelo Siagro:
/// sequências de numeração de NF e depósitos. Só registrado em SAPB1.
/// </summary>
public class SapIssuanceLookupService(SapErpDbContext sap)
{
    /// <summary>
    /// Sequências de NF. Com <paramref name="branchCode"/> numérico (o BPLId do SAP em texto), só as da filial e as da
    /// empresa toda (<c>BPLId</c> nulo); sem ele (ou não numérico), todas — o comportamento de antes.
    /// </summary>
    public async Task<IReadOnlyList<SapOptionDto>> NfSequencesAsync(string? branchCode = null)
    {
        var query = sap.NfSequences.AsNoTracking();
        if (int.TryParse(branchCode?.Trim(), out var bplId))
            query = query.Where(s => s.BPLId == bplId || s.BPLId == null);

        // DISTINCT: a NFN1 repete a sequência por tipo de documento. A conversão para texto fica em memória.
        var rows = await query
            .Select(s => new { s.SeqCode, s.SeqName })
            .Distinct()
            .OrderBy(s => s.SeqCode)
            .ToListAsync();

        return rows.Select(s => new SapOptionDto { Code = s.SeqCode.ToString(), Name = s.SeqName ?? string.Empty }).ToList();
    }

    /// <summary>Grupos de fornecedor do SAP (OCRG.GroupType = 'S'), por código.</summary>
    public async Task<IReadOnlyList<SapOptionDto>> SupplierGroupsAsync()
    {
        var rows = await SupplierGroupsQuery(sap).ToListAsync();
        return rows.Select(g => new SapOptionDto { Code = g.GroupCode.ToString(), Name = g.GroupName }).ToList();
    }

    /// <summary>Códigos de retenção ativos do SAP (OWHT) com a alíquota, por código.</summary>
    public async Task<IReadOnlyList<SapWithholdingOptionDto>> WithholdingCodesAsync()
    {
        var rows = await WithholdingCodesQuery(sap).ToListAsync();
        return rows.Select(w => new SapWithholdingOptionDto { Code = w.WTCode, Name = w.WTName ?? string.Empty, Rate = w.Rate ?? 0m })
            .ToList();
    }

    internal static IQueryable<SapPartnerGroup> SupplierGroupsQuery(SapErpDbContext sap) =>
        sap.SapPartnerGroups.AsNoTracking().Where(g => g.GroupType == "S").OrderBy(g => g.GroupCode);

    internal static IQueryable<SapWithholdingTaxCode> WithholdingCodesQuery(SapErpDbContext sap) =>
        sap.SapWithholdingTaxCodes.AsNoTracking().Where(w => w.Inactive == null || w.Inactive != "Y").OrderBy(w => w.WTCode);

    /// <summary>Depósitos ativos da filial; o código da filial é o BPLId do SAP em texto (não numérico = lista vazia).</summary>
    public async Task<IReadOnlyList<SapOptionDto>> WarehousesAsync(string branchCode)
    {
        if (!int.TryParse(branchCode?.Trim(), out var bplId))
            return [];

        var rows = await sap.StockWarehouses.AsNoTracking()
            .Where(w => w.BPLId == bplId && w.Inactive != "Y")
            .OrderBy(w => w.WhsCode)
            .Select(w => new { w.WhsCode, w.WhsName })
            .ToListAsync();

        return rows.Select(w => new SapOptionDto { Code = w.WhsCode, Name = w.WhsName ?? string.Empty }).ToList();
    }
}
