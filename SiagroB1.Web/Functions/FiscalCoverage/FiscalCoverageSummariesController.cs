using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.FiscalCoverage;

/// <summary>
/// Leituras da cobertura fiscal (GAC-1226 §6 e §9): Real, Fiscal e Saldo da carga, do contrato e do documento, e as chaves
/// que essas telas precisam. Liberadas a quem vê a tela; em STANDALONE ou com a cobertura desligada voltam
/// <c>Enabled = false</c>.
/// </summary>
public class FiscalCoverageSummariesController(FiscalCoverageSummaryService service) : ODataController
{
    [HttpGet("odata/FiscalCoverageForLoad(Key={key})")]
    public Task<ActionResult<FiscalCoverageSummaryDto>> ForLoadAsync([FromRoute] Guid key) =>
        RunAsync(() => service.ForLoadAsync(key));

    [HttpGet("odata/FiscalCoverageForContract(Key={key})")]
    public Task<ActionResult<FiscalCoverageSummaryDto>> ForContractAsync([FromRoute] Guid key) =>
        RunAsync(() => service.ForContractAsync(key));

    [HttpGet("odata/FiscalCoverageForInvoice(Key={key})")]
    public Task<ActionResult<FiscalCoverageSummaryDto>> ForInvoiceAsync([FromRoute] Guid key) =>
        RunAsync(() => service.ForInvoiceAsync(key));

    [HttpGet("odata/FiscalCoverageLinkableDeliveries(Key={key})")]
    public async Task<ActionResult<List<FiscalCoverageDeliveryDto>>> LinkableDeliveriesAsync([FromRoute] Guid key)
    {
        try
        {
            return Ok(await service.LinkableDeliveriesAsync(key));
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
    }

    [HttpGet("odata/FiscalCoverageOptions")]
    [HttpGet("odata/FiscalCoverageOptions()")]
    public async Task<ActionResult<FiscalCoverageOptionsDto>> OptionsAsync() =>
        Ok(await service.OptionsAsync(User.Identity?.Name ?? string.Empty));

    private async Task<ActionResult<FiscalCoverageSummaryDto>> RunAsync(Func<Task<FiscalCoverageSummaryDto>> read)
    {
        try
        {
            return Ok(await read());
        }
        catch (NotFoundException e)
        {
            return NotFound(e.Message);
        }
    }
}
