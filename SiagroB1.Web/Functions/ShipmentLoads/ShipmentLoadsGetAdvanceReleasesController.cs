using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Dtos;

namespace SiagroB1.Web.Functions.ShipmentLoads;

/// <summary>
/// Liberações para a NF antecipada da carga sem romaneio (GAC-1226 §7.1). Vazia com a emissão antecipada desligada.
/// </summary>
public class ShipmentLoadsGetAdvanceReleasesController(ShipmentLoadsGetAdvanceReleasesService service) : ODataController
{
    /// <summary>Rota declarada à mão, como todas as funções deste projeto: a forma não declarada toma 404.</summary>
    [EnableQuery]
    [HttpGet("odata/ShipmentLoadsGetAdvanceReleases(Key={key})")]
    public async Task<ActionResult<IEnumerable<SalesShipmentReleaseAvailableDto>>> Get([FromRoute] Guid key) =>
        Ok(await service.ExecuteAsync(key));
}
