using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Condições de pagamento do SAP (OCTG, somente leitura). Só registrado em SAPB1.</summary>
public class SapPaymentConditionLookup(SapErpDbContext sap) : IPaymentConditionLookup
{
    public async Task<PaymentConditionOption?> FindAsync(int code)
    {
        // GroupNum é smallint: código fora da faixa não existe no SAP (e não pode estourar o cast).
        if (code is < short.MinValue or > short.MaxValue) return null;

        var key = (short)code;
        var row = await sap.PaymentTerms.AsNoTracking()
            .Where(x => x.GroupNum == key)
            .Select(x => new { x.GroupNum, x.PymntGroup })
            .FirstOrDefaultAsync();

        return row is null ? null : new PaymentConditionOption(row.GroupNum, row.PymntGroup ?? string.Empty);
    }

    // A OCTG padrão não tem flag de ativo em que se possa confiar: lista todas.
    public async Task<IReadOnlyList<PaymentConditionOption>> ListActiveAsync()
    {
        var rows = await sap.PaymentTerms.AsNoTracking()
            .OrderBy(x => x.PymntGroup)
            .Select(x => new { x.GroupNum, x.PymntGroup })
            .ToListAsync();

        return rows.Select(x => new PaymentConditionOption(x.GroupNum, x.PymntGroup ?? string.Empty)).ToList();
    }
}
