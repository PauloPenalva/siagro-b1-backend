namespace SiagroB1.Infra.Sap;

/// <summary>
/// Diferença aceita entre um valor calculado pelo SAP e o do Siagro para a mesma linha ou documento. O Siagro manda o preço
/// com 8 casas (<c>DECIMAL(18,8)</c>) e o SAP grava 6: cada unidade pode ficar até 0,0000005 fora, então a diferença cresce
/// com a quantidade (conferência real de 21/12/2026: 80.000 kg × 1,98333333 = 158.666,67 no Siagro e 158.666,64 no SAP).
/// Tolerância = 1 centavo (arredondamento do total) + 0,000001 por unidade (o dobro do erro máximo do preço). A unidade é
/// a da linha, a mesma do preço: em sacas a quantidade é menor e o erro também, na mesma proporção. Em 40.000 kg o teto
/// é R$ 0,05, então diferença de verdade (imposto, preço errado) de R$ 1,00 continua recusada.
/// </summary>
public static class SapAmountTolerance
{
    public const decimal Base = 0.01m;
    public const decimal PerUnit = 0.000001m;

    /// <summary>Para uma linha, ou para um documento com a soma das quantidades das linhas.</summary>
    public static decimal Of(decimal quantity) => Base + Math.Abs(quantity) * PerUnit;

    /// <summary>Para um documento: a soma das quantidades (em módulo) das linhas.</summary>
    public static decimal Of(IEnumerable<decimal> quantities) => Of(quantities.Sum(Math.Abs));
}
