using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.PurchaseCoverage;

/// <summary>
/// Leituras da cobertura fiscal da compra (GAC-1226 A1): a seção do Documento de Entrada, os contratos e as entregas que uma
/// linha pode cobrir e a visão do contrato. Liberadas a quem vê a tela; com a chave desligada voltam <c>Enabled = false</c>
/// e listas vazias. Registro inexistente é 404.
/// </summary>
public class PurchaseCoverageSummariesController(PurchaseCoverageSummaryService service) : ODataController
{
    [HttpGet("odata/PurchaseCoverageForInvoice(Key={key})")]
    public Task<ActionResult<PurchaseCoverageInvoiceDto>> ForInvoiceAsync([FromRoute] Guid key) =>
        RunAsync(() => service.ForInvoiceAsync(key));

    [HttpGet("odata/PurchaseCoverageLinkableContracts(Key={key})")]
    public Task<ActionResult<List<PurchaseCoverageContractOptionDto>>> LinkableContractsAsync([FromRoute] Guid key) =>
        RunAsync(() => service.LinkableContractsAsync(key));

    [HttpGet("odata/PurchaseCoverageLinkableDeliveries(Key={key},PurchaseContractKey={purchaseContractKey})")]
    public Task<ActionResult<List<PurchaseCoverageDeliveryDto>>> LinkableDeliveriesAsync(
        [FromRoute] Guid key, [FromRoute] Guid purchaseContractKey) =>
        RunAsync(() => service.LinkableDeliveriesAsync(key, purchaseContractKey));

    [HttpGet("odata/PurchaseCoverageForContract(Key={key})")]
    public Task<ActionResult<PurchaseCoverageContractDto>> ForContractAsync([FromRoute] Guid key) =>
        RunAsync(() => service.ForContractAsync(key));

    private async Task<ActionResult<T>> RunAsync<T>(Func<Task<T>> read)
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
