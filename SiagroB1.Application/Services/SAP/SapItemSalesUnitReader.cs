using Microsoft.EntityFrameworkCore;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Unidade de venda do item no SAP (<c>OITM.SalUnitMsr</c>), por SQL no banco da empresa (<see cref="SapErpDbContext"/>),
/// sem Service Layer. A devolução do cliente (GAC-1226 parte B) manda a linha da nota de crédito sem unidade, e o SAP lê a
/// quantidade na unidade de venda do item (S-4 da conferência real no SAP de teste). Só existe em SAPB1.
/// </summary>
/// <remarks>A consulta fica num método estático para o teste com o provedor SqlServer (<c>ToQueryString</c>).</remarks>
public class SapItemSalesUnitReader(SapErpDbContext sap)
{
    /// <summary>A unidade como está no cadastro (sem aparar); nula quando o item não existe no OITM ou não tem unidade.</summary>
    public virtual async Task<string?> SalesUnitAsync(string itemCode, CancellationToken ct = default) =>
        await SalesUnitQuery(sap, itemCode).FirstOrDefaultAsync(ct);

    internal static IQueryable<string?> SalesUnitQuery(SapErpDbContext sap, string itemCode) =>
        sap.Items.AsNoTracking()
            .Where(i => i.ItemCode == itemCode)
            .Select(i => i.SalesUom);
}
