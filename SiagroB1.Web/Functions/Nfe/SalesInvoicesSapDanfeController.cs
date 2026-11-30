using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.Nfe;

/// <summary>DANFE em PDF da nota autorizada, pela API do TaxPlus (só SAPB1 com TaxPlusApi).</summary>
public class SalesInvoicesSapDanfeController : ODataController
{
    [HttpGet("odata/SalesInvoicesSapDanfe(Key={key})")]
    public async Task<ActionResult> Download([FromRoute] Guid key, CancellationToken ct)
    {
        var service = HttpContext.RequestServices.GetService<SapSalesInvoiceFiscalFilesService>();
        if (service == null) return NotFound("DANFE pelo TaxPlus não está disponível nesta instalação.");

        try
        {
            var (bytes, fileName) = await service.GetDanfeAsync(key, ct);
            return File(bytes, "application/pdf", fileName);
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
