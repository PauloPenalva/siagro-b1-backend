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
    public static async Task<IReadOnlyDictionary<Guid, decimal>> CalculateAsync(AppDbContext context, Guid loadKey)
    {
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
                        && noteKeys.Contains(i.SalesInvoiceOriginKey))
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
}
