using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.Nfe;

/// <summary>
/// "Emitir NF-e". Rejeição, denegação e falta de resposta voltam 200 com o desfecho; pré-condição
/// e prontidão voltam 400 com a mensagem.
/// </summary>
/// <remarks>
/// GAC-1226 parte B: quem transmite depende do modo (<see cref="ISalesInvoiceNfeIssuer"/>). A série só é exigida
/// quando o emissor a usa (STANDALONE); em SAPB1 ela vem da sequência do SAP.
/// </remarks>
public class SalesInvoicesIssueNfeController(ISalesInvoiceNfeIssuer issuer) : ODataController
{
    [HttpPost("odata/SalesInvoicesIssueNfe")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters parameters)
    {
        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) || !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetros obrigatórios: Key, Series.");

        var series = NfeReturnActionParameters.Series(parameters);
        if (issuer.RequiresSeries && series is null)
            return BadRequest("Parâmetros obrigatórios: Key, Series.");

        try
        {
            return Ok(await issuer.IssueAsync(key, User.Identity?.Name ?? "Unknown", series));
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
