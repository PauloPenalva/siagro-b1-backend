using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>"Ratear" um documento de ajuste já criado (GAC-1226 §5.2): FISCAL_ADJUSTMENT_MANAGE ou ADMIN. Devolve 204.</summary>
public class FiscalAdjustmentsAllocateController(
    FiscalAdjustmentLinksService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalAdjustmentsAllocate")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAdjustmentsAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);

        if (FiscalCoverageActionParameters.Guid(parameters, "Key") is not { } key)
            return BadRequest("Informe o documento a ratear.");
        var (allocations, error) = FiscalCoverageActionParameters.Allocations(parameters);
        if (error is not null)
            return BadRequest(error);
        if (allocations.Count == 0)
            return BadRequest("Informe ao menos uma entrega para ratear.");

        try
        {
            await service.AddAsync(key, allocations, userName);
            return NoContent();
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
    }
}
