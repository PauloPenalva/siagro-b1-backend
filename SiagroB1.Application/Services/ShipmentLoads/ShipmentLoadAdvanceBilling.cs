using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// NF antecipada pela carga planejada (GAC-1226 §7): a NF sai antes de o caminhão carregar, para o cliente agendar a
/// descarga no porto. Só em SAPB1, com "Cobertura fiscal ligada" e "Emitir NF antes da expedição".
/// </summary>
public static class ShipmentLoadAdvanceBilling
{
    private const decimal Tolerance = 0.001m;

    /// <summary>Recusa das operações que dependem do romaneio (recusa, transbordo, ticket, conferência).</summary>
    public static string NotShippedMessage(string? loadCode) => $"A carga {loadCode} ainda não foi expedida.";

    /// <summary>A emissão antecipada está ligada: SAPB1, cobertura fiscal ligada (com início) e a chave própria.</summary>
    public static async Task<bool> IsEnabledAsync(AppDbContext context, IConfiguration? configuration)
    {
        if (!ErpMode.IsSapB1(configuration))
            return false;

        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate, s.AdvanceBillingEnabled })
            .FirstOrDefaultAsync();

        return settings is { FiscalCoverageEnabled: true, FiscalCoverageStartDate: not null, AdvanceBillingEnabled: true };
    }

    /// <summary>
    /// A carga tem NF antecipada viva — "viva" na definição do recálculo
    /// (<see cref="ShipmentLoadsRecalculateInvoicedService.LiveInvoiceStatuses"/>).
    /// </summary>
    public static Task<bool> HasLiveAsync(AppDbContext context, Guid loadKey) =>
        HasLiveAsync(context, loadKey, excludedInvoiceKeys: null);

    /// <param name="excludedInvoiceKeys">Documentos removidos na mesma transação, como no recálculo.</param>
    public static Task<bool> HasLiveAsync(AppDbContext context, Guid loadKey, ICollection<Guid>? excludedInvoiceKeys)
    {
        var query = ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey)
            .Where(i => i.IsAdvanceBilling);

        if (excludedInvoiceKeys is { Count: > 0 })
            query = query.Where(i => !excludedInvoiceKeys.Contains(i.Key));

        return query.AnyAsync();
    }

    /// <summary>
    /// Planejado da liberação na carga menos o que as NFs normais vivas da carga já faturaram por ela. Liberação fora
    /// dos Contratos Planejados: zero.
    /// </summary>
    /// <remarks>
    /// A devolução confirmada NÃO devolve planejado: sem romaneio não há recusa, e a NF devolvida continua viva
    /// (<c>Returned</c>). Errar para o lado de recusar uma NF é recuperável; faturar acima do planejado não.
    /// </remarks>
    public static async Task<decimal> RemainingForReleaseAsync(AppDbContext context, Guid loadKey, Guid releaseKey)
    {
        var planned = await PlannedForReleaseAsync(context, loadKey, releaseKey) ?? decimal.Zero;

        var liveKeys = await ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey)
            .Select(i => (Guid?)i.Key)
            .ToListAsync();

        var billed = liveKeys.Count == 0
            ? decimal.Zero
            : await context.SalesInvoicesItems
                .Where(item => liveKeys.Contains(item.SalesInvoiceKey) && item.SalesShipmentReleaseKey == releaseKey)
                .SumAsync(item => (decimal?)item.Quantity) ?? decimal.Zero;

        // Nunca negativo: planejado abaixo do faturado (dado antigo, ou gravado por fora das telas) é "nada a faturar".
        return Math.Max(decimal.Zero, decimal.Round(planned - billed, 3, MidpointRounding.ToEven));
    }

    /// <summary>
    /// Soma planejada da liberação nos Contratos Planejados da carga: <c>null</c> quando a liberação não está lá; zero
    /// quando está sem quantidade.
    /// </summary>
    internal static async Task<decimal?> PlannedForReleaseAsync(AppDbContext context, Guid loadKey, Guid releaseKey)
    {
        var rows = await context.ShipmentLoadsPlannedSalesContracts.AsNoTracking()
            .Where(p => p.ShipmentLoadKey == loadKey && p.SalesShipmentReleaseKey == releaseKey)
            .Select(p => p.PlannedQuantity)
            .ToListAsync();

        return rows.Count == 0 ? null : rows.Sum(q => q ?? decimal.Zero);
    }

    /// <summary>
    /// Guarda da NF antecipada, chamada por <see cref="ShipmentLoadsBillingGuardService"/> para a carga sem romaneio
    /// (<c>Planned</c> ou já <c>AdvanceInvoiced</c>). A transportadora é conferida por quem chama, entre a placa e a
    /// liberação.
    /// </summary>
    internal static void EnsureVehicle(ShipmentLoad load)
    {
        if (string.IsNullOrWhiteSpace(load.TruckCode) ||
            (string.IsNullOrWhiteSpace(load.TruckDriverCode) && string.IsNullOrWhiteSpace(load.TruckDriverName)))
            throw new ApplicationException($"Informe placa e motorista na carga {load.Code} antes de emitir a NF.");
    }

    internal static async Task EnsureReleaseAsync(AppDbContext context, ShipmentLoad load, Guid releaseKey, decimal quantity)
    {
        var planned = await PlannedForReleaseAsync(context, load.Key, releaseKey);

        if (planned is null)
            throw new ApplicationException(
                $"A liberação escolhida não está em Contratos Planejados da carga {load.Code}.");

        if (planned <= Tolerance)
            throw new ApplicationException("Informe a quantidade planejada da liberação antes de emitir a NF.");

        var remaining = await RemainingForReleaseAsync(context, load.Key, releaseKey);

        if (quantity > remaining + Tolerance)
            throw new ApplicationException(
                $"Quantidade a faturar ({quantity.ToString("N3", PtBr)}) maior que o planejado disponível " +
                $"({remaining.ToString("N3", PtBr)}).");
    }

    /// <summary>Faturado pelas NFs ANTECIPADAS vivas da carga naquela liberação.</summary>
    public static async Task<decimal> BilledInAdvanceAsync(AppDbContext context, Guid loadKey, Guid releaseKey)
    {
        var keys = await ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey)
            .Where(i => i.IsAdvanceBilling)
            .Select(i => (Guid?)i.Key)
            .ToListAsync();

        if (keys.Count == 0)
            return decimal.Zero;

        return await context.SalesInvoicesItems
            .Where(item => keys.Contains(item.SalesInvoiceKey) && item.SalesShipmentReleaseKey == releaseKey)
            .SumAsync(item => (decimal?)item.Quantity) ?? decimal.Zero;
    }

    /// <summary>
    /// Retirada da liberação dos Contratos Planejados (linha removida, ou a liberação/contrato excluídos): recusada
    /// enquanto a carga tiver NF antecipada viva por ela — o planejado é o que sustenta a NF sem romaneio.
    /// </summary>
    public static async Task EnsureCanRemovePlannedAsync(
        AppDbContext context, Guid loadKey, Guid? releaseKey, string? contractCode)
    {
        if (releaseKey is { } key && await BilledInAdvanceAsync(context, loadKey, key) > Tolerance)
            throw new ApplicationException(
                $"A liberação do contrato {contractCode} já tem NF antecipada nesta carga. Cancele a NF antes de retirá-la.");
    }

    /// <summary>Mesma trava, para todas as linhas planejadas atingidas por uma exclusão de liberação ou contrato.</summary>
    public static async Task EnsureCanRemovePlannedAsync(AppDbContext context, IQueryable<ShipmentLoadPlannedSalesContract> rows)
    {
        var planned = await rows
            .Select(p => new { p.ShipmentLoadKey, p.SalesShipmentReleaseKey, ContractCode = p.Contract!.Code })
            .ToListAsync();

        foreach (var row in planned)
            await EnsureCanRemovePlannedAsync(context, row.ShipmentLoadKey, row.SalesShipmentReleaseKey, row.ContractCode);
    }

    /// <summary>
    /// Nova quantidade planejada da liberação (nula = sem quantidade): nunca abaixo do já faturado antecipadamente. Hoje
    /// nenhuma tela altera a quantidade de uma linha planejada (só inclui e retira); a regra fica aqui para quem vier.
    /// </summary>
    public static async Task EnsurePlannedQuantityAsync(
        AppDbContext context, Guid loadKey, Guid releaseKey, string? contractCode, decimal? quantity)
    {
        var billed = await BilledInAdvanceAsync(context, loadKey, releaseKey);

        if (billed > Tolerance && (quantity ?? decimal.Zero) < billed - Tolerance)
        {
            var unit = await context.ShipmentLoads.AsNoTracking()
                .Where(l => l.Key == loadKey).Select(l => l.UnitOfMeasureCode).FirstOrDefaultAsync();
            throw new ApplicationException(
                $"A quantidade planejada do contrato {contractCode} não pode ficar abaixo do já faturado " +
                $"antecipadamente ({billed.ToString("N3", PtBr)} {unit}).");
        }
    }

    private static readonly System.Globalization.CultureInfo PtBr = new("pt-BR");
}
