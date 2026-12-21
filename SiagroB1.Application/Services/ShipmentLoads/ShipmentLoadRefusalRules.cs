using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// Trava da carga com recusa aguardando NF-e de entrada (spec 2026-10-09 §6). Uma regra e uma mensagem para todas
/// as operações que mexem em saldo, ticket ou transbordo — quem lê a mensagem precisa saber os dois caminhos.
/// </summary>
public static class ShipmentLoadRefusalRules
{
    /// <summary>GAC-1213: o romaneio de quebra de trajeto grava o armazém de origem da carga (coluna NOT NULL).</summary>
    public static string MissingOriginWarehouseMessage(ShipmentLoad load) =>
        $"A carga {load.Code} não tem armazém de origem informado; a quebra de trajeto não pode ser registrada.";

    public static string PendingMessage(string? loadCode) =>
        $"A carga {loadCode} tem uma recusa aguardando NF-e de entrada: emita as NF-e ou cancele a recusa.";

    public static void EnsureNoPendingRefusal(ShipmentLoad load)
    {
        if (load.Status == ShipmentLoadStatus.RefusalPending)
            throw new DefaultException(PendingMessage(load.Code));
    }

    /// <summary>
    /// GAC-1226 §7.4: o expedido que cabe a cada NF da carga com NF antecipada viva
    /// (<see cref="ShipmentLoadShippedShare.CalculateAsync"/>), ou <c>null</c> na carga sem ela — que segue a conta de
    /// sempre. Lido ANTES de a devolução mudar as bases: a recusa na hora o lê antes de gravar; a conclusão em dois tempos
    /// passa as devoluções da própria recusa em <paramref name="ignoredReturnKeys"/> e chega ao mesmo número.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, decimal>?> AdvanceShippedShareAsync(
        AppDbContext context, Guid loadKey, IReadOnlyCollection<Guid>? ignoredReturnKeys = null)
    {
        if (!await ShipmentLoadAdvanceBilling.HasLiveAsync(context, loadKey))
            return null;

        return await ShipmentLoadShippedShare.CalculateAsync(context, loadKey, ignoredReturnKeys);
    }

    /// <summary>
    /// GAC-1226: a quantidade FÍSICA que a recusa move. Na carga sem NF antecipada (<paramref name="shippedShare"/>
    /// nulo), a devolvida (quantidade da NF) mais o ajuste do efetivo dos documentos divergentes devolvidos por inteiro
    /// (<see cref="SalesInvoiceDivergenceRules.PhysicalAdjustmentAsync"/>). Com NF antecipada, por documento: o devolvido
    /// por inteiro leva o expedido que cabe a ele; o parcial, o informado, nunca acima desse expedido.
    /// </summary>
    /// <remarks>
    /// Só Warehouse, Transshipment e TransitLoss movem mercadoria. No "segue viagem" nada se move: a carga volta ao
    /// faturamento pelo saldo, e o termo de divergência sai sozinho quando o documento fica totalmente devolvido.
    /// As devoluções, o devolvido da origem e o contrato continuam na quantidade da NF — só o físico muda aqui.
    /// <para>
    /// O expedido da NF já desconta o que recusas anteriores dela moveram (o fundo da repartição sai do armazém, do
    /// transbordo e da quebra): a última recusa leva o que sobrou, e a soma das recusas nunca passa do que saiu. Com NF
    /// antecipada o resultado pode ser zero (tudo o que saiu já voltou): quem chama não aplica efeito físico.
    /// </para>
    /// </remarks>
    public static async Task<decimal> PhysicalQuantityAsync(
        AppDbContext context,
        RefusalDestination destination,
        decimal returnedQuantity,
        IReadOnlyCollection<RefusedDocument> refusedDocuments,
        IReadOnlyDictionary<Guid, decimal>? shippedShare = null)
    {
        if (!MovesGoods(destination))
            return returnedQuantity;

        if (shippedShare is not null)
            return decimal.Round(refusedDocuments.Sum(d => ShippedPhysical(d, shippedShare)), 3, MidpointRounding.ToEven);

        var adjustment = await SalesInvoiceDivergenceRules.PhysicalAdjustmentAsync(
            context, refusedDocuments.Select(d => (d.SalesInvoiceKey, d.RemainingAfterRefusal)).ToList());
        var physical = decimal.Round(returnedQuantity + adjustment, 3, MidpointRounding.ToEven);

        // Anomalia de dado: um registro de divergência negativa maior que o próprio documento zeraria (ou inverteria)
        // o que se move. Não se movimenta quantidade não positiva — fica a devolvida, sem ajuste.
        return physical > decimal.Zero ? physical : returnedQuantity;
    }

    /// <summary>Warehouse, Transshipment e TransitLoss: os destinos que movem mercadoria.</summary>
    public static bool MovesGoods(RefusalDestination destination) =>
        destination is RefusalDestination.Warehouse or RefusalDestination.Transshipment or RefusalDestination.TransitLoss;

    private static decimal ShippedPhysical(RefusedDocument document, IReadOnlyDictionary<Guid, decimal> shippedShare)
    {
        var shipped = shippedShare.GetValueOrDefault(document.SalesInvoiceKey);
        return document.RemainingAfterRefusal <= Tolerance ? shipped : Math.Min(document.Quantity, shipped);
    }

    /// <summary>Início do texto da movimentação da recusa que não moveu mercadoria (carga com NF antecipada).</summary>
    public const string NothingMovedText = "Recusa sem mercadoria a mover";

    private const decimal Tolerance = 0.001m;
}

/// <summary>Um documento de origem na recusa: quanto ela devolve dele e o que resta devolvível depois dela.</summary>
/// <param name="RemainingAfterRefusal">≤ 0,001 = devolução total.</param>
public sealed record RefusedDocument(Guid SalesInvoiceKey, decimal Quantity, decimal RemainingAfterRefusal);
