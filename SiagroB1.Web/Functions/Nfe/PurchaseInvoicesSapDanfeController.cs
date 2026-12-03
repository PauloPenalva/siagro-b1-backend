using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.Nfe;

/// <summary>DANFE em PDF da contra-nota autorizada emitida pelo SAP, pela API do TaxPlus (só SAPB1 com TaxPlusApi).</summary>
public class PurchaseInvoicesSapDanfeController : ODataController
{
    [HttpGet("odata/PurchaseInvoicesSapDanfe(Key={key})")]
    public async Task<ActionResult> Download([FromRoute] Guid key, CancellationToken ct)
    {
        var service = HttpContext.RequestServices.GetService<SapPurchaseInvoiceFiscalFilesService>();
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
