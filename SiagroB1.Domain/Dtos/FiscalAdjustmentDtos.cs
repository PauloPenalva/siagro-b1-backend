namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Rateio de um documento de ajuste fiscal (complemento ou devolução fiscal) numa entrega e contrato (GAC-1226 §5.2).
/// Kg e R$ informados positivos e independentes; o sinal do documento é aplicado na gravação.
/// </summary>
public sealed record FiscalAdjustmentAllocation(Guid DeliveryItemKey, Guid SalesContractKey, decimal Quantity, decimal Amount);
