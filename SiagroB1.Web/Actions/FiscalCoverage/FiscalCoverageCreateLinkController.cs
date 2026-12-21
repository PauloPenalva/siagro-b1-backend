using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>"Vincular saldo" da cobertura fiscal (GAC-1226 §5.4): exige FISCAL_COVERAGE_MANAGE ou o papel ADMIN.</summary>
public class FiscalCoverageCreateLinkController(
    FiscalCoverageCreateLinkService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalCoverageCreateLink")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        if (FiscalCoverageActionParameters.Guid(parameters, "SalesInvoiceItemKey") is not { } itemKey
            || FiscalCoverageActionParameters.Guid(parameters, "DeliveryItemKey") is not { } deliveryKey
            || FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey") is not { } contractKey
            || FiscalCoverageActionParameters.Decimal(parameters, "Quantity") is not { } quantity
            || FiscalCoverageActionParameters.Decimal(parameters, "Amount") is not { } amount)
            return BadRequest("Parâmetros obrigatórios: SalesInvoiceItemKey, DeliveryItemKey, SalesContractKey, Quantity, Amount.");

        try
        {
            return Ok(await service.ExecuteAsync(itemKey, deliveryKey, contractKey, quantity, amount, userName));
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
