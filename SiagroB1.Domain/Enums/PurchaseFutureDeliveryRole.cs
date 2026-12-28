namespace SiagroB1.Domain.Enums;

/// <summary>
/// Papel do Documento de Entrada na entrega futura da compra (GAC-1226 parte B): a NF mãe (faturamento antecipado) ou
/// uma remessa dela. <see cref="None"/> é o documento comum.
/// </summary>
public enum PurchaseFutureDeliveryRole
{
    None = 0,
    Mother = 1,
    Remittance = 2,
}
