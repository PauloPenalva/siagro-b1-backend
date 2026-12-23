using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>
/// "Emitir complemento / devolução fiscal" (GAC-1226 §5.1, §9). Pela carga (<c>ShipmentLoadKey</c>) basta estar autenticado,
/// mas aí só se rateiam entregas da própria carga (I2 da revisão final: o serviço responde 403 para entrega de fora); sem
/// carga (tela avulsa) exige FISCAL_ADJUSTMENT_MANAGE ou ADMIN. Kg e R$ chegam como double e o rateio, em coleções
/// paralelas. Devolve a chave do documento criado.
/// </summary>
public class FiscalAdjustmentsCreateController(
    FiscalAdjustmentsCreateService service,
    FiscalCoverageSummaryService coverage) : ODataController
{
    [HttpPost("odata/FiscalAdjustmentsCreate")]
    public async Task<IActionResult> PostAsync([FromBody] ODataActionParameters? parameters)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        var loadKey = FiscalCoverageActionParameters.Guid(parameters, "ShipmentLoadKey");
        var canManage = await coverage.CanManageAdjustmentsAsync(userName);
        if (!canManage && loadKey is null)
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.AdjustmentsForbiddenMessage);

        if (!Enum.TryParse<SalesInvoiceType>(FiscalCoverageActionParameters.Text(parameters, "Type"), true, out var type)
            || type is not (SalesInvoiceType.Complement or SalesInvoiceType.FiscalReturn))
            return BadRequest("Informe o tipo: Complement ou FiscalReturn.");
        if (FiscalCoverageActionParameters.Guid(parameters, "OriginInvoiceKey") is not { } originKey)
            return BadRequest("Informe a NF citada.");
        var (allocations, error) = FiscalCoverageActionParameters.Allocations(parameters);
        if (error is not null)
            return BadRequest(error);

        // Ausente vale 0 (opcional); enviado e inválido (NaN, infinito, texto) é 400 com o nome do campo.
        var quantity = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Quantity", out var invalidQuantity);
        if (invalidQuantity)
            return BadRequest("Quantity inválida: informe um número.");
        var amount = FiscalCoverageActionParameters.OptionalDecimal(parameters, "Amount", out var invalidAmount);
        if (invalidAmount)
            return BadRequest("Amount inválido: informe um número.");

        var request = new FiscalAdjustmentCreateRequest(type, originKey, FiscalCoverageActionParameters.Guid(parameters, "OriginItemKey"),
            FiscalCoverageActionParameters.Int(parameters, "UsageCode"),
            quantity ?? 0m, amount ?? 0m,
            FiscalCoverageActionParameters.Int(parameters, "PaymentConditionCode"),
            FiscalCoverageActionParameters.Text(parameters, "TaxPayerComments"), loadKey, allocations);

        try
        {
            return Ok(await service.ExecuteAsync(request, userName, canManage));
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
