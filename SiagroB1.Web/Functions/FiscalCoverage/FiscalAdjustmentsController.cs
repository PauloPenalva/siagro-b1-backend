using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.FiscalCoverage;

namespace SiagroB1.Web.Functions.FiscalCoverage;

/// <summary>
/// Consultas da tela "Ajustes fiscais de venda" (GAC-1226 §9): a lista e a busca de entregas do rateio. São POST porque os
/// filtros são muitos; só leem e ficam liberadas a quem vê a tela. Vazias em STANDALONE ou com a cobertura desligada.
/// </summary>
public class FiscalAdjustmentsController(FiscalAdjustmentsQueryService service) : ODataController
{
    [HttpPost("odata/FiscalAdjustmentsList")]
    public async Task<IActionResult> ListAsync([FromBody] ODataActionParameters? parameters)
    {
        try
        {
            return Ok(await service.ListAsync(new FiscalAdjustmentListFilter(
                FiscalCoverageActionParameters.Text(parameters, "CardCode"),
                FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey"),
                FiscalCoverageActionParameters.Text(parameters, "CustomerContractNumber"),
                FiscalCoverageActionParameters.Text(parameters, "Status"),
                FiscalCoverageActionParameters.Bool(parameters, "OnlyUnallocated"),
                FiscalCoverageActionParameters.Date(parameters, "DateFrom"),
                FiscalCoverageActionParameters.Date(parameters, "DateTo"))));
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
    }

    [HttpPost("odata/FiscalAdjustmentsSearchDeliveries")]
    public async Task<IActionResult> SearchDeliveriesAsync([FromBody] ODataActionParameters? parameters)
    {
        try
        {
            return Ok(await service.SearchDeliveriesAsync(new FiscalAdjustmentDeliverySearch(
                FiscalCoverageActionParameters.Guid(parameters, "Key"),
                FiscalCoverageActionParameters.Guid(parameters, "OriginItemKey"),
                FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey"),
                FiscalCoverageActionParameters.Text(parameters, "CustomerContractNumber"),
                FiscalCoverageActionParameters.Text(parameters, "InvoiceNumber"),
                FiscalCoverageActionParameters.Text(parameters, "TaxDocumentNumber"),
                FiscalCoverageActionParameters.Text(parameters, "LoadCode"))));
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
