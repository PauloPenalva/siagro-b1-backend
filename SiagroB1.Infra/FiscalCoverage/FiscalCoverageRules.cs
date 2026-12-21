using System.Globalization;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>Situação da NF para fins de cobertura fiscal (GAC-1226).</summary>
public enum CoverageDocumentState { None, Pending, Active, Dead }

/// <summary>Regras puras da cobertura fiscal: sem acesso a banco, usadas pela sincronização, vínculos manuais e leituras.</summary>
public static class FiscalCoverageRules
{
    public const decimal QuantityTolerance = 0.001m;
    public const string CancelledReason = "NF cancelada";
    public const string ConfirmationReversedReason = "Confirmação estornada";
    public const string WithoutTaxDocumentReason = "Documento sem NF";
    public const string KeyChangedReason = "Chave da NF alterada";
    public const string DeliveryCancelledReason = "Entrega cancelada";
    public const string SapAmountReason = "Valor ajustado ao da nota do SAP";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Estado em que os vínculos vigentes do documento são estornados.</summary>
    public static bool ReversesLinks((CoverageDocumentState State, string? Reason) state) =>
        state.State == CoverageDocumentState.Dead || (state.State == CoverageDocumentState.None && state.Reason != null);

    /// <summary>Produto sem conversão para kg: recusa na confirmação e aviso na leitura (Real, Fiscal e Saldo).</summary>
    public static string MissingKgFactorMessage(string itemCode, string unit) =>
        $"O produto {itemCode} não tem conversão de {unit} para kg. Cadastre o fator no complemento do produto.";

    public static string MovedReason(string fromCode, string toCode) =>
        $"Entrega movida do contrato {fromCode} para o {toCode}";

    /// <summary>
    /// None = não gera vínculo. Reason quando Dead e quando o documento virou "Outros / Sem NF" depois do início da
    /// cobertura (o "Sem NF" se liga também no documento já confirmado): None com motivo estorna os vínculos vigentes.
    /// </summary>
    public static (CoverageDocumentState State, string? Reason) StateOf(SalesInvoice invoice, DateTime startDate)
    {
        if ((invoice.InvoiceDate ?? DateTime.MinValue).Date < startDate)
            return (CoverageDocumentState.None, null);

        if (invoice.TaxDocumentKind == TaxDocumentKind.Other || invoice.WithoutTaxDocument)
            return (CoverageDocumentState.None, WithoutTaxDocumentReason);

        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled
            || invoice.NfeStatus == NfeStatus.Cancelled
            || invoice.SapNoteCancelledAt != null)
            return (CoverageDocumentState.Dead, CancelledReason);

        if (invoice.InvoiceStatus is null or InvoiceStatus.Pending)
            return (CoverageDocumentState.Dead, ConfirmationReversedReason);

        var returnByThirdParty = invoice.InvoiceType == SalesInvoiceType.Return
            && invoice.TaxDocumentIssuedByThirdParty
            && !string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber);

        if (invoice.NfeStatus == NfeStatus.Authorized || invoice.FiscalKeyVerifiedAt != null || returnByThirdParty)
            return (CoverageDocumentState.Active, null);

        return (CoverageDocumentState.Pending, null);
    }

    /// <summary>Reparte kg (3 casas) e R$ (2 casas) pelos pesos; o resto do arredondamento vai para a maior parte (a última em empate).</summary>
    public static IReadOnlyList<(TKey Key, decimal Quantity, decimal Amount)> Split<TKey>(
        decimal quantity, decimal amount, IReadOnlyList<(TKey Key, decimal Weight)> weights)
    {
        if (weights.Count == 0)
            throw new ArgumentException("É preciso ao menos uma parte.", nameof(weights));
        var total = weights.Sum(w => w.Weight);
        if (total == 0)
            throw new ArgumentException("A soma dos pesos não pode ser zero.", nameof(weights));

        var qty = new decimal[weights.Count];
        var amt = new decimal[weights.Count];
        var largest = 0;
        for (var i = 0; i < weights.Count; i++)
        {
            qty[i] = Math.Round(quantity * weights[i].Weight / total, 3, MidpointRounding.ToEven);
            amt[i] = Math.Round(amount * weights[i].Weight / total, 2, MidpointRounding.ToEven);
            if (weights[i].Weight >= weights[largest].Weight) largest = i;
        }
        qty[largest] += Math.Round(quantity, 3, MidpointRounding.ToEven) - qty.Sum();
        amt[largest] += Math.Round(amount, 2, MidpointRounding.ToEven) - amt.Sum();

        return weights.Select((w, i) => (w.Key, qty[i], amt[i])).ToList();
    }

    /// <summary>
    /// Diferença aceita entre o R$ do Siagro e o da nota do SAP/TaxPlus: 1 centavo + 1 milionésimo por unidade, o erro máximo
    /// do preço gravado com 6 casas (40.000 kg × 1,98333333 = 79.333,33 no Siagro e 79.333,32 no SAP). Usada no casamento da
    /// linha do SAP e na conferência do valor da nota no "Conferir chave" (soma das quantidades do documento).
    /// </summary>
    public static decimal SapAmountTolerance(decimal quantity) => 0.01m + Math.Abs(quantity) * 0.000001m;

    /// <summary>
    /// R$ da linha da NF para a cobertura (GAC-1226, conferência real de 21/12/2026: "Fiscal = valor das NFs"): o total da
    /// linha da nota do SAP quando ela existe (<see cref="SalesInvoiceItem.SapLineTotal"/>), senão o do Siagro. Positivo.
    /// </summary>
    public static decimal LineAmount(SalesInvoiceItem item) => LineAmount(item.SapLineTotal, item.Quantity, item.UnitPrice);

    /// <inheritdoc cref="LineAmount(SalesInvoiceItem)"/>
    public static decimal LineAmount(decimal? sapLineTotal, decimal quantity, decimal unitPrice) =>
        sapLineTotal ?? decimal.Round(quantity * unitPrice, 2, MidpointRounding.ToEven);

    /// <summary>Exige os dois saldos: kg acima de 0,001 ou qualquer centavo a mais recusa. Devolução (negativa) compara em módulo.</summary>
    public static void EnsureWithinLine(decimal lineKg, decimal lineAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount)
    {
        var availableKg = Math.Abs(lineKg) - Math.Abs(linkedKg);
        var availableAmount = Math.Abs(lineAmount) - Math.Abs(linkedAmount);
        if (Math.Abs(newKg) - availableKg > QuantityTolerance || Math.Abs(newAmount) > availableAmount)
            throw new DefaultException(
                $"O vínculo passa do saldo da NF. Disponível: {availableKg.ToString("N3", PtBr)} kg e R$ {availableAmount.ToString("N2", PtBr)}.");
    }
}
