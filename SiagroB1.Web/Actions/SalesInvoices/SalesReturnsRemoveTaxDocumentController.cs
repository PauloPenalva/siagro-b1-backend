using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.SalesInvoices;

/// <summary>Remove a nota informada do cliente: a devolução volta a "Nota pendente" (GAC-1226 §6.4).</summary>
public class SalesReturnsRemoveTaxDocumentController(SalesReturnInformTaxDocumentService service) : ODataController
{
    [HttpPost("odata/SalesReturnsRemoveTaxDocument")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters parameters)
    {
        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) || !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetro obrigatório: Key.");

        try
        {
            var invoice = await service.RemoveAsync(key, User.Identity?.Name ?? "Unknown");
            return Ok(NfeIssueOutcomeDto.From(invoice));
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
