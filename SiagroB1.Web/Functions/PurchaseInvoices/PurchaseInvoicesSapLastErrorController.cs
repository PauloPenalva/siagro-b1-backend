using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Web.Functions.PurchaseInvoices;

/// <summary>
/// Último erro do SAP no Documento de Entrada (GAC-1226 fatia 3): a faixa da tela mostra por que o esboço, a efetivação
/// ou o estorno não deu certo. Lê os pedidos do tipo <see cref="SapRequestDocumentType.PurchaseInvoice"/> e <see cref="SapRequestDocumentType.PurchaseReturn"/> (a devolução de compra, GAC-1226 fatia 5): vale o mais recente. Vazio quando
/// a última gravação no SAP deu certo, ou quando não houve nenhuma.
/// </summary>
/// <remarks>
/// O registro de pedidos só existe em SAPB1; em STANDALONE ele não é registrado e a resposta é sempre vazia.
/// </remarks>
public class PurchaseInvoicesSapLastErrorController(SapDocumentRequestLog? log = null) : ODataController
{
    [HttpGet("odata/PurchaseInvoicesSapLastError(Key={key})")]
    public async Task<IActionResult> GetAsync([FromRoute] Guid key) =>
        Ok(log is null ? string.Empty : await log.LastErrorAsync(key, SapRequestDocumentType.PurchaseInvoice, SapRequestDocumentType.PurchaseReturn));
}
