namespace SiagroB1.Domain.Interfaces;

/// <summary>Condição de pagamento para escolha e exibição: código e nome, sem as regras de parcelas.</summary>
public record PaymentConditionOption(int Code, string Name);

/// <summary>
/// Fonte das condições de pagamento do complemento fiscal: tabela local em STANDALONE, OCTG do SAP em SAPB1.
/// O código pode ser negativo (SAP usa -1 para "À Vista"): nada pode supor código positivo.
/// </summary>
public interface IPaymentConditionLookup
{
    /// <summary>A condição pelo código, ou null se a fonte não a conhece.</summary>
    Task<PaymentConditionOption?> FindAsync(int code);

    /// <summary>As condições oferecidas para escolha, por nome.</summary>
    Task<IReadOnlyList<PaymentConditionOption>> ListActiveAsync();
}
