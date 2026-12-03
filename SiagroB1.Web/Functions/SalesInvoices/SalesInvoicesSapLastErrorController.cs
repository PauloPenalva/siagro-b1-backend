using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;

namespace SiagroB1.Web.Functions.SalesInvoices;

/// <summary>
/// Último erro do SAP no documento de saída (GAC-1226 parte B): a faixa da tela mostra por que o esboço ou a
/// efetivação não deu certo, pelo tipo do documento (a devolução marcada lê os pedidos da nota de crédito). Vazio quando a última gravação no SAP deu certo, ou quando não houve nenhuma.
/// </summary>
/// <remarks>
/// O registro de pedidos só existe em SAPB1; em STANDALONE ele não é registrado e a resposta é sempre vazia.
/// </remarks>
public class SalesInvoicesSapLastErrorController(SapDocumentRequestLog? log = null) : ODataController
{
    [HttpGet("odata/SalesInvoicesSapLastError(Key={key})")]
    public async Task<IActionResult> GetAsync([FromRoute] Guid key) =>
        Ok(log is null ? string.Empty : await log.LastErrorOfDocumentAsync(key));
}
