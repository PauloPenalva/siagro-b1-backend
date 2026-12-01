using Microsoft.AspNetCore.Mvc;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Helpers;
using SiagroB1.Reports.Services;

namespace SiagroB1.Reports.Controllers;

[ApiController]
[Route("/reports/SalesReturnsPendingTaxDocument")]
public class SalesReturnsPendingTaxDocumentController(SalesReturnsPendingTaxDocumentReportService service) : ControllerBase
{
    private const string MissingPeriod = "Informe o período da devolução.";

    [HttpPost]
    public async Task<IActionResult> Report([FromBody] SalesReturnsPendingTaxDocumentRequest request)
    {
        if (ReportText.ValidatePeriod(request.DateFrom, request.DateTo, MissingPeriod) is { } error)
            return BadRequest(error);

        var pdf = await service.ExecuteAsync(request);

        Response.Headers.ContentDisposition = "inline; filename=\"devolucoes-com-nota-pendente.pdf\"";
        return File(pdf, "application/pdf");
    }

    /// <summary>As mesmas linhas do PDF em JSON, para a tela exportar para Excel no navegador.</summary>
    [HttpPost("rows")]
    public async Task<IActionResult> Rows([FromBody] SalesReturnsPendingTaxDocumentRequest request)
    {
        if (ReportText.ValidatePeriod(request.DateFrom, request.DateTo, MissingPeriod) is { } error)
            return BadRequest(error);

        return Ok(await service.BuildRowsAsync(request));
    }
}
