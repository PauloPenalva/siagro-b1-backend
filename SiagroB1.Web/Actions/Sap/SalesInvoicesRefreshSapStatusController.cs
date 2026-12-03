using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.Sap;

/// <summary>
/// "Atualizar situação" do documento de saída emitido pelo Siagro no SAP (GAC-1226 parte B): roda a sincronização só
/// deste documento, sem esperar o intervalo nem olhar o liga/desliga, e devolve o mesmo desfecho do "Transmitir NF-e".
/// </summary>
/// <remarks>
/// A sincronização só é registrada no ramo SAPB1 do Program (precisa do SapErpDbContext): em STANDALONE ela não existe
/// e a resposta é 400.
/// </remarks>
public class SalesInvoicesRefreshSapStatusController(SapInvoiceSyncService? sync = null) : ODataController
{
    public const string SapOnlyMessage = "Atualizar situação só existe com a integração com o SAP Business One.";

    [HttpPost("odata/SalesInvoicesRefreshSapStatus")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters parameters, CancellationToken ct = default)
    {
        if (sync is null)
            return BadRequest(SapOnlyMessage);

        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) || !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetro obrigatório: Key.");

        try
        {
            return Ok(await sync.RefreshOneAsync(key, ct));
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
