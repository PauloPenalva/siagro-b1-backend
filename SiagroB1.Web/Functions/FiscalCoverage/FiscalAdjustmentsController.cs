using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.FiscalCoverage;

namespace SiagroB1.Web.Functions.FiscalCoverage;

/// <summary>
/// Consultas da tela "Ajustes fiscais de venda" (GAC-1226 §9): a lista e a busca de entregas do rateio. São POST porque os
/// filtros são muitos; só leem. Vazias em STANDALONE ou com a cobertura desligada.
/// </summary>
public class FiscalAdjustmentsController(FiscalAdjustmentsQueryService service, FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalAdjustmentsList")]
    public async Task<IActionResult> ListAsync([FromBody] ODataActionParameters? parameters)
    {
        // A lista só serve a tela avulsa (§9): FISCAL_ADJUSTMENT_MANAGE ou ADMIN. A busca de entregas também serve ao
        // diálogo da carga e fica só para autenticados.
        if (!await coverage.CanManageAdjustmentsAsync(User.Identity?.Name ?? string.Empty))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);
        var from = FiscalCoverageActionParameters.Date(parameters, "DateFrom", out var invalidFrom);
        if (invalidFrom)
            return BadRequest("DateFrom inválida: use aaaa-mm-dd.");
        var to = FiscalCoverageActionParameters.Date(parameters, "DateTo", out var invalidTo);
        if (invalidTo)
            return BadRequest("DateTo inválida: use aaaa-mm-dd.");

        try
        {
            return Ok(await service.ListAsync(new FiscalAdjustmentListFilter(
                FiscalCoverageActionParameters.Text(parameters, "CardCode"),
                FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey"),
                FiscalCoverageActionParameters.Text(parameters, "CustomerContractNumber"),
                FiscalCoverageActionParameters.Text(parameters, "Status"),
                FiscalCoverageActionParameters.Bool(parameters, "OnlyUnallocated"),
                from, to)));
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
    }

    [HttpPost("odata/FiscalAdjustmentsSearchDeliveries")]
    public async Task<IActionResult> SearchDeliveriesAsync([FromBody] ODataActionParameters? parameters)
    {
        // Pelo documento (Key) ou pela linha da NF citada (OriginItemKey) basta estar autenticado (parte A). Só pelo cliente
        // (parte B) exige FISCAL_ADJUSTMENT_MANAGE ou ADMIN; sem caminho algum o serviço responde 400, com ou sem permissão.
        if (FiscalCoverageActionParameters.Guid(parameters, "Key") is null
            && FiscalCoverageActionParameters.Guid(parameters, "OriginItemKey") is null
            && !string.IsNullOrWhiteSpace(FiscalCoverageActionParameters.Text(parameters, "CardCode"))
            && !await coverage.CanManageAdjustmentsAsync(User.Identity?.Name ?? string.Empty))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);

        try
        {
            return Ok(await service.SearchDeliveriesAsync(new FiscalAdjustmentDeliverySearch(
                FiscalCoverageActionParameters.Guid(parameters, "Key"),
                FiscalCoverageActionParameters.Guid(parameters, "OriginItemKey"),
                FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey"),
                FiscalCoverageActionParameters.Text(parameters, "CustomerContractNumber"),
                FiscalCoverageActionParameters.Text(parameters, "InvoiceNumber"),
                FiscalCoverageActionParameters.Text(parameters, "TaxDocumentNumber"),
                FiscalCoverageActionParameters.Text(parameters, "LoadCode"),
                FiscalCoverageActionParameters.Text(parameters, "CardCode"),
                FiscalCoverageActionParameters.Text(parameters, "ItemCode"),
                FiscalCoverageActionParameters.Bool(parameters, "OnlyFinalWithBalance"))));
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
