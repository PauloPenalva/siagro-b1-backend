using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.Nfe;

public class PurchaseInvoicesNfeXmlController(PurchaseInvoicesNfeXmlDownloadService service) : ODataController
{
    [HttpGet("odata/PurchaseInvoicesNfeXml(Key={key})")]
    public async Task<ActionResult> Download([FromRoute] Guid key, CancellationToken ct)
    {
        try
        {
            // Contra-nota emitida pelo SAP (SAPB1 com TaxPlusApi): o XML vem da API; o resto segue o fluxo STANDALONE.
            var sapService = HttpContext.RequestServices.GetService<SapPurchaseInvoiceFiscalFilesService>();
            var (bytes, fileName) = sapService != null && await sapService.AppliesToAsync(key, ct)
                ? await sapService.GetXmlAsync(key, ct)
                : await service.ExecuteAsync(key);
            return File(bytes, "application/xml", fileName);
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
    }
}
