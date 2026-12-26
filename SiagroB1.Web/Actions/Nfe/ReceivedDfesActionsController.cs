using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;
using SiagroB1.Web.Actions.FiscalCoverage;

namespace SiagroB1.Web.Actions.Nfe;

/// <summary>
/// Manifestação do destinatário (DF-e): consulta à SEFAZ, agenda, manifestação e XML. Tudo action/function de
/// topo — navegação e late property dão 404 neste projeto. Parâmetro de string do OData é anulável, e o corpo
/// pode chegar sem parâmetros.
/// </summary>
public class ReceivedDfesActionsController(
    ReceivedDfeSyncService sync,
    ReceivedDfeManifestService manifest,
    ReceivedDfeXmlService xml,
    SapReceivedDfesQueryService sapInbox,
    IConfiguration configuration) : ODataController
{
    [HttpPost("odata/ReceivedDfesSync")]
    public async Task<IActionResult> SyncAsync(ODataActionParameters? parameters, CancellationToken ct)
    {
        if (Text(parameters, "BranchCode") is not { Length: > 0 } branchCode)
            return BadRequest("Informe a filial.");

        try { return Ok(await sync.SyncBranchAsync(branchCode, ct)); }
        catch (DefaultException e) { return BadRequest(e.Message); }
        catch (NfeCommunicationException e) { return BadRequest($"Sem resposta da SEFAZ: {e.Message}"); }
    }

    [HttpPost("odata/BranchDfeSyncStatesSetSchedule")]
    public async Task<IActionResult> SetScheduleAsync(ODataActionParameters? parameters, CancellationToken ct)
    {
        if (Text(parameters, "BranchCode") is not { Length: > 0 } branchCode)
            return BadRequest("Informe a filial.");

        // Lista vazia é legítima: desliga a consulta automática.
        var times = parameters!.TryGetValue("Times", out var value) && value is IEnumerable<string> list
            ? list.Where(t => t is not null).ToList()
            : [];

        try { return Ok(await sync.SetScheduleAsync(branchCode, times, ct)); }
        catch (DefaultException e) { return BadRequest(e.Message); }
    }

    [HttpPost("odata/ReceivedDfesManifest")]
    public async Task<IActionResult> ManifestAsync(ODataActionParameters? parameters, CancellationToken ct)
    {
        if (parameters is null || !parameters.TryGetValue("Id", out var idValue) || idValue is null ||
            !int.TryParse(idValue.ToString(), out var id))
            return BadRequest("Informe o documento.");

        if (!Enum.TryParse<NfeManifestationType>(Text(parameters, "Type"), ignoreCase: true, out var type) ||
            !Enum.IsDefined(type))
            return BadRequest("Tipo de manifestação inválido.");

        try { return Ok(await manifest.ExecuteAsync(id, type, Text(parameters, "Justification"), ct)); }
        catch (NotFoundException e) { return NotFound(e.Message); }
        catch (DefaultException e) { return BadRequest(e.Message); }
        catch (NfeCommunicationException e) { return BadRequest($"Sem resposta da SEFAZ: {e.Message}"); }
    }

    [HttpGet("odata/ReceivedDfesXml(Id={id})")]
    public async Task<IActionResult> XmlAsync([FromRoute] int id, CancellationToken ct)
    {
        try { return Ok(await xml.GetDtoAsync(id, ct)); }
        catch (NotFoundException e) { return NotFound(e.Message); }
        catch (DefaultException e) { return BadRequest(e.Message); }
        catch (NfeCommunicationException e) { return BadRequest($"Sem resposta da SEFAZ: {e.Message}"); }
    }

    [HttpGet("odata/SapReceivedDfesSyncStatus()")]
    public async Task<IActionResult> SapReceivedSyncStatusAsync(CancellationToken ct) =>
        Ok(await sapInbox.StatusAsync(ct));

    /// <summary>"Atualizar" da caixa do SAPB1: roda a cópia na hora, para qualquer usuário da tela.</summary>
    [HttpPost("odata/SapReceivedDfesSyncNow")]
    public async Task<IActionResult> SapReceivedSyncNowAsync(CancellationToken ct)
    {
        if (!ErpMode.IsSapB1(configuration)) return NotFound();

        var copy = HttpContext.RequestServices.GetService<SapReceivedDocumentSyncService>();
        if (copy is null) return NotFound();

        // Desligada, a cópia não faria nada e devolveria zeros como se tivesse rodado.
        try { await sapInbox.EnsureEnabledAsync(ct); }
        catch (DefaultException e) { return BadRequest(e.Message); }

        return Ok(await copy.ExecuteNowAsync(ct));
    }

    /// <summary>"Dar entrada" da caixa do SAPB1: o que vai acontecer com a NF-e. Exige FISCAL_COVERAGE_MANAGE ou ADMIN.</summary>
    [HttpGet("odata/ReceivedDfesEntryPreview(Id={id})")]
    public async Task<IActionResult> EntryPreviewAsync([FromRoute] int id, CancellationToken ct)
    {
        if (!ErpMode.IsSapB1(configuration)) return NotFound();

        var preview = HttpContext.RequestServices.GetService<ReceivedDfeEntryPreviewService>();
        if (preview is null) return NotFound();

        var coverage = HttpContext.RequestServices.GetRequiredService<FiscalCoverageSummaryService>();
        if (!await coverage.CanManageAsync(User.Identity?.Name ?? string.Empty))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        try { return Ok(await preview.ExecuteAsync(id, ct)); }
        catch (NotFoundException e) { return NotFound(e.Message); }
        catch (DefaultException e) { return BadRequest(e.Message); }
    }

    /// <summary>
    /// "Dar entrada" quando a prévia responde Adopt: cria o documento da nota que o fiscal já lançou no SAP. Devolve a chave
    /// dele. Exige FISCAL_COVERAGE_MANAGE ou ADMIN.
    /// </summary>
    [HttpPost("odata/ReceivedDfesAdopt")]
    public async Task<IActionResult> AdoptAsync(ODataActionParameters? parameters, CancellationToken ct)
    {
        if (!ErpMode.IsSapB1(configuration)) return NotFound();

        var adopt = HttpContext.RequestServices.GetService<ReceivedDfeAdoptService>();
        if (adopt is null) return NotFound();

        var coverage = HttpContext.RequestServices.GetRequiredService<FiscalCoverageSummaryService>();
        if (!await coverage.CanManageAsync(User.Identity?.Name ?? string.Empty))
            return StatusCode(StatusCodes.Status403Forbidden, FiscalCoverageActionParameters.ForbiddenMessage);

        if (FiscalCoverageActionParameters.Int(parameters, "Id") is not { } id)
            return BadRequest("Informe o documento.");

        try { return Ok(await adopt.ExecuteAsync(id, User.Identity?.Name ?? "Unknown", ct)); }
        catch (NotFoundException e) { return NotFound(e.Message); }
        catch (DefaultException e) { return BadRequest(e.Message); }
    }

    private static string? Text(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) ? value?.ToString()?.Trim() : null;
}
