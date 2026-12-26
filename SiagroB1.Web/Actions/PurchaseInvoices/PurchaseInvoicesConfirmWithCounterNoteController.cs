using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Web.Actions.FiscalCoverage;

namespace SiagroB1.Web.Actions.PurchaseInvoices;

/// <summary>
/// "Confirmar e gerar contra-nota" (GAC-1226 A2): só SAPB1 — o serviço não existe no STANDALONE, por isso vem de
/// RequestServices. Exige FISCAL_COVERAGE_MANAGE ou ADMIN.
/// </summary>
public class PurchaseInvoicesConfirmWithCounterNoteController(IConfiguration configuration) : ODataController
{
    [HttpPost("odata/PurchaseInvoicesConfirmWithCounterNote")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        if (!ErpMode.IsSapB1(configuration)) return NotFound();

        var service = HttpContext.RequestServices.GetService<PurchaseInvoicesProducerEntryService>();
        if (service is null) return NotFound();

        var coverage = HttpContext.RequestServices.GetRequiredService<FiscalCoverageSummaryService>();
        if (!await coverage.CanManageAsync(User.Identity?.Name ?? string.Empty))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        // ⚠️ ODataActionParameters chega NULO quando falta um parâmetro declarado no EDM.
        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) ||
            !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetro obrigatório: Key.");

        try
        {
            return Ok(await service.ExecuteAsync(key, User.Identity?.Name ?? "Unknown"));
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
        catch (ApplicationException e)
        {
            return BadRequest(e.Message);
        }
    }
}
