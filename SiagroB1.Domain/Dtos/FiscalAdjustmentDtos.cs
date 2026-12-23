using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Rateio de um documento de ajuste fiscal (complemento ou devolução fiscal) numa entrega e contrato (GAC-1226 §5.2).
/// Kg e R$ informados positivos e independentes; o sinal do documento é aplicado na gravação. Na devolução do cliente
/// (NF emitida pelo cliente) chegam com o efeito no Fiscal (negativo reduz, positivo aumenta) e são gravados como vieram.
/// </summary>
public sealed record FiscalAdjustmentAllocation(Guid DeliveryItemKey, Guid SalesContractKey, decimal Quantity, decimal Amount);

/// <summary>
/// Pedido de emissão de um documento de ajuste fiscal (GAC-1226 §5.1): complemento ou devolução fiscal própria, citando uma
/// NF de venda e uma linha dela. <see cref="Quantity"/> na unidade da linha da NF citada (zero no complemento = só de
/// valor); <see cref="Amount"/> só vale no complemento (a devolução usa o preço da NF). <see cref="Allocations"/> é o
/// rateio em kg e R$ sobre entregas, gravado na mesma transação; vazio = ratear depois.
/// </summary>
public sealed record FiscalAdjustmentCreateRequest(
    SalesInvoiceType Type, Guid OriginInvoiceKey, Guid? OriginItemKey, int? UsageCode,
    decimal Quantity, decimal Amount, int? PaymentConditionCode, string? TaxPayerComments,
    Guid? ShipmentLoadKey, IReadOnlyList<FiscalAdjustmentAllocation> Allocations);

/// <summary>
/// Pedido de registro da devolução do cliente (GAC-1226 parte B, spec §5.1): a NF que o CLIENTE emitiu (chave, número, série,
/// data de emissão), com NF nossa citada opcional. Com ela, produto, unidade e utilização vêm da linha citada
/// (<see cref="ItemCode"/> e <see cref="UsageCode"/> são ignorados); sem ela, o operador escolhe os dois e a quantidade é em
/// KG. <see cref="Amount"/> é o valor da NF do cliente. <see cref="Allocations"/> chegam com o efeito no Fiscal (negativo
/// reduz) e são gravados como vieram; vazio = ratear depois.
/// </summary>
public sealed record CustomerReturnCreateRequest(
    string CardCode, string BranchCode, string AccessKey, string Number, string Series, DateTime IssueDate,
    Guid? OriginInvoiceKey, Guid? OriginItemKey, string? ItemCode, int? UsageCode,
    decimal Quantity, decimal Amount, string? TaxPayerComments, IReadOnlyList<FiscalAdjustmentAllocation> Allocations);

/// <summary>
/// Linha da lista "Ajustes fiscais de venda" (GAC-1226 §9). Tipo e situações em texto (nome do enum). Kg e R$ em módulo, do
/// documento (teto do rateio); o saldo a ratear é o mesmo do <c>LineBalances</c> do resumo do documento (0 se cancelado).
/// </summary>
public class FiscalAdjustmentRowDto
{
    public Guid Key { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;

    /// <summary>"Complement" ou "FiscalReturn".</summary>
    public string Type { get; set; } = string.Empty;
    public string InvoiceStatus { get; set; } = string.Empty;
    public string NfeStatus { get; set; } = string.Empty;
    public string TaxDocumentNumber { get; set; } = string.Empty;
    public DateTime? InvoiceDate { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string CardName { get; set; } = string.Empty;
    public string OriginInvoiceNumber { get; set; } = string.Empty;
    public string OriginTaxDocumentNumber { get; set; } = string.Empty;
    public string LoadCode { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    public decimal RemainingQuantity { get; set; }
    public decimal RemainingAmount { get; set; }

    /// <summary>Documento só de valor (linha sem kg): o rateio não tem kg.</summary>
    public bool ValueOnly { get; set; }

    /// <summary>Devolução do cliente: devolução fiscal com NF emitida pelo cliente (GAC-1226 parte B).</summary>
    public bool IssuedByCustomer { get; set; }
}

/// <summary>
/// Pedido de ajuste contábil (GAC-1226 parte B, §5.3): fecha sem NF a divergência definitiva (entrega <c>Closed</c> com
/// Real ≠ Fiscal) de uma entrega num contrato. Kg e R$ gravados como vieram, na convenção do Saldo (Real − Fiscal − ajuste):
/// para zerar saldo −500 kg / −R$ 450,00 informa-se −500 / −450,00.
/// </summary>
public sealed record FiscalAccountingAdjustmentRequest(Guid DeliveryItemKey, Guid SalesContractKey,
    decimal Quantity, decimal Amount, string? Reason, string? AccountingReference);
