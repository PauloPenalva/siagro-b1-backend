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
    /// O faturado é LÍQUIDO das devoluções CONFIRMADAS de cada nota (<see cref="NetBilledForReleaseAsync"/>): a NF
    /// devolvida continua viva (<c>Returned</c>), mas o que voltou devolve o planejado. Devolução ainda pendente não
    /// devolve nada.
    /// </remarks>
    public static async Task<decimal> RemainingForReleaseAsync(AppDbContext context, Guid loadKey, Guid releaseKey)
    {
        var planned = await PlannedForReleaseAsync(context, loadKey, releaseKey) ?? decimal.Zero;
        var billed = await NetBilledForReleaseAsync(
            context, ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey), releaseKey);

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
    public static Task<decimal> BilledInAdvanceAsync(AppDbContext context, Guid loadKey, Guid releaseKey) =>
        NetBilledForReleaseAsync(
            context,
            ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey).Where(i => i.IsAdvanceBilling),
            releaseKey);

    /// <summary>
    /// Faturado pelas notas na liberação, LÍQUIDO das devoluções CONFIRMADAS de cada nota (mesmo critério do faturado da
    /// carga): a NF antecipada devolvida inteira não prende o planejado. A devolução aponta a nota, não a liberação: o
    /// devolvido de cada nota é repartido entre as liberações dela na proporção das linhas.
    /// </summary>
    private static async Task<decimal> NetBilledForReleaseAsync(
        AppDbContext context, IQueryable<SalesInvoice> notes, Guid releaseKey)
    {
        var lines = await notes
            .SelectMany(i => i.Items, (i, item) => new { NoteKey = i.Key, item.SalesShipmentReleaseKey, item.Quantity })
            .ToListAsync();

        if (lines.Count == 0)
            return decimal.Zero;

        var noteKeys = lines.Select(l => (Guid?)l.NoteKey).Distinct().ToList();
        var returned = (await context.SalesInvoices
                .Where(i => i.InvoiceType == SalesInvoiceType.Return
                            && i.InvoiceStatus == InvoiceStatus.Confirmed
                            && noteKeys.Contains(i.SalesInvoiceOriginKey))
                .SelectMany(i => i.Items, (i, item) => new { Origin = i.SalesInvoiceOriginKey!.Value, item.Quantity })
                .ToListAsync())
            .GroupBy(r => r.Origin)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));

        var net = decimal.Zero;
        foreach (var note in lines.GroupBy(l => l.NoteKey))
        {
            var total = note.Sum(l => l.Quantity);
            var inRelease = note.Where(l => l.SalesShipmentReleaseKey == releaseKey).Sum(l => l.Quantity);
            if (total <= decimal.Zero || inRelease <= decimal.Zero)
                continue;

            var back = Math.Min(total, returned.GetValueOrDefault(note.Key)) * inRelease / total;
            net += inRelease - back;
        }

        return decimal.Round(net, 3, MidpointRounding.ToEven);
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
    /// GAC-1226 §7.2/§7.3: a carga já faturada aceita romaneio (vincular ou "Expedir") enquanto o expedido for menor que
    /// o faturado por NF antecipada viva — na Faturada antecipada (nada expedido) ou na Faturada/Descarregada com sobra.
    /// </summary>
    /// <remarks>
    /// Depende da nota viva, não da configuração: desligar a emissão antecipada depois de emitir não pode deixar a carga
    /// sem como expedir. A NF antecipada devolvida inteira não consome nada: a carga volta a Planejada e recebe romaneio
    /// por esse caminho, sem sobra.
    /// </remarks>
    public static bool AcceptsShipments(ShipmentLoad load, bool hasLiveAdvance) =>
        load.Status == ShipmentLoadStatus.AdvanceInvoiced
        || (load.Status is ShipmentLoadStatus.Invoiced or ShipmentLoadStatus.Discharged
            && load.InvoiceExcessQuantity > Tolerance
            && hasLiveAdvance);

    /// <summary>
    /// <see cref="AcceptsShipments"/> consultando a nota viva só quando a situação pode aceitar: as demais cargas não
    /// ganham consulta nova.
    /// </summary>
    public static async Task<bool> AcceptsShipmentsAsync(AppDbContext context, ShipmentLoad load) =>
        (load.Status is ShipmentLoadStatus.AdvanceInvoiced or ShipmentLoadStatus.Invoiced or ShipmentLoadStatus.Discharged)
        && AcceptsShipments(load, await HasLiveAsync(context, load.Key));

    /// <summary>
    /// Faturado LÍQUIDO (menos devoluções confirmadas) pelas notas normais vivas da carga que NÃO são antecipadas: é o que
    /// o expedido precisa cobrir quando um romaneio sai da carga (§7.3).
    /// </summary>
    public static async Task<decimal> NonAdvanceInvoicedAsync(AppDbContext context, Guid loadKey)
    {
        var keys = await ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey)
            .Where(i => !i.IsAdvanceBilling)
            .Select(i => (Guid?)i.Key)
            .ToListAsync();

        if (keys.Count == 0)
            return decimal.Zero;

        var billed = await context.SalesInvoicesItems
            .Where(item => keys.Contains(item.SalesInvoiceKey))
            .SumAsync(item => (decimal?)item.Quantity) ?? decimal.Zero;

        var returned = await context.SalesInvoices
            .Where(i => i.InvoiceType == SalesInvoiceType.Return
                        && i.InvoiceStatus == InvoiceStatus.Confirmed
                        && keys.Contains(i.SalesInvoiceOriginKey))
            .SelectMany(i => i.Items)
            .SumAsync(item => (decimal?)item.Quantity) ?? decimal.Zero;

        return decimal.Round(billed - returned, 3, MidpointRounding.ToEven);
    }

    private static readonly System.Globalization.CultureInfo PtBr = new("pt-BR");
}
