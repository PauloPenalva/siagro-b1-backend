using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Rateio de um documento de ajuste fiscal (complemento ou devolução fiscal) numa entrega e contrato (GAC-1226 §5.2).
/// Kg e R$ informados positivos e independentes; o sinal do documento é aplicado na gravação.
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
