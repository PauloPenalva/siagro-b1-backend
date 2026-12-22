using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>"Estornar vínculo" da cobertura fiscal (GAC-1226 §5.4): exige FISCAL_COVERAGE_MANAGE ou ADMIN (vínculo de ajuste fiscal: FISCAL_ADJUSTMENT_MANAGE ou ADMIN).</summary>
public class FiscalCoverageReverseLinkController(
    FiscalCoverageReverseLinkService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalCoverageReverseLink")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        // A permissão depende do tipo do vínculo: o de complemento e devolução fiscal exige FISCAL_ADJUSTMENT_MANAGE; os
        // demais seguem FISCAL_COVERAGE_MANAGE. Sem chave válida vale a regra do projeto 1 (e a resposta é 400).
        var linkKey = FiscalCoverageActionParameters.Guid(parameters, "Key");
        if (linkKey is { } k)
        {
            var (allowed, adjustment) = await coverage.AuthorizeReverseAsync(k, userName);
            if (!allowed)
                return StatusCode(StatusCodes.Status403Forbidden, adjustment
                    ? FiscalCoverageActionParameters.AdjustmentsForbiddenMessage
                    : FiscalCoverageActionParameters.ForbiddenMessage);
        }
        else if (!await coverage.CanManageAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        // Edm ausente deixa os parâmetros nulos; o motivo pode vir nulo e o serviço recusa com a mensagem dele.
        if (FiscalCoverageActionParameters.Guid(parameters, "Key") is not { } key)
            return BadRequest("Informe o vínculo a estornar.");

        try
        {
            await service.ExecuteAsync(key, parameters!.TryGetValue("Reason", out var reason) ? reason as string : null, userName);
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
