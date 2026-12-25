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
    /// <summary>Ajuste contábil cujo par entrega+contrato perdeu ou ganhou volume numa realocação (GAC-1226 parte B): não se recria.</summary>
    public const string DeliveryReallocatedReason = "Entrega realocada";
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

        var returnByThirdParty = invoice.InvoiceType.IsReturnDocument()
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
    /// R$ da linha da NF para a cobertura (GAC-1226, conferência real de 21/12/2026: "Fiscal = valor das NFs"): o total da
    /// linha da nota do SAP quando ela existe (<see cref="SalesInvoiceItem.SapLineTotal"/>), senão o do Siagro. Positivo.
    /// </summary>
    public static decimal LineAmount(SalesInvoiceItem item) => LineAmount(item.SapLineTotal, item.Quantity, item.UnitPrice);

    /// <inheritdoc cref="LineAmount(SalesInvoiceItem)"/>
    public static decimal LineAmount(decimal? sapLineTotal, decimal quantity, decimal unitPrice) =>
        sapLineTotal ?? decimal.Round(quantity * unitPrice, 2, MidpointRounding.ToEven);

    /// <summary>
    /// R$ do vínculo à mão na proporção do SALDO da linha (conferência real de 21/12/2026, P2): saldo R$ × kg ÷ saldo kg, em 2
    /// casas. Vinculando o saldo inteiro (kg a até 0,001 dele), o R$ é o saldo inteiro: o último vínculo leva o centavo que os
    /// parciais deixaram. Em módulo.
    /// </summary>
    public static decimal ProportionalAmount(decimal lineKg, decimal lineAmount, decimal linkedKg, decimal linkedAmount, decimal newKg)
    {
        var availableKg = Math.Abs(lineKg) - Math.Abs(linkedKg);
        var availableAmount = Math.Abs(lineAmount) - Math.Abs(linkedAmount);
        if (availableKg <= QuantityTolerance || Math.Abs(Math.Abs(newKg) - availableKg) <= QuantityTolerance)
            return availableAmount;
        return decimal.Round(availableAmount * Math.Abs(newKg) / availableKg, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Diferença aceita no R$ do vínculo à mão: 1 centavo. Os dois lados partem do mesmo saldo da linha (já no valor da nota do
    /// SAP, quando lido), então o único erro é o arredondamento para 2 casas; a tolerância do preço do SAP não se aplica aqui.
    /// </summary>
    public const decimal ProportionTolerance = 0.01m;

    /// <summary>Recusa o R$ fora da proporção do saldo da linha, dizendo o valor esperado. Chamar depois de <see cref="EnsureWithinLine"/>.</summary>
    public static void EnsureProportional(decimal lineKg, decimal lineAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount)
    {
        var expected = ProportionalAmount(lineKg, lineAmount, linkedKg, linkedAmount, newKg);
        if (Math.Abs(Math.Abs(newAmount) - expected) > ProportionTolerance)
            throw new DefaultException(
                $"O valor informado (R$ {Math.Abs(newAmount).ToString("N2", PtBr)}) não corresponde a " +
                $"{Math.Abs(newKg).ToString("#,##0.###", PtBr)} kg desta linha. Esperado: R$ {expected.ToString("N2", PtBr)}.");
    }

    /// <summary>
    /// Teto do rateio do documento de ajuste fiscal (GAC-1226 §5.2): kg (3 casas) e R$ da linha, em módulo e independentes.
    /// Linha só de valor não tem kg: (0, valor). <paramref name="kgFactor"/> nulo só vale para linha só de valor.
    /// </summary>
    public static (decimal Quantity, decimal Amount) AdjustmentCeiling(SalesInvoiceItem line, decimal? kgFactor)
    {
        var amount = Math.Abs(LineAmount(line));
        if (line.ValueOnly)
            return (0m, amount);
        var factor = kgFactor ?? throw new ArgumentException("A linha com quantidade precisa do fator de kg.", nameof(kgFactor));
        return (Math.Round(Math.Abs(line.Quantity) * factor, 3, MidpointRounding.ToEven), amount);
    }

    /// <summary>
    /// Recusa o rateio que passa do teto do documento de ajuste, kg (tolerância 0,001) e R$ (sem tolerância) separados. Os
    /// vínculos já gravados e os novos entram em módulo: o sinal do documento não muda a conta.
    /// </summary>
    public static void EnsureWithinAdjustment(decimal ceilingKg, decimal ceilingAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount)
    {
        var availableKg = Math.Abs(ceilingKg) - Math.Abs(linkedKg);
        var availableAmount = Math.Abs(ceilingAmount) - Math.Abs(linkedAmount);
        if (Math.Abs(newKg) - availableKg > QuantityTolerance || Math.Abs(newAmount) > availableAmount)
            throw new DefaultException(
                $"O rateio passa do saldo do documento. Disponível: {availableKg.ToString("N3", PtBr)} kg e R$ {availableAmount.ToString("N2", PtBr)}.");
    }

    /// <summary>
    /// Devolução do cliente (GAC-1226 parte B): devolução fiscal cuja NF foi emitida pelo cliente. Só em memória: a propriedade
    /// não é usada em consulta LINQ.
    /// </summary>
    public static bool IsCustomerReturn(SalesInvoice invoice) =>
        invoice.InvoiceType == SalesInvoiceType.FiscalReturn && invoice.TaxDocumentIssuedByThirdParty;

    /// <summary>
    /// A soma COM SINAL dos vínculos da linha da devolução do cliente cabe na NF: kg em [−teto − 0,001, +0,001] e R$ em
    /// [−teto, 0] (kg e R$ independentes; só o kg tem tolerância). O teto vem em módulo.
    /// </summary>
    public static bool IsWithinSignedAdjustment(decimal ceilingKg, decimal ceilingAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount)
    {
        var kg = linkedKg + newKg;
        var amount = linkedAmount + newAmount;
        return kg >= -Math.Abs(ceilingKg) - QuantityTolerance && kg <= QuantityTolerance
               && amount >= -Math.Abs(ceilingAmount) && amount <= 0m;
    }

    /// <summary>Recusa o rateio da devolução do cliente cuja soma com sinal sai de <see cref="IsWithinSignedAdjustment"/>.</summary>
    public static void EnsureWithinSignedAdjustment(decimal ceilingKg, decimal ceilingAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount)
    {
        if (IsWithinSignedAdjustment(ceilingKg, ceilingAmount, linkedKg, linkedAmount, newKg, newAmount))
            return;
        throw new DefaultException(
            $"O rateio da devolução do cliente precisa somar entre \u2212{Math.Abs(ceilingKg).ToString("N3", PtBr)} kg e zero " +
            $"e entre \u2212R$ {Math.Abs(ceilingAmount).ToString("N2", PtBr)} e zero. " +
            $"Com este rateio: {(linkedKg + newKg).ToString("N3", PtBr)} kg e R$ {(linkedAmount + newAmount).ToString("N2", PtBr)}.");
    }

    /// <summary>
    /// Exige os dois saldos: kg acima de 0,001 ou qualquer centavo a mais recusa. Devolução (negativa) compara em módulo.
    /// <paramref name="amountTolerance"/>: folga de R$ (padrão zero); só a revalidação do plano existente usa
    /// <see cref="ProportionTolerance"/>.
    /// </summary>
    public static void EnsureWithinLine(decimal lineKg, decimal lineAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount, decimal amountTolerance = 0m)
    {
        var availableKg = Math.Abs(lineKg) - Math.Abs(linkedKg);
        var availableAmount = Math.Abs(lineAmount) - Math.Abs(linkedAmount);
        if (Math.Abs(newKg) - availableKg > QuantityTolerance || Math.Abs(newAmount) - availableAmount > amountTolerance)
            throw new DefaultException(
                $"O vínculo passa do saldo da NF. Disponível: {availableKg.ToString("N3", PtBr)} kg e R$ {availableAmount.ToString("N2", PtBr)}.");
    }
}
