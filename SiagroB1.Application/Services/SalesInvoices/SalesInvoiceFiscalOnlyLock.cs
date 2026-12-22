using Microsoft.EntityFrameworkCore.ChangeTracking;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// GAC-1226 parte A (spec 2026-12-21 §5.1): o complemento e a devolução fiscal nascem prontos — uma linha, tirada da NF
/// citada — e não têm efeito físico a desfazer. Linha e cabeçalho não se editam e a confirmação não se estorna: o
/// caminho é cancelar e emitir outro.
/// </summary>
public static class SalesInvoiceFiscalOnlyLock
{
    /// <summary>O POST cru do documento de saída não cria documento de ajuste fiscal.</summary>
    public const string CreateMessage = "Documento de ajuste fiscal é criado pela tela de ajustes fiscais.";

    public const string EditMessage = "Documento de ajuste fiscal não é editado: cancele e emita outro.";

    public const string ReverseConfirmationMessage =
        "Documento de ajuste fiscal não tem estorno de confirmação: cancele o documento.";

    public static void EnsureEditable(SalesInvoiceType? type)
    {
        if (type is { } t && t.IsFiscalOnly())
            throw new DefaultException(EditMessage);
    }

    /// <summary>
    /// Chamado DEPOIS do SetValues: nenhum documento vira complemento ou devolução fiscal pelo PATCH/PUT — o tipo novo
    /// deixaria a NF de carga Pendente sem efeito nenhum na carga e no contrato, calada. Volta ao tipo gravado.
    /// </summary>
    public static void RestoreType(EntityEntry<SalesInvoice> entry)
    {
        var storedType = (SalesInvoiceType)entry.OriginalValues[nameof(SalesInvoice.InvoiceType)]!;

        if (entry.Entity.InvoiceType.IsFiscalOnly() && entry.Entity.InvoiceType != storedType)
            entry.Property(nameof(SalesInvoice.InvoiceType)).CurrentValue = storedType;
    }
}
