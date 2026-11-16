using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.LegacyNfes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Web.Controllers;

/// <summary>
/// Histórico de NF-e do legado (Caché): SOMENTE LEITURA. Não há POST/PATCH/PUT/DELETE de propósito — a carga
/// vem da importação, nunca da tela. O XML só sai por <c>/Xml</c>.
/// </summary>
public class LegacyNfesController(LegacyNfeGetService getService) : ODataController
{
    // $expand bloqueado: a projeção da lista não preenche as navegações (e o XML dos eventos poderia vazar).
    // Itens e eventos têm rotas próprias.
    private const AllowedQueryOptions NoExpand = AllowedQueryOptions.All & ~AllowedQueryOptions.Expand;

    [EnableQuery(AllowedQueryOptions = NoExpand)]
    public ActionResult<IEnumerable<LegacyNfe>> Get() => Ok(getService.Query());

    [EnableQuery(AllowedQueryOptions = NoExpand)]
    public IActionResult Get([FromRoute] Guid key)
    {
        var result = getService.Query().Where(x => x.Key == key);
        return Ok(Microsoft.AspNetCore.OData.Results.SingleResult.Create(result));
    }

    [HttpGet("odata/LegacyNfes({key:guid})/Items")]
    [HttpGet("odata/LegacyNfes/{key:guid}/Items")]
    [EnableQuery(AllowedQueryOptions = NoExpand)]
    public ActionResult<IEnumerable<LegacyNfeItem>> GetItems([FromRoute] Guid key) => Ok(getService.QueryItems(key));

    [HttpGet("odata/LegacyNfes({key:guid})/Events")]
    [HttpGet("odata/LegacyNfes/{key:guid}/Events")]
    [EnableQuery(AllowedQueryOptions = NoExpand)]
    public ActionResult<IEnumerable<LegacyNfeEvent>> GetEvents([FromRoute] Guid key) => Ok(getService.QueryEvents(key));

    [HttpGet("odata/LegacyNfes({key:guid})/Xml")]
    [HttpGet("odata/LegacyNfes/{key:guid}/Xml")]
    public async Task<IActionResult> GetXml([FromRoute] Guid key)
    {
        try
        {
            var (fileName, xml) = await getService.GetXmlAsync(key);
            return File(Encoding.UTF8.GetBytes(xml), "application/xml", fileName);
        }
        catch (NotFoundException)
        {
            return NotFound();
        }
    }
}
