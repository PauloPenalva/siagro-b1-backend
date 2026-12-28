using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Configuração da cobertura fiscal da compra (GAC-1226). Só existe com SAPB1, cobertura de venda ligada,
/// cobertura de compra ligada e data de início; em qualquer outro caso a leitura devolve nulo e a compra fica como hoje.
/// </summary>
public sealed record PurchaseCoverageSettings(
    DateTime StartDate, bool RequireSameItem, int? MotherUsageCode = null, int? RemittanceUsageCode = null)
{
    private const int SettingsKey = 1;

    private sealed record Row(
        bool FiscalCoverageEnabled, bool PurchaseCoverageEnabled, DateTime? PurchaseCoverageStartDate, bool CoverageRequireSameItem,
        int? FutureDeliveryMotherUsageCode, int? FutureDeliveryRemittanceUsageCode);

    private static IQueryable<Row> Query(DbContext context) =>
        context.Set<SapIntegrationSettings>().AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new Row(s.FiscalCoverageEnabled, s.PurchaseCoverageEnabled, s.PurchaseCoverageStartDate, s.CoverageRequireSameItem,
                s.FutureDeliveryMotherUsageCode, s.FutureDeliveryRemittanceUsageCode));

    private static PurchaseCoverageSettings? From(Row? row) =>
        row is { FiscalCoverageEnabled: true, PurchaseCoverageEnabled: true, PurchaseCoverageStartDate: { } start }
            ? new PurchaseCoverageSettings(start.Date, row.CoverageRequireSameItem,
                row.FutureDeliveryMotherUsageCode, row.FutureDeliveryRemittanceUsageCode)
            : null;

    public static PurchaseCoverageSettings? TryRead(DbContext context, bool isSapB1) =>
        isSapB1 ? From(Query(context).FirstOrDefault()) : null;

    public static async Task<PurchaseCoverageSettings?> TryReadAsync(DbContext context, bool isSapB1, CancellationToken ct = default) =>
        isSapB1 ? From(await Query(context).FirstOrDefaultAsync(ct)) : null;

    /// <summary>Atalho para quem tem só o <see cref="IConfiguration"/>; configuração nula vale cobertura desligada.</summary>
    public static Task<PurchaseCoverageSettings?> TryReadAsync(DbContext context, IConfiguration? configuration) =>
        TryReadAsync(context, ErpMode.IsSapB1(configuration));
}
