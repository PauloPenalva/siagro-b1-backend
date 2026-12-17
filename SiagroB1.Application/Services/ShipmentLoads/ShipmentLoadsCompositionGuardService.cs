using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// Decide se a COMPOSIÇÃO de uma carga ainda pode mudar — desvincular romaneios ou cancelar a
/// carga. Fonte única de <c>ShipmentLoadsDetachTransactionsService</c> (por <see cref="EnsureCanDetachAsync"/>) e
/// <c>ShipmentLoadsCancelService</c>.
/// </summary>
/// <remarks>
/// <b>A trava é sobre CONSUMO, não sobre a existência de documentos.</b> A regra anterior
/// recusava se houvesse qualquer documento de saída não-cancelado ligado à carga; depois de uma
/// devolução sobram sempre DOIS (a origem <c>Returned</c> e o retorno <c>Confirmed</c>), e a
/// carga ficava congelada para sempre — mesmo com a devolução tendo zerado o consumo. Uma carga
/// recusada que não pode ser desmontada nem cancelada não tem saída nenhuma pela tela.
/// <para>
/// O que a trava realmente protege é a invariante que o guard de faturamento não vigia: ele
/// valida o que ENTRA (a soma das notas não passa do volume da carga) e nada pode contra o
/// volume ENCOLHER por baixo de notas já emitidas. Logo, o que importa é se ainda há volume
/// consumido — e não quantos papéis existem.
/// </para>
/// <para>
/// <b>Devolução ao ARMAZÉM continua travando, e é deliberado.</b> Ali o consumo comercial também
/// volta a zero, mas o grão já foi creditado no armazém de destino. Soltar os romaneios os
/// devolveria à Montagem, onde entrariam em outra carga e seriam faturados de novo: o mesmo
/// volume vendido duas vezes E creditado num armazém.
/// </para>
/// <para>
/// Decide sobre o saldo RECALCULADO, nunca sobre o persistido — mesmo precedente de
/// <see cref="ShipmentLoadsBillingGuardService"/>: sob drift, ler o persistido barraria uma
/// operação legítima.
/// </para>
/// </remarks>
public class ShipmentLoadsCompositionGuardService(AppDbContext context)
{
    private const decimal Tolerance = 0.001m;

    public async Task EnsureCanChangeCompositionAsync(ShipmentLoad load)
    {
        var invoiced = await ShipmentLoadsRecalculateInvoicedService.CalculateInvoicedAsync(
            context, load.Key, excludedInvoiceKeys: null);

        if (invoiced > Tolerance)
        {
            var live = await context.SalesInvoices
                .AsNoTracking()
                .Where(x => x.ShipmentLoadKey == load.Key &&
                            x.InvoiceType == SalesInvoiceType.Normal &&
                            x.InvoiceStatus != InvoiceStatus.Cancelled)
                .Select(x => new { x.InvoiceNumber, x.InvoiceStatus })
                .FirstOrDefaultAsync();

            throw new ApplicationException(
                $"A carga {load.Code} ainda tem {invoiced:N3} consumido(s) pelo documento de saída " +
                $"{live?.InvoiceNumber} (situação {live?.InvoiceStatus}) e sua composição não pode " +
                "ser alterada. Cancele ou devolva o documento antes.");
        }

        await EnsureNoPhysicalExitAsync(load);
    }

    /// <summary>Devolução ao armazém e quebra de trajeto: a mercadoria já saiu da carga por outro caminho.</summary>
    private async Task EnsureNoPhysicalExitAsync(ShipmentLoad load)
    {
        var returned = await ShipmentLoadsRecalculateReturnedService
            .CalculateReturnedToWarehouseAsync(context, load.Key);

        if (returned > Tolerance)
        {
            throw new ApplicationException(
                $"A carga {load.Code} teve {returned:N3} devolvido(s) ao armazém por recusa e sua " +
                "composição não pode mais ser alterada.");
        }

        var transitLoss = await ShipmentLoadsRecalculateTransitLossService
            .CalculateTransitLossAsync(context, load.Key);

        if (transitLoss > Tolerance)
        {
            throw new ApplicationException(
                $"A carga {load.Code} teve {transitLoss:N3} perdido(s) em quebra de trajeto e sua " +
                "composição não pode mais ser alterada.");
        }
    }

    /// <summary>
    /// Trava da DESVINCULAÇÃO de romaneios. Sem NF antecipada viva é exatamente <see cref="EnsureCanChangeCompositionAsync"/>.
    /// </summary>
    /// <remarks>
    /// GAC-1226 §7.3: com NF antecipada viva o faturado veio antes do expedido, e tirar romaneio só aumenta a sobra — a
    /// nota antecipada não depende do romaneio. O que precisa continuar coberto é o faturado pelas notas que NÃO são
    /// antecipadas: essas foram emitidas contra o expedido (regra de hoje) e não podem ficar sem ele.
    /// <paramref name="remainingShipped"/> é o expedido BRUTO que fica na carga depois da desvinculação; a comparação é
    /// sobre ele LÍQUIDO do que o saldo desconta (transbordo, devolução ao armazém, quebra, divergência da NF do SAP).
    /// <para>
    /// <paramref name="detachesTransshipmentExit"/>: a saída de um transbordo (planejado ou nascido de recusa) repõe o
    /// volume transbordado. Tirá-la com nota viva deixaria o saldo negativo, então segue a trava de hoje.
    /// </para>
    /// <para>
    /// Recusa pendente continua na trava de hoje: a carga está esperando a NF-e de entrada da recusa. Devolução ao
    /// armazém e quebra de trajeto também, pelos motivos de <see cref="EnsureCanChangeCompositionAsync"/>.
    /// </para>
    /// <para>
    /// Cancelar e excluir a carga NÃO passam por aqui: seguem em <see cref="EnsureCanChangeCompositionAsync"/>, que
    /// exige cancelar a NF antes.
    /// </para>
    /// </remarks>
    /// <returns>Verdadeiro quando a desvinculação passou pela regra da NF antecipada.</returns>
    public async Task<bool> EnsureCanDetachAsync(
        ShipmentLoad load, decimal remainingShipped, bool detachesTransshipmentExit)
    {
        if (load.Status == ShipmentLoadStatus.RefusalPending || detachesTransshipmentExit ||
            !await ShipmentLoadAdvanceBilling.HasLiveAsync(context, load.Key))
        {
            await EnsureCanChangeCompositionAsync(load);
            return false;
        }

        var nonAdvance = await ShipmentLoadAdvanceBilling.NonAdvanceInvoicedAsync(context, load.Key);

        // Os mesmos abatimentos do saldo da carga, menos o faturado: o que sobra é o que pode cobrir as notas normais.
        var remainingNet = ShipmentLoad.CalculateAvailableQuantity(
            remainingShipped,
            decimal.Zero,
            await ShipmentLoadsRecalculateReturnedService.CalculateReturnedToWarehouseAsync(context, load.Key),
            await ShipmentLoadsRecalculateTransshippedService.CalculateTransshippedAsync(context, load.Key),
            await ShipmentLoadsRecalculateTransitLossService.CalculateTransitLossAsync(context, load.Key),
            await ShipmentLoadsRecalculateDivergenceService.CalculateAsync(context, load.Key, excludedInvoiceKeys: null));

        if (remainingNet < nonAdvance - Tolerance)
            throw new ApplicationException(
                $"A carga {load.Code} ficaria com {Math.Max(decimal.Zero, remainingNet).ToString("N3", PtBr)} expedido(s), " +
                $"abaixo dos {nonAdvance.ToString("N3", PtBr)} faturado(s) por documentos de saída que não são NF " +
                "antecipada. Cancele ou devolva esses documentos antes.");

        await EnsureNoPhysicalExitAsync(load);
        return true;
    }

    private static readonly System.Globalization.CultureInfo PtBr = new("pt-BR");

    /// <summary>
    /// Trava de cancelamento/exclusão (GAC-1181): carga com transbordo em curso não pode ser
    /// cancelada nem excluída.
    /// </summary>
    /// <remarks>
    /// <b>Deliberadamente FORA de <see cref="EnsureCanChangeCompositionAsync"/></b>, embora o
    /// texto e a decimal sejam os mesmos. Aquele método também protege o
    /// <c>ShipmentLoadsDetachTransactionsService</c>, e barrar ali impediria desvincular até a
    /// PRÓPRIA saída do transbordo vinculada por engano — a carga ficaria sem saída pela tela,
    /// sem chance de correção. O <c>Detach</c> tem sua própria trava, mais estreita (recusa só a
    /// saída da ORIGEM, em
    /// <c>ShipmentLoadsDetachTransactionsService.EnsureNoOriginExitWhileThereIsATransshipmentAsync</c>).
    /// Só <see cref="ShipmentLoadsCancelService"/> e <c>ShipmentLoadsDeleteService</c> chamam este
    /// método.
    /// </remarks>
    public async Task EnsureNoTransshipmentAsync(ShipmentLoad load)
    {
        var transshipped = await ShipmentLoadsRecalculateTransshippedService
            .CalculateTransshippedAsync(context, load.Key);

        if (transshipped > Tolerance)
            throw new ApplicationException(
                $"A carga {load.Code} tem {transshipped:N3} em transbordo e sua composição não pode " +
                "ser alterada. Estorne o transbordo antes.");
    }
}
