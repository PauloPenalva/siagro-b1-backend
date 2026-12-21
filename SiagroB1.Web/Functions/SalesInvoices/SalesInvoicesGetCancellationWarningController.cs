using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.SalesInvoices;

/// <summary>
/// Aviso antes de confirmar o cancelamento da NF (GAC-1226 §8, RG10). Leitura liberada a quem lê o documento, sem
/// permissão própria; vazio em STANDALONE ou com a cobertura desligada.
/// </summary>
public class SalesInvoicesGetCancellationWarningController(NfeCancellationWarningService service) : ODataController
{
    [HttpGet("odata/SalesInvoicesGetCancellationWarning(Key={key})")]
    public async Task<ActionResult<NfeCancellationWarningDto>> GetAsync([FromRoute] Guid key)
    {
        try
        {
            return Ok(await service.GetAsync(key));
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
    }
}
