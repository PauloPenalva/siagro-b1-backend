using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Deltas;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Controllers;

public class SalesInvoicesItemsController(
    SalesInvoicesItemsCreateService createService,
    SalesInvoicesItemsGetService getService,
    SalesInvoicesItemsUpdateService updateService,
    SalesInvoicesItemsDeleteService deleteService,
    ShipmentLoadsDeliveryClosingCheckService closingCheck
    )
    :ODataController
{
    /// <summary>Cancelamento da requisição (sem HttpContext, nos testes, nenhum).</summary>
    private CancellationToken RequestAborted => HttpContext?.RequestAborted ?? CancellationToken.None;

    [EnableQuery]
    public ActionResult<IEnumerable<SalesInvoiceItem>> Get()
    {
        return Ok(getService.QueryAll());
    }

    [EnableQuery]
    public async Task<ActionResult<SalesInvoiceItem>> Get([FromRoute] Guid key)
    {
        try
        {
            var item = await getService.GetByIdAsync(key);
            return Ok(item);
        }
        catch (Exception ex)
        {
            if (ex is NotFoundException)
            {
                return NotFound();
            }
            
            return BadRequest(ex.Message);
        }
    }
    
    /// <summary>
    /// Coleção pela navegação <c>SalesInvoices({key})/Items</c>. Logo depois do POST de um documento
    /// novo o UI5 v4 lê a coleção filha por navegação; sem a rota o documento gravava e em seguida
    /// aparecia um diálogo de erro de comunicação (404). Método SEPARADO do <c>Get(Guid key)</c>, cuja
    /// chave é a da LINHA — aqui é a do documento (mesmo par de rotas de <c>PurchaseInvoices</c>).
    /// </summary>
    [HttpGet("odata/SalesInvoices({key:guid})/Items")]
    [HttpGet("odata/SalesInvoices/{key:guid}/Items")]
    [EnableQuery]
    public ActionResult<IEnumerable<SalesInvoiceItem>> GetByInvoice([FromRoute] Guid key) =>
        Ok(getService.QueryAll().Where(x => x.SalesInvoiceKey == key));

    /// <summary>
    /// Item pela navegação do documento. O UI5 v4 busca por aqui as "late properties" — campos
    /// que não vieram no request principal porque não estão na grade, como os do diálogo fiscal
    /// (NCM, CST, bases, IBS/CBS, centro de custo). Sem a rota declarada o diálogo abria vazio
    /// em documento já gravado e cada campo virava um 404.
    /// </summary>
    [HttpGet("odata/SalesInvoices({key:guid})/Items({itemKey:guid})")]
    [HttpGet("odata/SalesInvoices/{key:guid}/Items/{itemKey:guid}")]
    [EnableQuery]
    public ActionResult<SalesInvoiceItem> GetInvoiceItem([FromRoute] Guid key, [FromRoute] Guid itemKey)
    {
        var query = getService.QueryAll().Where(x => x.SalesInvoiceKey == key && x.Key == itemKey);

        return Ok(SingleResult.Create(query));
    }

    public async Task<IActionResult> Post([FromBody] SalesInvoiceItem entity)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }
            
        try
        {
            var userName = User.Identity?.Name ?? "Unknown";
            await createService.ExecuteAsync(entity, userName);

            return Created(entity);
        }
        catch (Exception ex)
        {
            if (ex is DefaultException)
            {
                return BadRequest(ex.Message);
            }

            return StatusCode(500, ex.Message);
        }
    }
    
    public async Task<IActionResult> Put([FromRoute] Guid key, [FromBody] SalesInvoiceItem entity)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            // GAC-1226 §8: encerrar a entrega que conclui a carga confere antes as notas dela no SAP e no add-on.
            var uncheckedLoad = entity.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed
                ? await closingCheck.BeforeClosingAsync(key, RequestAborted)
                : null;

            var userName = User.Identity?.Name ?? "Unknown";
            await updateService.ExecuteAsync(key, entity, userName);

            if (uncheckedLoad is { } loadKey)
                await closingCheck.AfterClosingAsync(loadKey, RequestAborted);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception ex)
        {
            if (ex is DefaultException)
            {
                return BadRequest(ex.Message);
            }

            return StatusCode(500, ex.Message);
        }

        return NoContent();
    }

    public async Task<IActionResult> Delete([FromRoute] Guid key)
    {
        try
        {
            var success = await deleteService.ExecuteAsync(key);

            if (!success)
            {
                return NotFound();
            }

            return NoContent();

        }
        catch (Exception ex)
        {
            if (ex is DefaultException or ApplicationException)
            {
                return BadRequest(ex.Message);
            }

            if (ex is NotFoundException)
            {
                return NotFound(ex.Message);
            }

            return StatusCode(500, ex.Message);
        }
    }
    
    [AcceptVerbs("PATCH", "MERGE")]
    public virtual async Task<IActionResult> Patch([FromRoute] Guid key, [FromBody] Delta<SalesInvoiceItem> patch)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        // GAC-1226 §8: encerrar a entrega que conclui a carga confere antes as notas dela no SAP e no add-on, ANTES de
        // carregar a linha: o cancelamento achado grava em escopo próprio, e a linha é lida depois dele. Nota achada
        // cancelada para aqui com o aviso; sem resposta, a conferência segue e a carga Concluída é anotada.
        Guid? uncheckedLoad;
        try
        {
            uncheckedLoad = patch.TryGetPropertyValue(nameof(SalesInvoiceItem.DeliveryStatus), out var status)
                            && status is SalesInvoiceDeliveryStatus.Closed
                ? await closingCheck.BeforeClosingAsync(key, RequestAborted)
                : null;
        }
        catch (DefaultException ex)
        {
            return BadRequest(ex.Message);
        }

        SalesInvoiceItem? t = await getService.GetByIdAsync(key);

        if (t == null)
        {
            return NotFound();
        }

        try
        {
            patch.Patch(t);
            var userName = User.Identity?.Name ?? "Unknown";
            await updateService.ExecuteAsync(key, t, userName);

            if (uncheckedLoad is { } loadKey)
                await closingCheck.AfterClosingAsync(loadKey, RequestAborted);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception ex)
        {
            if (ex is DefaultException or  ApplicationException)
            {
                return BadRequest(ex.Message);
            }

            return StatusCode(500, ex.Message);
        }

        return NoContent();
    }
}