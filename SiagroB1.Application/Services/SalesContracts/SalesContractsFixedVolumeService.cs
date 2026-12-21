using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SalesContracts;

/// <summary>
/// Ponto ÚNICO de recálculo de <see cref="SalesContract.FixedVolume"/>. Espelha
/// <c>PurchaseContractsFixedVolumeService</c>. Todo serviço que cria, aprova, rejeita,
/// cancela, edita ou apaga uma fixação de venda deve chamar <see cref="RecalculateAsync"/> —
/// nunca replicar a soma.
/// </summary>
public class SalesContractsFixedVolumeService(AppDbContext context)
{
    /// <summary>
    /// Recalcula e atribui <see cref="SalesContract.FixedVolume"/> (Σ InApproval + Confirmed).
    /// NÃO persiste — o chamador é dono da transação e do SaveChanges.
    /// </summary>
    public async Task<decimal> RecalculateAsync(SalesContract contract)
    {
        var total = await context.SalesContractsPriceFixations
            .Where(f => f.SalesContractKey == contract.Key
                        && (f.Status == PriceFixationStatus.InApproval
                            || f.Status == PriceFixationStatus.Confirmed))
            .SumAsync(f => f.FixationVolume);

        contract.FixedVolume = decimal.Round(total, 3, MidpointRounding.ToEven);
        return contract.FixedVolume;
    }

    /// <summary>
    /// Σ dos volumes de fixações CONFIRMADAS. Usado pela guarda de fechamento,
    /// que não pode aceitar volume apenas em aprovação.
    /// </summary>
    public async Task<decimal> ConfirmedVolumeAsync(Guid contractKey)
    {
        var total = await context.SalesContractsPriceFixations
            .Where(f => f.SalesContractKey == contractKey
                        && f.Status == PriceFixationStatus.Confirmed)
            .SumAsync(f => f.FixationVolume);

        return decimal.Round(total, 3, MidpointRounding.ToEven);
    }

    /// <summary>
    /// Volume FISICAMENTE entregue: Σ <see cref="SalesShipmentRelease.ShippedQuantity"/>.
    /// </summary>
    /// <remarks>
    /// NÃO usar <c>SalesContract.TotalShipmentReleases</c> aqui — aquele computado soma
    /// <c>ConsumedQuantity</c> (= <c>ReleasedQuantity</c> numa liberação ativa), ou seja o
    /// volume LIBERADO, não o romaneado. Consulta direta ao banco evita a dependência de Include.
    /// </remarks>
    public async Task<decimal> DeliveredVolumeAsync(Guid contractKey)
    {
        var total = await context.SalesShipmentReleases
            .Where(r => r.SalesContractKey == contractKey)
            .SumAsync(r => r.ShippedQuantity);

        return decimal.Round(total, 3, MidpointRounding.ToEven);
    }

    /// <summary>
    /// Preço unitário fixado do contrato: média ponderada por volume das fixações
    /// CONFIRMADAS (Σ FixationPrice×FixationVolume / Σ FixationVolume). É a fonte do preço
    /// snapshotado no ledger de alocações (<c>SalesContractsAllocationCreateService</c>).
    /// </summary>
    /// <param name="fallbackPrice">
    /// Preço a usar quando ainda não há fixação confirmada. Para contrato de preço fixo é
    /// o próprio <c>SalesContract.Price</c> (que a fixação automática espelha), e para PAF
    /// sem fixação confirmada é 0 (o preço só passa a existir quando a diretoria confirma).
    /// Assim o snapshot de contratos fixos permanece idêntico ao comportamento anterior.
    /// </param>
    public async Task<decimal> ConfirmedUnitPriceAsync(Guid contractKey, decimal fallbackPrice)
    {
        var rows = await context.SalesContractsPriceFixations
            .Where(f => f.SalesContractKey == contractKey
                        && f.Status == PriceFixationStatus.Confirmed)
            .Select(f => new { f.FixationPrice, f.FixationVolume })
            .ToListAsync();

        return WeightedPrice(rows.Sum(r => r.FixationVolume), rows.Sum(r => r.FixationPrice * r.FixationVolume), fallbackPrice);
    }

    /// <summary>
    /// Preço em R$ de vários contratos de uma vez (cobertura fiscal, GAC-1226 §6): a mesma média de
    /// <see cref="ConfirmedUnitPriceAsync"/>, com o preço do contrato como reserva, agregada no servidor em duas
    /// consultas. Nulo = sem preço confirmado (≤ 0) ou contrato fora do real (<see cref="BrlPrice"/>). Contrato
    /// inexistente fica fora do dicionário.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, decimal?>> ConfirmedUnitPricesAsync(IReadOnlyCollection<Guid> contractKeys)
    {
        var keys = contractKeys.Distinct().ToList();
        if (keys.Count == 0)
            return new Dictionary<Guid, decimal?>();

        var contracts = await context.SalesContracts.AsNoTracking()
            .Where(c => keys.Contains(c.Key))
            .Select(c => new { c.Key, c.Price, c.StandardCurrency })
            .ToListAsync();

        var fixations = await context.SalesContractsPriceFixations.AsNoTracking()
            .Where(f => f.SalesContractKey != null
                        && keys.Contains(f.SalesContractKey.Value)
                        && f.Status == PriceFixationStatus.Confirmed)
            .GroupBy(f => f.SalesContractKey!.Value)
            .Select(g => new
            {
                g.Key,
                Volume = g.Sum(f => f.FixationVolume),
                Weighted = g.Sum(f => f.FixationPrice * f.FixationVolume),
            })
            .ToDictionaryAsync(f => f.Key);

        return contracts.ToDictionary(c => c.Key, c => BrlPrice(c.StandardCurrency,
            fixations.TryGetValue(c.Key, out var f) ? WeightedPrice(f.Volume, f.Weighted, c.Price) : c.Price));
    }

    /// <summary>Preço que vale em R$: nulo quando o contrato não é em real ou o preço não é positivo.</summary>
    private static decimal? BrlPrice(CurrencyType? currency, decimal price) =>
        (currency ?? CurrencyType.Brl) == CurrencyType.Brl && price > 0m ? price : null;

    private static decimal WeightedPrice(decimal volume, decimal weighted, decimal fallbackPrice) =>
        volume == 0m ? fallbackPrice : decimal.Round(weighted / volume, 8, MidpointRounding.ToEven);
}
