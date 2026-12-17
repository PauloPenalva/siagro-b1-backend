using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// "Expedido por NF" (GAC-1226 §6): o romaneio não aponta NF, então o expedido da carga é repartido entre as NFs normais
/// vivas. Serve à recusa e à conferência da carga com NF antecipada (§7.4, §7.5), para que nada devolva ou desconte
/// grão que nunca saiu.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Base de cada NF = quantidade − devoluções CONFIRMADAS dela (a NF devolvida inteira e refaturada não leva
/// nada).</item>
/// <item>Fundo = <c>TotalQuantity</c> − devolvido ao armazém − transbordado − quebra de trajeto.</item>
/// <item>Fundo ≥ soma das bases: cada NF leva a própria base. Senão, o fundo é repartido na proporção das bases, com o
/// resto do arredondamento na maior (<see cref="FiscalCoverageRules.Split{TKey}"/>).</item>
/// </list>
/// Só leitura e sem gravar: lido ANTES de gravar a devolução, como a recusa precisa.
/// </remarks>
public static class ShipmentLoadShippedShare
{
    private const decimal Tolerance = 0.001m;

    /// <summary>Expedido que cabe a cada NF normal viva da carga, por chave do documento. Vazio sem romaneio.</summary>
    /// <param name="ignoredReturnKeys">
    /// Devoluções que ainda não contam na base: as da própria recusa, quando ela conclui depois de confirmá-las (recusa
    /// em dois tempos). Assim a conclusão lê o mesmo expedido que a recusa leria antes de gravar a devolução.
    /// </param>
    public static async Task<IReadOnlyDictionary<Guid, decimal>> CalculateAsync(
        AppDbContext context, Guid loadKey, IReadOnlyCollection<Guid>? ignoredReturnKeys = null)
    {
        var ignored = ignoredReturnKeys?.ToList() ?? [];

        var totalQuantity = await context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == loadKey)
            .Select(l => l.TotalQuantity)
            .FirstOrDefaultAsync();

        if (totalQuantity <= Tolerance)
            return new Dictionary<Guid, decimal>();

        var notes = await ShipmentLoadsRecalculateInvoicedService.LiveNormalInvoices(context, loadKey)
            .Select(i => new { i.Key, Quantity = i.Items.Sum(item => item.Quantity) })
            .ToListAsync();

        if (notes.Count == 0)
            return new Dictionary<Guid, decimal>();

        var noteKeys = notes.Select(n => (Guid?)n.Key).ToList();
        var returned = await context.SalesInvoices
            .Where(i => i.InvoiceType == SalesInvoiceType.Return
                        && i.InvoiceStatus == InvoiceStatus.Confirmed
                        && noteKeys.Contains(i.SalesInvoiceOriginKey)
                        && !ignored.Contains(i.Key))
            .Select(i => new { Origin = i.SalesInvoiceOriginKey!.Value, Quantity = i.Items.Sum(item => item.Quantity) })
            .ToListAsync();

        var bases = notes
            .Select(n => (n.Key, Base: Math.Max(decimal.Zero,
                n.Quantity - returned.Where(r => r.Origin == n.Key).Sum(r => r.Quantity))))
            .ToList();

        var fund = totalQuantity
                   - await ShipmentLoadsRecalculateReturnedService.CalculateReturnedToWarehouseAsync(context, loadKey)
                   - await ShipmentLoadsRecalculateTransshippedService.CalculateTransshippedAsync(context, loadKey)
                   - await ShipmentLoadsRecalculateTransitLossService.CalculateTransitLossAsync(context, loadKey);
        fund = Math.Max(decimal.Zero, decimal.Round(fund, 3, MidpointRounding.ToEven));

        var sum = bases.Sum(b => b.Base);

        if (sum <= fund)
            return bases.ToDictionary(b => b.Key, b => b.Base);

        return FiscalCoverageRules.Split(fund, decimal.Zero, bases.Select(b => (b.Key, b.Base)).ToList())
            .ToDictionary(p => p.Key, p => p.Quantity);
    }

    /// <summary>
    /// Base da quebra lançada na compra (§7.5) para uma linha de NF conferida: na carga com NF antecipada viva,
    /// <c>min(<paramref name="lineQuantity"/>, expedido da linha)</c>, com o expedido da NF repartido entre as linhas dela
    /// pelo que resta em cada uma (quantidade − devoluções CONFIRMADAS da linha). Nas outras cargas (ou documento fora
    /// delas), <paramref name="lineQuantity"/> como veio.
    /// </summary>
    /// <remarks>
    /// O expedido da NF já é líquido das devoluções, e a recusa as tira das linhas em ordem (uma linha pode ficar sem
    /// nada). Repartir pela quantidade cheia deixaria parte do que está no caminhão sem linha, e o fornecedor seria
    /// debitado numa linha e creditado na outra sem quebra nenhuma.
    /// </remarks>
    /// <param name="lineQuantity">Quantidade da linha menos o devolvido antes da conferência.</param>
    public static async Task<decimal> PurchaseLossBaseAsync(
        AppDbContext context, Guid invoiceKey, Guid itemKey, decimal lineQuantity)
    {
        var loadKey = await context.SalesInvoices.AsNoTracking()
            .Where(i => i.Key == invoiceKey && i.InvoiceType == SalesInvoiceType.Normal)
            .Select(i => i.ShipmentLoadKey)
            .FirstOrDefaultAsync();

        if (loadKey is null || !await ShipmentLoadAdvanceBilling.HasLiveAsync(context, loadKey.Value))
            return lineQuantity;

        var shares = await CalculateAsync(context, loadKey.Value);
        if (!shares.TryGetValue(invoiceKey, out var noteShare))
            return lineQuantity;

        var lines = await context.SalesInvoicesItems.AsNoTracking()
            .Where(x => x.SalesInvoiceKey == invoiceKey && x.Key != null)
            .Select(x => new { Key = x.Key!.Value, x.Quantity })
            .ToListAsync();

        var lineKeys = lines.Select(l => (Guid?)l.Key).ToList();
        var returned = (await context.SalesInvoicesItems.AsNoTracking()
                .Where(x => lineKeys.Contains(x.SalesInvoiceItemOriginKey)
                            && x.SalesInvoice!.InvoiceType == SalesInvoiceType.Return
                            && x.SalesInvoice.InvoiceStatus == InvoiceStatus.Confirmed)
                .Select(x => new { Origin = x.SalesInvoiceItemOriginKey!.Value, x.Quantity })
                .ToListAsync())
            .GroupBy(r => r.Origin)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));

        var weights = lines
            .Select(l => (l.Key, Weight: Math.Max(decimal.Zero, l.Quantity - returned.GetValueOrDefault(l.Key))))
            .ToList();

        if (weights.Sum(w => w.Weight) <= decimal.Zero || weights.All(w => w.Key != itemKey))
            return lineQuantity;

        var lineShare = FiscalCoverageRules.Split(noteShare, decimal.Zero, weights)
            .Single(p => p.Key == itemKey).Quantity;

        return Math.Min(lineQuantity, lineShare);
    }
}
