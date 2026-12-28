using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Functions.PurchaseCoverage;

/// <summary>
/// Leituras da cobertura fiscal da compra (GAC-1226 A1): a seção do Documento de Entrada, os contratos e as entregas que uma
/// linha pode cobrir, a visão do contrato e o saldo da NF mãe de entrega futura (parte B). Liberadas a quem vê a tela; com a
/// chave desligada voltam <c>Enabled = false</c> e listas vazias, e o saldo da mãe, sem conteúdo (204). Registro inexistente
/// é 404; documento que não é NF mãe, 400.
/// </summary>
public class PurchaseCoverageSummariesController(PurchaseCoverageSummaryService service,
    PurchaseFutureDeliveryBalanceService futureDelivery) : ODataController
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

    [HttpGet("odata/PurchaseInvoicesFutureDeliveryBalance(Key={key})")]
    public Task<ActionResult<PurchaseFutureDeliveryBalance?>> FutureDeliveryBalanceAsync([FromRoute] Guid key) =>
        RunAsync(() => futureDelivery.ForMotherAsync(key));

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
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
    }
}
