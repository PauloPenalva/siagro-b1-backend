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

        row.InvoiceSyncEnabled = model.InvoiceSyncEnabled;
        row.InvoiceSyncIntervalMinutes = model.InvoiceSyncIntervalMinutes;
        if (model.RuralProducerGroupCodes is not null)
            row.RuralProducerGroupCodes = groupCodes;

        await db.SaveChangesAsync();

        return ToModel(row);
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
    };
}
