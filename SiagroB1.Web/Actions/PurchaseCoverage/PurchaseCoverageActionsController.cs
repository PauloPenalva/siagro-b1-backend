using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.FiscalCoverage;

namespace SiagroB1.Web.Actions.PurchaseCoverage;

/// <summary>
/// Ações da cobertura fiscal da compra (GAC-1226 A1): vincular saldo, distribuir nas entregas e gravar/remover o plano de
/// cobertura. Todas exigem FISCAL_COVERAGE_MANAGE ou o papel ADMIN (a conferência vem antes de qualquer outra, com a chave
/// ligada ou não). O estorno é a ação existente <c>FiscalCoverageReverseLink</c>, que já trata o vínculo de compra pelo
/// lado dele. As quatro da entrega futura (parte B) são ligadas ao Documento de Entrada, com e sem o namespace na URL.
/// Recusa de negócio é 400; registro inexistente, 404.
/// </summary>
public class PurchaseCoverageActionsController(
    PurchaseCoverageCreateLinkService createLink,
    PurchaseCoverageDistributeService distribute,
    PurchaseCoveragePlanService plans,
    PurchaseFutureDeliveryMarkMotherService markMother,
    PurchaseFutureDeliveryCloseRemittancesService closeRemittances,
    PurchaseFutureDeliverySetMotherService setMother,
    FiscalCoverageSummaryService coverage) : ODataController
{
    public const string MissingParametersMessage = "Parâmetros obrigatórios: PurchaseInvoiceItemKey, PurchaseContractKey, Quantity, Amount.";

    [HttpPost("odata/PurchaseCoverageCreateLink")]
    public Task<IActionResult> CreateLinkAsync([FromBody] ODataActionParameters? parameters) =>
        RunWithLinkRequestAsync(parameters, (request, user) => createLink.ExecuteAsync(request, user));

    [HttpPost("odata/PurchaseCoveragePlanSave")]
    public Task<IActionResult> PlanSaveAsync([FromBody] ODataActionParameters? parameters) =>
        RunWithLinkRequestAsync(parameters, (request, user) => plans.SaveAsync(request, user));

    [HttpPost("odata/PurchaseCoverageDistribute")]
    public Task<IActionResult> DistributeAsync([FromBody] ODataActionParameters? parameters) =>
        RunAsync(async userName =>
        {
            if (FiscalCoverageActionParameters.Guid(parameters, "Key") is not { } key)
                return BadRequest("Parâmetros obrigatórios: Key, StorageTransactionKeys, Quantities.");

            var (parts, error) = FiscalCoverageActionParameters.Distribution(parameters);
            if (error is not null)
                return BadRequest(error);

            await distribute.ExecuteAsync(key, parts.Select(p => new PurchaseCoverageDistribution(p.StorageTransactionKey, p.Quantity)).ToList(), userName);
            return NoContent();
        });

    [HttpPost("odata/PurchaseCoveragePlanRemove")]
    public Task<IActionResult> PlanRemoveAsync([FromBody] ODataActionParameters? parameters) =>
        RunAsync(async _ =>
        {
            if (FiscalCoverageActionParameters.Guid(parameters, "Key") is not { } key)
                return BadRequest("Parâmetros obrigatórios: Key.");

            await plans.RemoveAsync(key);
            return NoContent();
        });

    [HttpPost("odata/PurchaseInvoices({key:guid})/PurchaseInvoicesMarkAsFutureDeliveryMother")]
    [HttpPost("odata/PurchaseInvoices({key:guid})/Default.PurchaseInvoicesMarkAsFutureDeliveryMother")]
    public Task<IActionResult> MarkAsFutureDeliveryMotherAsync([FromRoute] Guid key) =>
        RunAsync(async userName =>
        {
            await markMother.ExecuteAsync(key, userName);
            return NoContent();
        });

    [HttpPost("odata/PurchaseInvoices({key:guid})/PurchaseInvoicesCloseFutureDeliveryRemittances")]
    [HttpPost("odata/PurchaseInvoices({key:guid})/Default.PurchaseInvoicesCloseFutureDeliveryRemittances")]
    public Task<IActionResult> CloseFutureDeliveryRemittancesAsync([FromRoute] Guid key, [FromBody] ODataActionParameters? parameters) =>
        RunAsync(async userName =>
        {
            await closeRemittances.CloseAsync(key, FiscalCoverageActionParameters.Text(parameters, "Reason"), userName);
            return NoContent();
        });

    [HttpPost("odata/PurchaseInvoices({key:guid})/PurchaseInvoicesReopenFutureDeliveryRemittances")]
    [HttpPost("odata/PurchaseInvoices({key:guid})/Default.PurchaseInvoicesReopenFutureDeliveryRemittances")]
    public Task<IActionResult> ReopenFutureDeliveryRemittancesAsync([FromRoute] Guid key) =>
        RunAsync(async userName =>
        {
            await closeRemittances.ReopenAsync(key, userName);
            return NoContent();
        });

    [HttpPost("odata/PurchaseInvoices({key:guid})/PurchaseInvoicesSetFutureDeliveryMother")]
    [HttpPost("odata/PurchaseInvoices({key:guid})/Default.PurchaseInvoicesSetFutureDeliveryMother")]
    public Task<IActionResult> SetFutureDeliveryMotherAsync([FromRoute] Guid key, [FromBody] ODataActionParameters? parameters) =>
        RunAsync(async userName =>
        {
            await setMother.ExecuteAsync(key, FiscalCoverageActionParameters.Guid(parameters, "MotherKey"), userName);
            return NoContent();
        });

    /// <summary>Vincular e gravar plano recebem os mesmos cinco parâmetros; o romaneio é opcional (vínculo só de contrato).</summary>
    private Task<IActionResult> RunWithLinkRequestAsync(ODataActionParameters? parameters,
        Func<PurchaseCoverageLinkRequest, string, Task<Guid>> execute) =>
        RunAsync(async userName =>
        {
            if (FiscalCoverageActionParameters.Guid(parameters, "PurchaseInvoiceItemKey") is not { } itemKey
                || FiscalCoverageActionParameters.Guid(parameters, "PurchaseContractKey") is not { } contractKey
                || FiscalCoverageActionParameters.Decimal(parameters, "Quantity") is not { } quantity
                || FiscalCoverageActionParameters.Decimal(parameters, "Amount") is not { } amount)
                return BadRequest(MissingParametersMessage);

            var transactionKey = FiscalCoverageActionParameters.Guid(parameters, "StorageTransactionKey");
            return Ok(await execute(new PurchaseCoverageLinkRequest(itemKey, contractKey, transactionKey, quantity, amount), userName));
        });

    /// <summary>Permissão primeiro; depois a ação, com NotFound em 404 e recusa de negócio em 400.</summary>
    private async Task<IActionResult> RunAsync(Func<string, Task<IActionResult>> action)
    {
        var userName = User.Identity?.Name ?? string.Empty;
        if (!await coverage.CanManageAsync(userName))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        try
        {
            return await action(userName);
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
