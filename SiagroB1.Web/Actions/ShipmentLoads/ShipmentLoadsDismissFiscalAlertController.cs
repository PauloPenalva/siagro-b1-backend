using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.ShipmentLoads;

/// <summary>"Dispensar" o aviso fiscal da carga (GAC-1226 §8), com linha no log de alterações.</summary>
public class ShipmentLoadsDismissFiscalAlertController(ShipmentLoadsDismissFiscalAlertService service) : ODataController
{
    [HttpPost("odata/ShipmentLoadsDismissFiscalAlert")]
    public async Task<ActionResult> Dismiss(ODataActionParameters parameters)
    {
        try
        {
            if (parameters == null || !parameters.TryGetValue("Key", out var keyObj) || keyObj == null)
                return BadRequest("Missing required parameters");

            var key = Guid.Parse(keyObj.ToString()!);
            await service.ExecuteAsync(key, User.Identity?.Name ?? "Unknown");
            return Ok();
        }
        catch (Exception e)
        {
            if (e is KeyNotFoundException or NotFoundException)
                return NotFound();

            return BadRequest(e.Message);
        }
    }
}
