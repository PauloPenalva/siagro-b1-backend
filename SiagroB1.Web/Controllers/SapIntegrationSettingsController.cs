using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Web.Controllers;

/// <summary>
/// Tela "Integração SAP" (só SAPB1, só ADMIN): liga/desliga e intervalo da sincronização do cancelamento das
/// invoices vinculadas (GAC-1226), mais o botão "Sincronizar agora". Mesmo estilo do EmailSettings: função de
/// leitura e ações, sem entity set.
/// </summary>
public class SapIntegrationSettingsController(
    SapIntegrationSettingsService settings,
    IServiceProvider services,
    IUserPermissions userPermissions,
    IConfiguration configuration) : ODataController
{
    private const string SapOnly = "Disponível somente com integração SAP Business One.";
    private const string AdminOnly = "Somente administradores podem configurar a integração com o SAP.";

    private async Task<IActionResult?> GuardAsync()
    {
        if (!ErpMode.IsSapB1(configuration)) return BadRequest(SapOnly);

        // Papel ADMIN via perfil (HasRoleAsync), não a flag IsAdmin do usuário.
        if (!await userPermissions.HasRoleAsync(User.Identity?.Name ?? string.Empty, Roles.Admin))
            return StatusCode(403, AdminOnly);

        return null;
    }

    /// <summary>Valor de parâmetro que não converte: 400 com a mensagem, não 500.</summary>
    private sealed class InvalidParameterException(string message) : Exception(message);

    private static T? Optional<T>(ODataActionParameters p, string name) where T : struct =>
        Convert(p, name, $"Valor inválido em {name}.",
            v => (T)System.Convert.ChangeType(v, typeof(T), System.Globalization.CultureInfo.InvariantCulture));

    private static decimal? OptionalDecimal(ODataActionParameters p, string name) =>
        Convert(p, name, $"Valor inválido em {name}.",
            v => System.Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Horas inteiras: 1,5 recusa em vez de arredondar em silêncio.</summary>
    private static int? OptionalHours(ODataActionParameters p, string name) =>
        Convert(p, name, "O prazo de cancelamento deve ser um número inteiro de horas.", v =>
        {
            var hours = System.Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture);
            return hours == decimal.Truncate(hours) ? (int)hours : throw new FormatException();
        });

    private static T? Convert<T>(ODataActionParameters p, string name, string message, Func<object, T> convert) where T : struct
    {
        if (!p.TryGetValue(name, out var v) || v is null)
            return null;
        try
        {
            return convert(v);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidParameterException(message);
        }
    }

    private static DateTime? OptionalDate(ODataActionParameters p, string name) => p.TryGetValue(name, out var v) ? v switch
    {
        DateTimeOffset o => o.DateTime,
        DateTime d => d,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        _ => null,
    } : null;

    [HttpGet("odata/SapIntegrationSettingsGet")]
    public async Task<IActionResult> GetAsync()
    {
        if (await GuardAsync() is { } denied) return denied;

        return Ok(await settings.GetAsync());
    }

    [HttpPost("odata/SapIntegrationSettingsSave")]
    public async Task<IActionResult> SaveAsync([FromBody] ODataActionParameters parameters)
    {
        if (await GuardAsync() is { } denied) return denied;

        if (parameters is null
            || !parameters.TryGetValue("InvoiceSyncEnabled", out var enabled) || enabled is null
            || !parameters.TryGetValue("InvoiceSyncIntervalMinutes", out var interval) || interval is null)
            return BadRequest("Parâmetros obrigatórios: InvoiceSyncEnabled, InvoiceSyncIntervalMinutes.");

        try
        {
            // A última execução não é parâmetro: só o serviço de sincronização a grava.
            var model = new SapIntegrationSettingsModel
            {
                InvoiceSyncEnabled = System.Convert.ToBoolean(enabled),
                InvoiceSyncIntervalMinutes = System.Convert.ToInt32(interval),
                // Opcional: ausente ou nulo mantém o gravado.
                RuralProducerGroupCodes = parameters.TryGetValue("RuralProducerGroupCodes", out var groups) ? groups as string : null,
                // Cobertura fiscal (GAC-1226): opcionais; decimais chegam como double (o OData recusa decimal como string).
                FiscalCoverageEnabled = Optional<bool>(parameters, "FiscalCoverageEnabled"),
                FiscalCoverageStartDate = OptionalDate(parameters, "FiscalCoverageStartDate"),
                PurchaseCoverageEnabled = Optional<bool>(parameters, "PurchaseCoverageEnabled"),
                PurchaseCoverageStartDate = OptionalDate(parameters, "PurchaseCoverageStartDate"),
                AdvanceBillingEnabled = Optional<bool>(parameters, "AdvanceBillingEnabled"),
                FiscalAdjustmentsEnabled = Optional<bool>(parameters, "FiscalAdjustmentsEnabled"),
                CoverageRequireSameItem = Optional<bool>(parameters, "CoverageRequireSameItem"),
                CoverageToleranceQuantity = OptionalDecimal(parameters, "CoverageToleranceQuantity"),
                CoverageToleranceAmount = OptionalDecimal(parameters, "CoverageToleranceAmount"),
                NfeCancellationDeadlineHours = OptionalHours(parameters, "NfeCancellationDeadlineHours"),
                NfeCancellationWarningText = parameters.TryGetValue("NfeCancellationWarningText", out var warning) ? warning as string : null,
            };
            // Utilizações da entrega futura: só o parâmetro que veio é atribuído (nulo limpa; ausente mantém).
            if (parameters.ContainsKey("FutureDeliveryMotherUsageCode"))
                model.FutureDeliveryMotherUsageCode = Optional<int>(parameters, "FutureDeliveryMotherUsageCode");
            if (parameters.ContainsKey("FutureDeliveryRemittanceUsageCode"))
                model.FutureDeliveryRemittanceUsageCode = Optional<int>(parameters, "FutureDeliveryRemittanceUsageCode");

            return Ok(await settings.SaveAsync(model));
        }
        catch (Exception e) when (e is DefaultException or InvalidParameterException)
        {
            return BadRequest(e.Message);
        }
    }

    [HttpPost("odata/SapInvoiceSyncRunNow")]
    public async Task<IActionResult> RunNowAsync(CancellationToken ct)
    {
        if (await GuardAsync() is { } denied) return denied;

        // O serviço só é registrado no ramo SAPB1 do Program (precisa do SapErpDbContext).
        var sync = services.GetService<SapInvoiceSyncService>();
        if (sync is null) return BadRequest(SapOnly);

        try
        {
            await sync.ExecuteAsync(ct, force: true);
        }
        catch (DefaultException e)
        {
            // Outra sincronização da empresa em andamento (manual ou agendada).
            return BadRequest(e.Message);
        }

        return Ok(await settings.GetAsync());
    }
}
