using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Configuração da integração SAP da empresa (linha única). Sem linha, vale o padrão: a tela abre
/// e o job roda sem exigir semeadura.
/// </summary>
public class SapIntegrationSettingsService(IUnitOfWork db)
{
    private const int SingleKey = 1;

    public async Task<SapIntegrationSettingsModel> GetAsync()
    {
        var row = await db.Context.SapIntegrationSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SingleKey);
        return ToModel(row ?? new SapIntegrationSettings());
    }

    /// <summary>Grava liga/desliga e intervalo. A última execução nunca vem do cliente.</summary>
    public async Task<SapIntegrationSettingsModel> SaveAsync(SapIntegrationSettingsModel model)
    {
        if (model.InvoiceSyncIntervalMinutes is < SapIntegrationSettings.MinIntervalMinutes or > SapIntegrationSettings.MaxIntervalMinutes)
            throw new DefaultException("Informe um intervalo entre 1 e 1440 minutos.");

        // Nulo = o cliente não mandou o campo: mantém o gravado.
        var groupCodes = model.RuralProducerGroupCodes is null ? null : NormalizeGroupCodes(model.RuralProducerGroupCodes);

        var row = await db.Context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == SingleKey);

        if (row is null)
        {
            row = new SapIntegrationSettings { Key = SingleKey };
            db.Context.SapIntegrationSettings.Add(row);
        }

        await ApplyCoverageAsync(row, model);

        row.InvoiceSyncEnabled = model.InvoiceSyncEnabled;
        row.InvoiceSyncIntervalMinutes = model.InvoiceSyncIntervalMinutes;
        if (model.RuralProducerGroupCodes is not null)
            row.RuralProducerGroupCodes = groupCodes;

        await db.SaveChangesAsync();

        return ToModel(row);
    }

    /// <summary>
    /// Campos da cobertura fiscal (GAC-1226): nulo mantém o gravado. Valida o resultado final (o que fica gravado),
    /// não só o que veio, e só então altera a linha.
    /// </summary>
    private async Task ApplyCoverageAsync(SapIntegrationSettings row, SapIntegrationSettingsModel model)
    {
        var enabled = model.FiscalCoverageEnabled ?? row.FiscalCoverageEnabled;
        var startDate = model.FiscalCoverageStartDate ?? row.FiscalCoverageStartDate;
        var advance = model.AdvanceBillingEnabled ?? row.AdvanceBillingEnabled;
        var toleranceQuantity = model.CoverageToleranceQuantity ?? row.CoverageToleranceQuantity;
        var toleranceAmount = model.CoverageToleranceAmount ?? row.CoverageToleranceAmount;
        var deadline = model.NfeCancellationDeadlineHours ?? row.NfeCancellationDeadlineHours;

        if (enabled && startDate is null)
            throw new DefaultException("Informe a data de início da cobertura fiscal.");

        if (advance && !enabled)
            throw new DefaultException("A emissão de NF antes da expedição exige a cobertura fiscal ligada.");

        if (toleranceQuantity < 0 || toleranceAmount < 0)
            throw new DefaultException("A tolerância não pode ser negativa.");

        if (deadline < 1)
            throw new DefaultException("O prazo de cancelamento deve ser de pelo menos 1 hora.");

        // A data decide quais NFs entram na cobertura: com vínculo gravado, mudá-la reescreveria o histórico.
        if (model.FiscalCoverageStartDate is { } newDate && row.FiscalCoverageStartDate is { } oldDate
            && newDate.Date != oldDate.Date
            && await db.Context.FiscalCoverageLinks.AnyAsync())
            throw new DefaultException("A data de início não pode mudar: já existem vínculos de cobertura fiscal.");

        row.FiscalCoverageEnabled = enabled;
        row.FiscalCoverageStartDate = startDate?.Date;
        row.AdvanceBillingEnabled = advance;
        row.CoverageToleranceQuantity = decimal.Round(toleranceQuantity, 3, MidpointRounding.ToEven);
        row.CoverageToleranceAmount = decimal.Round(toleranceAmount, 2, MidpointRounding.ToEven);
        row.NfeCancellationDeadlineHours = deadline;
        if (model.CoverageRequireSameItem is not null)
            row.CoverageRequireSameItem = model.CoverageRequireSameItem.Value;
        if (model.NfeCancellationWarningText is not null)
            row.NfeCancellationWarningText = string.IsNullOrWhiteSpace(model.NfeCancellationWarningText)
                ? null
                : model.NfeCancellationWarningText.Trim();
    }

    /// <summary>Códigos numéricos válidos da lista separada por vírgula; o resto é ignorado.</summary>
    public static IReadOnlySet<short> ParseGroupCodes(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => short.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (short?)n : null)
            .Where(n => n is not null).Select(n => n!.Value).ToHashSet();

    private static string? NormalizeGroupCodes(string csv)
    {
        var parts = csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var numbers = new SortedSet<short>();
        foreach (var part in parts)
        {
            if (!short.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new DefaultException("Informe os grupos de produtor rural pelos códigos do SAP.");
            numbers.Add(n);
        }

        return numbers.Count == 0 ? null : string.Join(',', numbers);
    }

    public static SapIntegrationSettingsModel ToModel(SapIntegrationSettings row) => new()
    {
        InvoiceSyncEnabled = row.InvoiceSyncEnabled,
        InvoiceSyncIntervalMinutes = row.InvoiceSyncIntervalMinutes,
        InvoiceSyncLastRunAt = row.InvoiceSyncLastRunAt,
        RuralProducerGroupCodes = row.RuralProducerGroupCodes,
        FiscalCoverageEnabled = row.FiscalCoverageEnabled,
        FiscalCoverageStartDate = row.FiscalCoverageStartDate,
        AdvanceBillingEnabled = row.AdvanceBillingEnabled,
        CoverageRequireSameItem = row.CoverageRequireSameItem,
        CoverageToleranceQuantity = row.CoverageToleranceQuantity,
        CoverageToleranceAmount = row.CoverageToleranceAmount,
        NfeCancellationDeadlineHours = row.NfeCancellationDeadlineHours,
        NfeCancellationWarningText = string.IsNullOrWhiteSpace(row.NfeCancellationWarningText)
            ? SapIntegrationSettings.DefaultCancellationWarningText
            : row.NfeCancellationWarningText,
    };
}
