using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>
/// "Conferir chave" da nota informada à mão (GAC-1226 §5.3): pergunta ao TaxPlus se a chave está autorizada. Muda a cobertura
/// (ativa o vínculo), então exige a mesma permissão das outras ações. NotFound, NotAuthorized e NoKey são respostas, não erros.
/// </summary>
public class FiscalCoverageVerifyKeyController(
    FiscalKeyVerificationService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalCoverageVerifyKey")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters, CancellationToken ct)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        if (FiscalCoverageActionParameters.Guid(parameters, "Key") is not { } key)
            return BadRequest("Informe o documento a conferir.");

        try
        {
            return Ok((await service.VerifyAsync(key, ct)).ToString());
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
