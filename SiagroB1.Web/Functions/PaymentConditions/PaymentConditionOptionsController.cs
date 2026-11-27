using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Web.Functions.PaymentConditions;

/// <summary>
/// Condições de pagamento para escolher no complemento fiscal, nos dois modos: tabela local em
/// STANDALONE, OCTG do SAP em SAPB1 (quem decide é a fonte registrada no DI).
/// </summary>
public class PaymentConditionOptionsController(IPaymentConditionLookup lookup) : ODataController
{
    [HttpGet("odata/PaymentConditionOptions()")]
    public async Task<IActionResult> Get()
    {
        var options = await lookup.ListActiveAsync();

        // Code vai como texto, igual às demais listas do SAP (SapOptionDto), e o UI5 lê PascalCase.
        return Ok(options.Select(o => new SapOptionDto { Code = o.Code.ToString(), Name = o.Name }));
    }
}
