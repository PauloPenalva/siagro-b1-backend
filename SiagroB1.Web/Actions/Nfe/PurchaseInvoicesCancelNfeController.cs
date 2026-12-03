using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.Nfe;

/// <summary>
/// "Cancelar NF-e" do Documento de Entrada: SEFAZ no STANDALONE; em SAPB1, só a contra-nota emitida pelo SAP, pelo TaxPlus
/// e depois a nota de entrada no SAP (GAC-1226 fatia 4).
/// </summary>
public class PurchaseInvoicesCancelNfeController(IPurchaseInvoiceNfeCanceller canceller) : ODataController
{
    [HttpPost("odata/PurchaseInvoicesCancelNfe")]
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
