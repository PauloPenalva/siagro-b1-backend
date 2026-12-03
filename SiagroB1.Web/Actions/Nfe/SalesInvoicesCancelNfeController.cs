using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.Nfe;

/// <summary>
/// "Cancelar NF-e" do documento de saída: SEFAZ no STANDALONE; em SAPB1, pelo TaxPlus e depois a nota no SAP (GAC-1226).
/// </summary>
public class SalesInvoicesCancelNfeController(ISalesInvoiceNfeCanceller canceller) : ODataController
{
    [HttpPost("odata/SalesInvoicesCancelNfe")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters parameters)
    {
        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) || !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetro obrigatório: Key.");

        // Parâmetro string ausente/nulo: não chamar ToString() sobre nulo.
        parameters.TryGetValue("Justification", out var justificationObj);

        try
        {
            return Ok(await canceller.CancelAsync(key, justificationObj as string, User.Identity?.Name ?? "Unknown"));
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
