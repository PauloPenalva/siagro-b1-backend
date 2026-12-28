using Microsoft.EntityFrameworkCore.ChangeTracking;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Trava dos campos de encerramento da entrega futura (GAC-1226 parte B): só a ação de encerrar os grava, nunca o corpo
/// do POST ou do PATCH/PUT. Fora da <see cref="PurchaseInvoiceSapLock"/> porque o estorno da nota no SAP não os limpa.
/// </summary>
public static class PurchaseInvoiceFutureDeliveryLock
{
    private static readonly string[] HeaderFields =
    [
        nameof(PurchaseInvoice.FutureDeliveryClosedAt), nameof(PurchaseInvoice.FutureDeliveryClosedBy),
        nameof(PurchaseInvoice.FutureDeliveryClosedReason),
    ];

    /// <summary>Criação: o documento nunca nasce encerrado, venha o que vier no corpo.</summary>
    public static void ResetClosingFields(PurchaseInvoice invoice)
    {
        invoice.FutureDeliveryClosedAt = null;
        invoice.FutureDeliveryClosedBy = null;
        invoice.FutureDeliveryClosedReason = null;
    }

    /// <summary>PATCH/PUT: o encerramento volta ao gravado.</summary>
    public static void RestoreClosingFields(EntityEntry<PurchaseInvoice> entry) => NfeLockRules.Restore(entry, HeaderFields);

    /// <summary>PATCH/PUT onde a entrega futura não existe (STANDALONE, cobertura desligada): o papel volta ao gravado.</summary>
    public static void RestoreRole(EntityEntry<PurchaseInvoice> entry) =>
        NfeLockRules.Restore(entry, [nameof(PurchaseInvoice.FutureDeliveryRole)]);
}
