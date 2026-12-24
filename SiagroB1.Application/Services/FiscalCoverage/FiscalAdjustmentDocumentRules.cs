using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Regras de documento que o ajuste fiscal de venda e a devolução do cliente repartem (GAC-1226): NF citada, linha de
/// origem, teto da linha, preço de 6 casas e entrega repetida no rateio. Código movido de
/// <see cref="FiscalAdjustmentsCreateService"/> sem mudar texto nem ordem.
/// </summary>
internal static class FiscalAdjustmentDocumentRules
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>O valor com no máximo <paramref name="decimals"/> casas; zeros à direita além delas não contam.</summary>
    public static decimal Scaled(decimal value, int decimals, string message) =>
        decimal.Round(value, decimals) == value ? value : throw new DefaultException(message);

    /// <summary>Casas do preço unitário no SAP (conferido na base real do cliente, 23/12/2026).</summary>
    private const int SapPriceDecimals = 6;

    /// <summary>
    /// Preço = valor ÷ quantidade, nas 6 casas que o SAP guarda (follow-up 3, decisão do usuário sobre o I4/D-C). Antes eram
    /// as 8 da coluna, e o SAP refazia o total com 6: R$ 1.000,00 em 30.000 kg virava 0,033333 × 30.000 = R$ 999,99 na nota,
    /// enquanto o documento e o título ficavam em R$ 1.000,00 (passava pela tolerância do esboço). Agora, se quantidade ×
    /// preço de 6 casas não reproduz o valor pedido, recusa já na montagem — antes de numerar e de chamar o SAP —: nota e
    /// título saem sempre pelo mesmo valor. O complemento só de valor não passa por aqui.
    /// <para>
    /// Follow-up 3b: o produto que termina em meio centavo (1.500,04 / 15.000 → 0,100003 → 1.500,045) dá um valor meio para o
    /// par e outro meio para longe do zero, e como o SAP arredonda esse empate não foi conferido. Só fecha quando os DOIS
    /// arredondamentos dão o valor pedido; a mensagem mostra o que não é o pedido. O <c>Total</c> do documento não muda.
    /// </para>
    /// </summary>
    public static decimal UnitPrice(decimal amount, decimal quantity)
    {
        var price = decimal.Round(amount / quantity, SapPriceDecimals, MidpointRounding.ToEven);
        var product = quantity * price;
        var toEven = decimal.Round(product, 2, MidpointRounding.ToEven);
        var awayFromZero = decimal.Round(product, 2, MidpointRounding.AwayFromZero);
        if (toEven != amount || awayFromZero != amount)
        {
            var total = toEven != amount ? toEven : awayFromZero;
            throw new DefaultException(
                $"O valor R$ {amount.ToString("N2", PtBr)} não fecha com a quantidade {quantity.ToString("N3", PtBr)}: " +
                $"com preço de 6 casas a nota sairia por R$ {total.ToString("N2", PtBr)}. " +
                "Ajuste o valor ou emita um complemento só de valor.");
        }

        return price;
    }

    /// <summary>A NF pelo número fiscal; sem ele, o número do documento.</summary>
    public static string NoteNumber(SalesInvoice invoice) =>
        string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) ? invoice.InvoiceNumber ?? string.Empty : invoice.TaxDocumentNumber;

    public static void EnsureCitedNote(SalesInvoice origin, string number, bool requireSiagroIssued)
    {
        if (origin.InvoiceType != SalesInvoiceType.Normal)
            throw new DefaultException($"A NF {number} não é uma nota de venda normal.");

        // Viva: o que a cobertura não mata. Antes do início da cobertura (None) ainda vale como NF citada.
        var (state, reason) = FiscalCoverageRules.StateOf(origin, DateTime.MinValue);
        if (state == CoverageDocumentState.Dead)
            throw new DefaultException(reason == FiscalCoverageRules.ConfirmationReversedReason
                ? $"A NF {number} não está confirmada."
                : $"A NF {number} está cancelada ou com a confirmação estornada.");

        if (requireSiagroIssued && (origin.SapDraftEntry is null || origin.SapDocEntry is null))
            throw new DefaultException(
                $"A NF {number} não foi emitida pelo Siagro: a devolução fiscal própria precisa de nota emitida por ele.");

        if (origin.SapDocEntry is null)
            throw new DefaultException($"A NF {number} não tem nota no SAP.");
    }

    public static SalesInvoiceItem OriginLine(SalesInvoice origin, Guid? originItemKey, string number)
    {
        if (originItemKey is { } key)
            return origin.Items.FirstOrDefault(i => i.Key == key)
                   ?? throw new DefaultException($"A linha informada não é da NF {number}.");

        return origin.Items.Count == 1
            ? origin.Items.Single()
            : throw new DefaultException(FiscalAdjustmentsCreateService.LineRequiredMessage);
    }

    /// <summary>
    /// Teto: a linha menos as devoluções não canceladas dela, físicas e fiscais. Dentro da transação de emissão, só depois
    /// da trava da linha (<see cref="IFiscalAdjustmentLineLock"/>); fora dela, é só a recusa antecipada.
    /// </summary>
    public static async Task EnsureWithinOriginLineAsync(AppDbContext context, SalesInvoiceItem originLine, decimal quantity)
    {
        var returned = await context.SalesInvoicesItems.AsNoTracking()
            .Where(x => x.SalesInvoiceItemOriginKey == originLine.Key)
            // O mesmo "viva" da guarda da devolução física (I1): os dois tetos da linha não divergem.
            .Where(PhysicalReturnFiscalGuard.IsLiveReturn)
            .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
        var remaining = Math.Max(0m, originLine.Quantity - returned);
        if (quantity > remaining + FiscalCoverageRules.QuantityTolerance)
            throw new DefaultException(
                $"A devolução passa do que resta da NF: {remaining.ToString("N3", PtBr)} {originLine.UnitOfMeasureCode}.");
    }

    /// <summary>
    /// A mesma entrega e contrato duas vezes no pedido é recusada (o rateio de antes somava calado). Antes da transação e
    /// de qualquer conversa com o SAP.
    /// </summary>
    public static async Task EnsureNoRepeatedDeliveryAsync(AppDbContext context, IReadOnlyList<FiscalAdjustmentAllocation> allocations)
    {
        var repeated = allocations
            .GroupBy(a => (a.DeliveryItemKey, a.SalesContractKey))
            .FirstOrDefault(g => g.Count() > 1);
        if (repeated is null)
            return;

        var delivery = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key == repeated.Key.DeliveryItemKey)
            .Select(i => new { i.SalesInvoice!.TaxDocumentNumber, i.SalesInvoice.InvoiceNumber })
            .FirstOrDefaultAsync();
        var name = delivery is null
            ? repeated.Key.DeliveryItemKey.ToString()
            : string.IsNullOrWhiteSpace(delivery.TaxDocumentNumber) ? delivery.InvoiceNumber : delivery.TaxDocumentNumber;
        throw new DefaultException($"A entrega {name} aparece mais de uma vez no rateio.");
    }
}
