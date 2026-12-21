using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Domain.Dtos;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// Liberações oferecidas no faturamento da carga sem romaneio (GAC-1226 §7.1): só as dos Contratos Planejados da carga
/// com quantidade, no mesmo DTO de <see cref="SalesShipmentReleasesGetAvailableService"/>, com
/// <c>AvailableQuantity</c> = planejado − já faturado por ela na carga. Emissão antecipada desligada: lista vazia.
/// </summary>
public class ShipmentLoadsGetAdvanceReleasesService(
    IUnitOfWork db, SalesShipmentReleasesGetAvailableService available, IConfiguration? configuration = null)
{
    public async Task<List<SalesShipmentReleaseAvailableDto>> ExecuteAsync(Guid loadKey)
    {
        if (!await ShipmentLoadAdvanceBilling.IsEnabledAsync(db.Context, configuration))
            return [];

        var itemCode = await db.Context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == loadKey)
            .Select(l => l.ItemCode)
            .FirstOrDefaultAsync();
        if (itemCode is null)
            return [];

        var planned = await db.Context.ShipmentLoadsPlannedSalesContracts.AsNoTracking()
            .Where(p => p.ShipmentLoadKey == loadKey && p.SalesShipmentReleaseKey != null && p.PlannedQuantity > 0)
            .Select(p => p.SalesShipmentReleaseKey!.Value)
            .Distinct()
            .ToListAsync();
        if (planned.Count == 0)
            return [];

        // Mesmo filtro da lista de hoje (liberação ativa, contrato aprovado, mesmo produto), sem o filtro de saldo do
        // CONTRATO: o faturamento não o valida, e a liberação planejada não pode sumir por ele.
        var rows = (await available.ExecuteAsync(itemCode, includeContractsWithoutBalance: true))
            .Where(r => Guid.TryParse(r.SalesShipmentReleaseKey, out var key) && planned.Contains(key))
            .ToList();

        foreach (var row in rows)
            row.AvailableQuantity = await ShipmentLoadAdvanceBilling.RemainingForReleaseAsync(
                db.Context, loadKey, Guid.Parse(row.SalesShipmentReleaseKey!));

        return rows;
    }
}
