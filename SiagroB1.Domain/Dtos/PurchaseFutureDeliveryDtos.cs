using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>Situação da NF mãe de entrega futura pelas remessas dela (GAC-1226 parte B, spec §8). Calculada, nunca gravada.</summary>
public enum PurchaseFutureDeliverySituation
{
    /// <summary>Nada remetido e ainda pode chegar remessa.</summary>
    NoRemittance = 0,
    /// <summary>Falta remeter e ainda pode chegar remessa.</summary>
    InProgress = 1,
    /// <summary>Kg e R$ fechados em todas as linhas.</summary>
    Complete = 2,
    /// <summary>Remetido a maior, em kg ou em R$.</summary>
    PendingComplement = 3,
    /// <summary>Falta remeter, no todo ou em parte, e os contratos cobertos encerraram (ou foram cancelados), ou as remessas foram encerradas à mão.</summary>
    PendingReturn = 4,
}

/// <summary>
/// Faturado, remetido e a remeter (negativo quando remetido a maior) de uma linha da NF mãe. Sem fator de kg para a
/// unidade, os kg que não se sabem são 0 e o saldo em kg também.
/// </summary>
public record PurchaseFutureDeliveryLineBalance(Guid ItemKey, string ItemCode, decimal InvoicedKg, decimal InvoicedAmount,
    decimal RemittedKg, decimal RemittedAmount, decimal BalanceKg, decimal BalanceAmount);

/// <summary>
/// Remessa que aponta a NF mãe, em qualquer situação (só a Confirmada entra no remetido). Kg e R$ são os das linhas dela que
/// apontam linhas desta mãe.
/// </summary>
public record PurchaseFutureDeliveryRemittance(Guid Key, string? Number, DateTime? IssueDate, InvoiceStatus Status, decimal Kg,
    decimal Amount);

/// <summary>Saldo e situação da NF mãe. Os campos de encerramento são os do "Encerrar remessas", não os do contrato.</summary>
public record PurchaseFutureDeliveryBalance(Guid MotherKey, string? MotherNumber, PurchaseFutureDeliverySituation Situation,
    bool ClosedManually, DateTime? ClosedAt, string? ClosedBy, string? ClosedReason,
    IReadOnlyList<PurchaseFutureDeliveryLineBalance> Lines, IReadOnlyList<PurchaseFutureDeliveryRemittance> Remittances);
