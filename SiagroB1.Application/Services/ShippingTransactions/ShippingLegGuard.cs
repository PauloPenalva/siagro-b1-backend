using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShippingTransactions;

/// <summary>
/// GAC-1237: as pernas de uma Expedição de Grãos (compra 8 + saída 7, ligadas por
/// SHIPPING_TRANSACTIONS) só se desfazem JUNTAS, pelo <see cref="ShippingTransactionsReverseService"/>.
/// O Cancelar/Estornar avulso de Romaneios mexe em UMA perna: a saída passava (origem
/// StorageTransaction, sem carga, sem alocação) e a compra ficava confirmada e alocada, sem saída —
/// a alocação dela não se remove pela tela e o estorno avulso recusa romaneio alocado.
/// </summary>
public static class ShippingLegGuard
{
    public static async Task EnsureNotShippingLegAsync(AppDbContext ctx, StorageTransaction doc, string verb)
    {
        var salesCode = await (
                from s in ctx.ShippingTransactions.AsNoTracking()
                // Só o PAR: Expedição sem perna de compra (transferência de titularidade, reembarque
                // de devolução — GAC-1214) tem uma perna só, e cancelá-la avulsa não deixa resto.
                where s.PurchaseStorageTransactionKey != null
                      && (s.SalesStorageTransactionKey == doc.Key || s.PurchaseStorageTransactionKey == doc.Key)
                join t in ctx.StorageTransactions.AsNoTracking() on s.SalesStorageTransactionKey equals t.Key
                select t.Code)
            .FirstOrDefaultAsync();

        if (salesCode == null)
            return;

        throw new ApplicationException(
            $"O romaneio {doc.Code} faz parte de uma Expedição de Grãos e não pode ser {verb} sozinho. " +
            $"Use Estornar Embarque no romaneio de saída {salesCode}, na tela Romaneios de Embarque: " +
            "ele desfaz a compra e a saída juntas e devolve o saldo ao contrato e à liberação.");
    }
}
