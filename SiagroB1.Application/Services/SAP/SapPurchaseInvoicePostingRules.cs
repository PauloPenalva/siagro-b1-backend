using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// O que torna a nota de entrada de terceiro lançável no SAP (GAC-1226 fatia 3, spec §6.2 passo 1 e §7). Função pura:
/// recebe do chamador o CNPJ/CPF do fornecedor e a unidade de estoque dos itens no SAP
/// (<see cref="SapPurchaseInvoiceReader.InventoryUomsAsync"/>), e recusa antes de qualquer gravação no SAP.
/// </summary>
public static class SapPurchaseInvoicePostingRules
{
    public const string MissingTaxDocumentMessage = "Informe o número, a série e a chave de acesso da nota do fornecedor.";
    public const string FutureIssueDateMessage = "A data de emissão ({0:dd/MM/yyyy}) é posterior a hoje.";
    public const string IncompleteLineMessage = "Linha {0}: informe produto, quantidade, preço e natureza de operação.";

    public const string LineChargesMessage =
        "Este documento tem frete, seguro, desconto ou outras despesas na linha: lance esta nota no SAP.";

    public const string UnknownItemMessage = "Linha {0}: o produto {1} não existe no SAP.";

    public const string UnitMismatchMessage =
        "Linha {0} ({1}): a unidade {2} é diferente da unidade de estoque do item no SAP ({3}). Ajuste a quantidade e o preço para {3}.";

    public const string MotherNotPostedMessage = "Lance a NF mãe no SAP antes da remessa.";

    /// <summary>Como a unidade em branco aparece na mensagem (da linha ou do cadastro do SAP).</summary>
    private const string BlankUnit = "não cadastrada";

    /// <summary>
    /// Ordem: nota (número/série/chave, pela <see cref="SupplierNfeKeyGuard"/>) → data → linhas → encargos → unidade.
    /// Cada etapa olha todas as linhas antes da seguinte; "Linha N" é a posição em <paramref name="orderedLines"/>
    /// (1, 2, 3…), a mesma ordem do esboço.
    /// </summary>
    /// <param name="inventoryUoms">ItemCode → unidade de estoque no SAP (<c>OITM.InvntryUom</c>); item ausente não existe no SAP.</param>
    /// <remarks>A guarda da chave normaliza <c>ChaveNFe</c> (sem espaços) no próprio documento, como já faz ao salvar.</remarks>
    public static void Ensure(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        string? supplierTaxId, IReadOnlyDictionary<string, string?> inventoryUoms, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) || string.IsNullOrWhiteSpace(invoice.TaxDocumentSeries)
            || string.IsNullOrWhiteSpace(invoice.ChaveNFe))
            throw new DefaultException(MissingTaxDocumentMessage);

        SupplierNfeKeyGuard.Ensure(invoice, supplierTaxId);

        if (invoice.IssueDate is { } issueDate && DateOnly.FromDateTime(issueDate) > today)
            throw new DefaultException(string.Format(FutureIssueDateMessage, issueDate));

        EnsureLines(orderedLines, inventoryUoms);
    }

    /// <summary>A remessa cita a nota da NF mãe (entrega futura, GAC-1226 parte B): sem ela no SAP não há o que citar.</summary>
    /// <param name="role">Papel do documento, <see cref="PurchaseFutureDeliveryRole.None"/> com a entrega futura desligada.</param>
    public static void EnsureFutureDelivery(PurchaseFutureDeliveryRole role, int? motherDocEntry)
    {
        if (role == PurchaseFutureDeliveryRole.Remittance && motherDocEntry is null)
            throw new DefaultException(MotherNotPostedMessage);
    }

    /// <summary>
    /// As recusas das linhas, nesta ordem: linha incompleta → encargos → unidade de estoque. Também a contra-nota do
    /// produtor (fatia 4), que não passa pelas regras da nota do fornecedor.
    /// </summary>
    /// <param name="inventoryUoms">ItemCode → unidade de estoque no SAP (<c>OITM.InvntryUom</c>); item ausente não existe no SAP.</param>
    public static void EnsureLines(IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        IReadOnlyDictionary<string, string?> inventoryUoms)
    {
        for (var i = 0; i < orderedLines.Count; i++)
        {
            var line = orderedLines[i];
            if (string.IsNullOrWhiteSpace(line.ItemCode) || line.Quantity <= 0 || line.UnitPrice <= 0 || line.UsageCode is null)
                throw new DefaultException(string.Format(IncompleteLineMessage, i + 1));
        }

        // O esboço não leva esses campos: o total do SAP não bateria (spec §7, fora desta fatia).
        if (orderedLines.Any(l => l.FreightValue != 0 || l.InsuranceValue != 0 || l.DiscountValue != 0 || l.OtherExpensesValue != 0))
            throw new DefaultException(LineChargesMessage);

        // A conferência de total não pega nota em TON ou SC lançada contra item em KG: 100 TON × R$ 1.250 = 100.000 KG × R$ 1,25.
        for (var i = 0; i < orderedLines.Count; i++)
        {
            var line = orderedLines[i];
            var itemCode = line.ItemCode!.Trim();
            if (!inventoryUoms.TryGetValue(itemCode, out var sapUom))
                throw new DefaultException(string.Format(UnknownItemMessage, i + 1, itemCode));

            var lineUom = Normalized(line.UnitOfMeasureCode);
            var stockUom = Normalized(sapUom);
            if (stockUom.Length == 0 || !string.Equals(lineUom, stockUom, StringComparison.OrdinalIgnoreCase))
                throw new DefaultException(string.Format(UnitMismatchMessage, i + 1, itemCode,
                    Shown(lineUom), Shown(stockUom)));
        }
    }

    private static string Normalized(string? unit) => unit?.Trim() ?? string.Empty;

    private static string Shown(string unit) => unit.Length == 0 ? BlankUnit : unit;
}
