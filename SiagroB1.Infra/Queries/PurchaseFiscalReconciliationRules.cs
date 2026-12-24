using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.Queries;

/// <summary>
/// Regras puras da Conciliação Fiscal de Compras (spec 2026-10-13 §4). Moram no Infra porque a tela (Web, via
/// Application) e o relatório (Reports, que não referencia a Application) precisam das mesmas.
/// </summary>
public static class PurchaseFiscalReconciliationRules
{
    /// <summary>Unidade física do romaneio — a do vínculo. Ver <see cref="ItemComplement.CommercialFactor"/>.</summary>
    public const string BaseUnit = "KG";

    public static readonly StorageTransactionType[] LinkableTypes =
    [
        StorageTransactionType.Purchase,
        StorageTransactionType.PurchaseReturn,
        StorageTransactionType.PurchaseQtyComplement,
        StorageTransactionType.PurchaseDischargeLoss,
        StorageTransactionType.PurchaseDischargeGain,
    ];

    public static bool IsLinkable(StorageTransactionType type) => LinkableTypes.Contains(type);

    /// <summary>
    /// NF de devolução cobre o que SAI do contrato (9, 16); a normal, o que ENTRA (8, 10, 17). O complemento de valor
    /// (D11) não tem quantidade: não casa com romaneio nenhum.
    /// </summary>
    public static bool SenseMatches(PurchaseInvoiceType invoiceType, StorageTransactionType type) => invoiceType switch
    {
        PurchaseInvoiceType.Return => type is StorageTransactionType.PurchaseReturn or StorageTransactionType.PurchaseDischargeLoss,
        PurchaseInvoiceType.Normal => type is StorageTransactionType.Purchase or StorageTransactionType.PurchaseQtyComplement
            or StorageTransactionType.PurchaseDischargeGain,
        _ => false,
    };

    /// <summary>Dono do documento: CPF inteiro (11) ou raiz do CNPJ (8 primeiros de 14). Outra coisa: null.</summary>
    public static string? OwnerRoot(string? taxId)
    {
        var digits = new string((taxId ?? "").Where(char.IsDigit).ToArray());
        return digits.Length switch
        {
            14 => digits[..8],
            11 => digits,
            _ => null,
        };
    }

    /// <summary>Produtor com 2+ inscrições = 2+ parceiros com o mesmo CPF/raiz de CNPJ (D6).</summary>
    public static bool SameOwner(string? a, string? b)
    {
        var root = OwnerRoot(a);
        return root != null && root == OwnerRoot(b);
    }

    /// <summary>
    /// KG por unidade da linha da NF. KG (ou vazio) = 1; a UM comercial do produto = o fator dela; qualquer outra
    /// coisa = null (o vínculo é recusado e a linha aparece sem Disponível).
    /// </summary>
    public static decimal? KgFactor(string? lineUnit, ItemComplement? complement)
    {
        if (string.IsNullOrWhiteSpace(lineUnit) || string.Equals(lineUnit.Trim(), BaseUnit, StringComparison.OrdinalIgnoreCase))
            return 1m;

        if (complement is { CommercialFactor: > 0 } &&
            string.Equals(lineUnit.Trim(), complement.CommercialUnitOfMeasureCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            return complement.CommercialFactor;

        return null;
    }

    /// <summary>Estorno de troca de fornecedor/armazém: devolução de compra gerada pela troca. Não recebe nota fiscal.</summary>
    public static bool IsChangeReturn(StorageTransaction tx) =>
        tx.TransactionType == StorageTransactionType.PurchaseReturn && tx.PurchaseTransactionChangeKey != null;

    /// <summary>Recusas do documento que nunca se concilia: cancelado e complementos de valor e de ICMS. Textos e ordem da conciliação.</summary>
    public static void EnsureDocumentLinkable(InvoiceStatus status, PurchaseInvoiceType invoiceType, string taxDocument)
    {
        if (status == InvoiceStatus.Cancelled)
            throw new DefaultException($"O documento de entrada {taxDocument} está cancelado e não pode ser conciliado.");

        if (invoiceType == PurchaseInvoiceType.ValueComplement)
            throw new DefaultException(
                $"O documento {taxDocument} é complemento de valor: não se concilia com romaneio; o título nasce na confirmação.");

        if (invoiceType == PurchaseInvoiceType.IcmsComplement)
            throw new DefaultException(
                $"O documento {taxDocument} é complemento de ICMS: não se concilia com romaneio.");
    }

    /// <summary>Nota de custódia de armazenagem não é NF de venda do fornecedor: não se concilia.</summary>
    public static void EnsureNotCustodyNote(bool isCustodyNote, string taxDocument)
    {
        if (isCustodyNote)
            throw new DefaultException($"A NF {taxDocument} é nota de custódia de armazenagem, não NF de venda do fornecedor.");
    }

    /// <summary>
    /// Recusas do romaneio frente à NF, na ordem da conciliação: tipo, cancelado, estorno de troca, sentido e produto.
    /// Não consulta banco; a alocação no contrato fica com quem chama.
    /// </summary>
    public static void EnsureTransactionLinkable(StorageTransaction tx, PurchaseInvoiceType invoiceType, string taxDocument, string? itemCode)
    {
        if (!IsLinkable(tx.TransactionType))
            throw new DefaultException(
                $"O romaneio {tx.Code} não é romaneio de compra (Compra, Dev.Compra, Compl.Qtd., Quebra ou Sobra Descarga).");

        if (tx.TransactionStatus == StorageTransactionsStatus.Cancelled)
            throw new DefaultException($"O romaneio {tx.Code} está cancelado.");

        if (IsChangeReturn(tx))
            throw new DefaultException("Estorno de troca de fornecedor/armazém não recebe nota fiscal.");

        if (!SenseMatches(invoiceType, tx.TransactionType))
            throw new DefaultException(
                "NF de devolução só se vincula a Dev.Compra ou Quebra Descarga; NF normal, a Compra, Compl.Qtd. ou Sobra Descarga " +
                $"(NF {taxDocument} × romaneio {tx.Code}).");

        if (!string.Equals(itemCode, tx.ItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O produto da NF {taxDocument} ({itemCode}) difere do produto do romaneio {tx.Code} ({tx.ItemCode}).");
    }

    public static FiscalReconciliationStatus Status(decimal physical, decimal fiscal, bool hasLinks, bool confirmed)
    {
        if (!hasLinks)
            return FiscalReconciliationStatus.WithoutInvoice;

        return fiscal == physical || confirmed
            ? FiscalReconciliationStatus.Reconciled
            : FiscalReconciliationStatus.Partial;
    }

    /// <summary>Mesmos rótulos de <c>formatter.formatStorageTransactionType</c> no frontend.</summary>
    public static string TypeName(StorageTransactionType type) => type switch
    {
        StorageTransactionType.Purchase => "Compra",
        StorageTransactionType.PurchaseReturn => "Dev.Compra",
        StorageTransactionType.PurchaseQtyComplement => "Compl.Qtd.",
        StorageTransactionType.PurchaseDischargeLoss => "Quebra Descarga",
        StorageTransactionType.PurchaseDischargeGain => "Sobra Descarga",
        _ => type.ToString(),
    };

    public static string StatusName(FiscalReconciliationStatus status) => status switch
    {
        FiscalReconciliationStatus.WithoutInvoice => "Sem NF",
        FiscalReconciliationStatus.Partial => "Parcial",
        _ => "Conciliado",
    };

    /// <summary>"número-série" da NF; sem número fiscal, o número interno do documento.</summary>
    public static string TaxDocument(string? taxNumber, string? series, string? internalNumber)
    {
        if (string.IsNullOrWhiteSpace(taxNumber))
            return internalNumber?.Trim() ?? "";

        return string.IsNullOrWhiteSpace(series) ? taxNumber.Trim() : $"{taxNumber.Trim()}-{series.Trim()}";
    }
}
