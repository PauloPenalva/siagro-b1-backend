using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>
/// "Ajuste contábil" (GAC-1226 parte B, §5.3): fecha sem NF a divergência definitiva de uma entrega num contrato. Exige
/// FISCAL_ADJUSTMENT_MANAGE ou ADMIN. Kg e R$ chegam como double, com sinal (convenção do Saldo: para zerar −500 kg, −500).
/// Motivo e referência ausentes seguem para o serviço, que responde com a mensagem dele. Devolve a chave do vínculo criado.
/// </summary>
public class FiscalAccountingAdjustmentsCreateController(
    FiscalAccountingAdjustmentsCreateService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalAccountingAdjustmentsCreate")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAdjustmentsAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);

        if (FiscalCoverageActionParameters.Guid(parameters, "DeliveryItemKey") is not { } deliveryKey)
            return BadRequest("Informe a entrega.");
        if (FiscalCoverageActionParameters.Guid(parameters, "SalesContractKey") is not { } contractKey)
            return BadRequest("Informe o contrato.");
        var quantity = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Quantity", out var invalidQuantity);
        if (invalidQuantity)
            return BadRequest("Quantity inválida: informe um número.");
        var amount = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Amount", out var invalidAmount);
        if (invalidAmount)
            return BadRequest("Amount inválido: informe um número.");

        var request = new FiscalAccountingAdjustmentRequest(deliveryKey, contractKey, quantity ?? 0m, amount ?? 0m,
            FiscalCoverageActionParameters.Text(parameters, "Reason"),
            FiscalCoverageActionParameters.Text(parameters, "AccountingReference"));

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
