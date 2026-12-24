using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Unidade de venda do item no SAP (<c>OITM.SalUnitMsr</c>), por SQL no banco da empresa (<see cref="SapErpDbContext"/>),
/// sem Service Layer. A devolução do cliente (GAC-1226 parte B) manda a linha da nota de crédito sem unidade, e o SAP lê a
/// quantidade na unidade de venda do item (S-4 da conferência real no SAP de teste). Só existe em SAPB1.
/// </summary>
/// <remarks>A consulta fica num método estático para o teste com o provedor SqlServer (<c>ToQueryString</c>).</remarks>
public class SapItemSalesUnitReader(SapErpDbContext sap, ILogger<SapItemSalesUnitReader>? logger = null)
{
    /// <summary>A unidade como está no cadastro (sem aparar); nula quando o item não existe no OITM ou não tem unidade.</summary>
    /// <remarks>
    /// Falha de conexão/tempo/permissão do banco do SAP vira a recusa de negócio (<see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>),
    /// como as outras leituras do SAP; o cancelamento da requisição passa.
    /// </remarks>
    public virtual async Task<string?> SalesUnitAsync(string itemCode, CancellationToken ct = default)
    {
        try
        {
            return await ReadAsync(itemCode, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger?.LogError(e, "Falha ao ler a unidade de venda do item {ItemCode} no banco do SAP.", itemCode);
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    /// <summary>A leitura em si (separada para o teste simular a falha do banco do SAP).</summary>
    internal virtual async Task<string?> ReadAsync(string itemCode, CancellationToken ct) =>
        await SalesUnitQuery(sap, itemCode).FirstOrDefaultAsync(ct);

    internal static IQueryable<string?> SalesUnitQuery(SapErpDbContext sap, string itemCode) =>
        sap.Items.AsNoTracking()
            .Where(i => i.ItemCode == itemCode)
            .Select(i => i.SalesUom);
}
