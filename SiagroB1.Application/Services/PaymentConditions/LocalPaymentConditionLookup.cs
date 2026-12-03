using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PaymentConditions;

/// <summary>Condições da tabela local (STANDALONE).</summary>
public class LocalPaymentConditionLookup(IUnitOfWork db) : IPaymentConditionLookup
{
    // Sem filtro de inativas: é a validação que o complemento sempre teve (aceita qualquer código existente).
    public async Task<PaymentConditionOption?> FindAsync(int code)
    {
        var row = await db.Context.PaymentConditions.AsNoTracking()
            .Where(x => x.Code == code)
            .Select(x => new { x.Code, x.Name })
            .FirstOrDefaultAsync();

        return row is null ? null : new PaymentConditionOption(row.Code, row.Name);
    }

    // Só ativas: é o filtro "Inactive eq false" do value help da tela.
    public async Task<IReadOnlyList<PaymentConditionOption>> ListActiveAsync()
    {
        var rows = await db.Context.PaymentConditions.AsNoTracking()
            .Where(x => !x.Inactive)
            .OrderBy(x => x.Name)
            .Select(x => new { x.Code, x.Name })
            .ToListAsync();

        return rows.Select(x => new PaymentConditionOption(x.Code, x.Name)).ToList();
    }
}
