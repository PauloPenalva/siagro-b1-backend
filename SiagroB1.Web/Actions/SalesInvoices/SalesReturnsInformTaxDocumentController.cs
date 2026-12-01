using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.SalesInvoices;

/// <summary>"Informar Nota Fiscal" na devolução de venda: a nota que o cliente emitiu (GAC-1226 §6.4).</summary>
public class SalesReturnsInformTaxDocumentController(SalesReturnInformTaxDocumentService service) : ODataController
{
    [HttpPost("odata/SalesReturnsInformTaxDocument")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters parameters)
    {
        if (parameters is null || !parameters.TryGetValue("Key", out var keyObj) || !Guid.TryParse(keyObj?.ToString(), out var key))
            return BadRequest("Parâmetro obrigatório: Key.");

        // Parâmetros string ausentes/nulos: nunca ToString() sobre nulo.
        parameters.TryGetValue("Number", out var number);
        parameters.TryGetValue("Series", out var series);
        parameters.TryGetValue("AccessKey", out var accessKey);
        parameters.TryGetValue("IssueDate", out var issueDateObj);

        var issueDate = issueDateObj switch
        {
            DateTimeOffset offset => offset.DateTime.Date,
            DateTime dateTime => dateTime.Date,
            DateOnly dateOnly => dateOnly.ToDateTime(TimeOnly.MinValue),
            _ => (DateTime?)null,
        };
        if (issueDate is null)
            return BadRequest("Parâmetro obrigatório: IssueDate.");

        try
        {
            var invoice = await service.InformAsync(
                new InformTaxDocumentRequest(key, number as string ?? string.Empty, series as string ?? string.Empty,
                    accessKey as string ?? string.Empty, issueDate.Value),
                User.Identity?.Name ?? "Unknown");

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
