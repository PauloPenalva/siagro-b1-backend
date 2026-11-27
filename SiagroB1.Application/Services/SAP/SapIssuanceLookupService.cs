using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Listas lidas do banco do SAP (somente leitura) para a filial que emite NF-e pelo Siagro:
/// sequências de numeração de NF e depósitos. Só registrado em SAPB1.
/// </summary>
public class SapIssuanceLookupService(SapErpDbContext sap)
{
    public async Task<IReadOnlyList<SapOptionDto>> NfSequencesAsync()
    {
        // DISTINCT: a NFN1 repete a sequência por tipo de documento. A conversão para texto fica em memória.
        var rows = await sap.NfSequences.AsNoTracking()
            .Select(s => new { s.SeqCode, s.SeqName })
            .Distinct()
            .OrderBy(s => s.SeqCode)
            .ToListAsync();

        return rows.Select(s => new SapOptionDto { Code = s.SeqCode.ToString(), Name = s.SeqName ?? string.Empty }).ToList();
    }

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
