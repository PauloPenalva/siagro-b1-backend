using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.Financials.LegacyImport;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Dtos.LegacyImport;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Web.Controllers;

/// <summary>
/// Carga de títulos e baixas do legado. Só STANDALONE, só ADMIN (papel via perfil, HasRoleAsync) e só com
/// <c>Migration:LegacyImportEnabled=true</c>; desligado, a rota nem aparece (404).
/// </summary>
public class FinancialLegacyImportController(
    FinancialLegacyImportService service, IUserPermissions userPermissions, IConfiguration configuration) : ODataController
{
    [HttpPost("odata/FinancialLegacyImport/Import")]
    public async Task<IActionResult> ImportAsync([FromBody] List<LegacyTitleImportDto> batch)
    {
        if (!ErpMode.IsStandalone(configuration) || !configuration.GetValue<bool>("Migration:LegacyImportEnabled"))
            return NotFound();

        if (!await userPermissions.HasRoleAsync(User.Identity?.Name ?? string.Empty, Roles.Admin))
            return StatusCode(403, "Somente administradores podem importar dados do legado.");

        if (batch is null || batch.Count == 0)
            return BadRequest("Lote vazio.");

        try
        {
            return Ok(await service.ImportAsync(batch));
        }
        catch (DefaultException e)
        {
            return BadRequest(e.Message);
        }
    }
}
