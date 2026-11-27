using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.SAP;

namespace SiagroB1.Web.Controllers;

/// <summary>
/// Listas do SAP para a filial (sequência de NF e depósito). O serviço só existe em SAPB1:
/// em STANDALONE responde 400 em vez de estourar na resolução da dependência.
/// </summary>
public class SapIssuanceLookupsController(IServiceProvider services) : ODataController
{
    private const string SapOnly = "Disponível somente com integração SAP Business One.";

    [HttpGet("odata/SapNfSequences()")]
    public async Task<IActionResult> NfSequencesAsync()
    {
        var lookups = services.GetService<SapIssuanceLookupService>();
        if (lookups is null) return BadRequest(SapOnly);

        return Ok(await lookups.NfSequencesAsync());
    }

    [HttpGet("odata/SapWarehouses(BranchCode={branchCode})")]
    public async Task<IActionResult> WarehousesAsync([FromRoute] string branchCode)
    {
        var lookups = services.GetService<SapIssuanceLookupService>();
        if (lookups is null) return BadRequest(SapOnly);

        // Rotas por atributo entregam o segmento COM as aspas simples do OData.
        return Ok(await lookups.WarehousesAsync(branchCode?.Trim('\'') ?? string.Empty));
    }
}
