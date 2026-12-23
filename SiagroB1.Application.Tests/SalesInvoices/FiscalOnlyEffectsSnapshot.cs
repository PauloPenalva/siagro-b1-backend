using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Retrato dos efeitos físicos que o documento só fiscal (complemento, devolução fiscal) nunca pode causar (GAC-1226
/// parte A, spec 2026-12-21 §2): alocações e saldo do contrato, saldo/situação/movimentos/log da carga, romaneios e
/// devolvido/entrega da NF de origem. Comparado inteiro antes e depois de confirmar, transmitir, sincronizar ou cancelar.
/// </summary>
internal sealed record FiscalOnlyEffectsSnapshot(
    int Allocations, decimal AllocatedVolume, decimal AvailableVolume,
    decimal LoadInvoiced, decimal LoadAvailable, ShipmentLoadStatus LoadStatus, int LoadMovements, int LoadChangeLogs,
    string Transactions, decimal SaleReturned, decimal SaleItemReturned, InvoiceStatus? SaleStatus,
    SalesInvoiceDeliveryStatus SaleItemDelivery, decimal SaleItemDelivered)
{
    public static async Task<FiscalOnlyEffectsSnapshot> TakeAsync(AppDbContext ctx, Guid contractKey, Guid loadKey, Guid saleKey)
    {
        var contract = await ctx.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == contractKey);
        var load = await ctx.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == loadKey);
        var transactions = await ctx.StorageTransactions.AsNoTracking().OrderBy(t => t.Code).ToListAsync();
        var saleRow = await ctx.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == saleKey);
        var saleItem = saleRow.Items.Single();

        return new FiscalOnlyEffectsSnapshot(
            await ctx.SalesContractsAllocations.CountAsync(), contract.AllocatedVolume, contract.AvaiableVolume,
            load.InvoicedQuantity, load.AvailableQuantity, load.Status,
            await ctx.ShipmentLoadMovements.CountAsync(), await ctx.ShipmentLoadsChangeLogs.CountAsync(),
            string.Join(";", transactions.Select(t =>
                $"{t.Code}|{t.TransactionStatus}|{t.SalesInvoiceKey}|{t.ReturnInvoiceKey}|{t.InvoiceQty}|{t.IsInvoiced}")),
            saleRow.ReturnedQuantity, saleItem.ReturnedQuantity, saleRow.InvoiceStatus,
            saleItem.DeliveryStatus, saleItem.DeliveredQuantity);
    }
}
