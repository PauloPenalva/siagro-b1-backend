using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.Nfe;

public class SalesInvoicesNfeXmlController(SalesInvoicesNfeXmlDownloadService service) : ODataController
{
    [HttpGet("odata/SalesInvoicesNfeXml(Key={key})")]
    public async Task<ActionResult> Download([FromRoute] Guid key, CancellationToken ct)
    {
        try
        {
            // Com a API do TaxPlus (SAPB1) o XML vem dela; sem o serviço registrado, o fluxo STANDALONE segue igual.
            var sapService = HttpContext.RequestServices.GetService<SapSalesInvoiceFiscalFilesService>();
            var (bytes, fileName) = sapService != null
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
