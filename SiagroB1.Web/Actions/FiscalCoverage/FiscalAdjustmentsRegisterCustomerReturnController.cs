using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>
/// "Registrar devolução do cliente" (GAC-1226 parte B, §5.1): a NF que o CLIENTE emitiu vira devolução fiscal com rateio. Exige
/// FISCAL_ADJUSTMENT_MANAGE ou ADMIN. Kg e R$ chegam como double e o rateio em coleções paralelas, com o SINAL do efeito no
/// Fiscal (negativo reduz): o leitor <see cref="FiscalCoverageActionParameters.Allocations"/> não o altera. O que falta
/// (cliente, filial, chave...) segue para o serviço, que responde com a mensagem dele; só o que não se constrói (data, número)
/// é recusado aqui. Devolve a chave do documento criado.
/// </summary>
public class FiscalAdjustmentsRegisterCustomerReturnController(
    FiscalCustomerReturnCreateService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalAdjustmentsRegisterCustomerReturn")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAdjustmentsAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);

        var issueDate = FiscalCoverageActionParameters.Date(parameters, "IssueDate", out var invalidDate);
        if (invalidDate || issueDate is null)
            return BadRequest("Data de emissão inválida.");
        var (allocations, error) = FiscalCoverageActionParameters.Allocations(parameters);
        if (error is not null)
            return BadRequest(error);
        var quantity = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Quantity", out var invalidQuantity);
        if (invalidQuantity)
            return BadRequest("Quantity inválida: informe um número.");
        var amount = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Amount", out var invalidAmount);
        if (invalidAmount)
            return BadRequest("Amount inválido: informe um número.");

        var request = new CustomerReturnCreateRequest(
            FiscalCoverageActionParameters.Text(parameters, "CardCode") ?? string.Empty,
            FiscalCoverageActionParameters.Text(parameters, "BranchCode") ?? string.Empty,
            FiscalCoverageActionParameters.Text(parameters, "AccessKey") ?? string.Empty,
            FiscalCoverageActionParameters.Text(parameters, "Number") ?? string.Empty,
            FiscalCoverageActionParameters.Text(parameters, "Series") ?? string.Empty,
            issueDate.Value,
            FiscalCoverageActionParameters.Guid(parameters, "OriginInvoiceKey"),
            FiscalCoverageActionParameters.Guid(parameters, "OriginItemKey"),
            FiscalCoverageActionParameters.Text(parameters, "ItemCode"),
            FiscalCoverageActionParameters.Int(parameters, "UsageCode"),
            quantity ?? 0m, amount ?? 0m,
            FiscalCoverageActionParameters.Text(parameters, "TaxPayerComments"),
            allocations);

        try
        {
            return Ok(await service.ExecuteAsync(request, userName));
        }
        catch (ForbiddenException e)
        {
            return StatusCode(StatusCodes.Status403Forbidden, e.Message);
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
