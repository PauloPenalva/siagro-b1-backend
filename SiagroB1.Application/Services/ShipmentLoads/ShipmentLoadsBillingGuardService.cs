using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// Invariante I2 — <b>Σ das notas vivas ≤ TotalQuantity da carga</b>. Roda ANTES de qualquer
/// escrita: uma tentativa recusada não pode deixar efeito no banco.
/// </summary>
/// <remarks>
/// <b>Não existe CHECK nem índice que force I2</b> — é soma sobre outra tabela. Esta classe é
/// a única camada lógica, e ela NÃO protege contra concorrência: duas notas parciais
/// simultâneas passam pelos dois guards. Quem derruba a segunda é o
/// <c>[Timestamp] ShipmentLoad.RowVersion</c> no <c>SaveChanges</c>. Faturamento parcial
/// convida ao paralelismo, então isso não é teórico.
/// <para>
/// Decide sobre o saldo RECALCULADO, nunca sobre o persistido: sob drift, ler o persistido
/// barraria um faturamento legítimo. Mesmo precedente de
/// <c>SalesShipmentReleasesCloseService</c>.
/// </para>
/// <para>
/// Este guard é sobre volume FÍSICO da carga. Ele não tem parentesco com saldo de contrato —
/// o faturamento continua sem validar saldo comercial, conforme o <c>&lt;remarks&gt;</c> de
/// <c>ShipmentBillingCreateSalesInvoiceService</c>.
/// </para>
/// </remarks>
public class ShipmentLoadsBillingGuardService(AppDbContext context, IConfiguration? configuration = null)
{
    /// <summary>
    /// Tolerância de um milésimo: quantidade é <c>DECIMAL(18,3)</c> e um arredondamento no
    /// cliente não pode impedir o faturamento do último milésimo da carga.
    /// </summary>
    private const decimal Tolerance = 0.001m;

    /// <summary>
    /// Recusa o faturamento da carga por saldo físico, por situação e pela transportadora. Devolve se a emissão é
    /// ANTECIPADA (GAC-1226 §7.1): carga sem romaneio faturada pelo planejado da liberação.
    /// </summary>
    /// <param name="truckingCompanyCode">
    /// Transportadora informada no documento de saída. Tem de ser a mesma da carga
    /// (<c>CarrierCardCode</c>): são campos com nomes diferentes para o mesmo conceito e nada
    /// no fluxo os copia um para o outro.
    /// </param>
    /// <param name="allowExcess">
    /// GAC-1226: o vínculo de NF do SAP com divergência confirmada pode faturar acima do saldo (a diferença
    /// vira o termo de divergência da carga). Pula SÓ o teste de quantidade; as travas de situação e de
    /// transportadora continuam valendo.
    /// </param>
    /// <param name="salesShipmentReleaseKey">
    /// Liberação do documento. Só o faturamento manual a passa — é o que abre a emissão antecipada; sem ela a carga
    /// planejada segue recusada como antes.
    /// </param>
    public async Task<bool> EnsureCanBillAsync(
        Guid shipmentLoadKey, decimal quantity, string? truckingCompanyCode, bool allowExcess = false,
        Guid? salesShipmentReleaseKey = null)
    {
        if (quantity <= decimal.Zero)
            throw new ApplicationException("Informe uma quantidade a faturar maior que zero.");

        var load = await context.ShipmentLoads
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == shipmentLoadKey);

        if (load == null)
            throw new ApplicationException("Carga não encontrada.");

        if (load.Status == ShipmentLoadStatus.Cancelled)
            throw new ApplicationException($"A carga {load.Code} está cancelada e não pode ser faturada.");

        ShipmentLoadRefusalRules.EnsureNoPendingRefusal(load);

        // GAC-1226 §5.3: nota cancelada no SAP cujo documento o Siagro ainda não conseguiu cancelar — o documento segue
        // vivo no saldo da carga, sem nota. Nenhum faturamento passa (antecipado ou pelo saldo físico) até resolver.
        // Só com a cobertura ligada: desligada, a marca nem é gravada.
        if (await SapNoteCancellation.IsCoverageOnAsync(context, configuration)
            && await SapNoteCancellation.FindLiveDeadNoteAsync(context, shipmentLoadKey) is { } dead)
            throw new ApplicationException(SapNoteCancellation.BillingRefusal(
                SapNoteCancellation.NoteNumber(dead.TaxDocumentNumber, dead.InvoiceNumber), dead.InvoiceNumber, dead.Reason));

        // GAC-1175: a carga de REMOÇÃO existe para dar documento ao frete de retirada e não tem
        // documento de saída nenhum. Recusada por TIPO e logo no começo: ela não tem
        // transportadora obrigatória, e o ramo abaixo daria a mensagem errada.
        if (load.LoadType == ShipmentLoadType.Removal)
            throw new ApplicationException(
                $"A carga {load.Code} é do tipo Remoção e não é faturada.");

        // GAC-1226 §7.1: a carga sem romaneio (planejada, ou já com NF antecipada) fatura pelo PLANEJADO da liberação,
        // com a emissão antecipada ligada. Só o faturamento manual passa a liberação: o vínculo de NF do SAP não.
        if ((load.Status is ShipmentLoadStatus.Planned or ShipmentLoadStatus.AdvanceInvoiced)
            && salesShipmentReleaseKey is { } releaseKey
            && load.LoadType == ShipmentLoadType.Normal
            && await ShipmentLoadAdvanceBilling.IsEnabledAsync(context, configuration))
        {
            ShipmentLoadAdvanceBilling.EnsureVehicle(load);
            EnsureCarrier(load, truckingCompanyCode);
            await ShipmentLoadAdvanceBilling.EnsureReleaseAsync(context, load, releaseKey, quantity);
            return true;
        }

        // Recusa por STATUS, não pela comparação de saldo abaixo. A carga planejada tem volume
        // zero e cairia lá de qualquer jeito, mas com a mensagem errada ("quantidade maior que
        // o saldo... Total da carga: 0,000"), que manda o usuário procurar um problema de
        // quantidade quando o que falta é vincular romaneio. A Faturada antecipada fora do ramo acima
        // (emissão antecipada desligada depois, ou vínculo de NF do SAP) também espera o romaneio.
        if (load.Status == ShipmentLoadStatus.AdvanceInvoiced)
            throw new ApplicationException(
                $"A carga {load.Code} já tem NF antecipada e ainda não foi expedida. Vincule os romaneios antes de faturar.");

        if (load.Status == ShipmentLoadStatus.Planned)
            throw new ApplicationException(
                $"A carga {load.Code} ainda está apenas planejada. Vincule os romaneios de " +
                "embarque antes de faturá-la.");

        // Carga encerrada por RECUSA com devolução ao armazém: a mercadoria já está creditada em
        // outro armazém. Recusar por status, e não pela comparação de saldo, pelo mesmo motivo
        // do ramo Planned acima — o saldo é zero e a mensagem de quantidade mandaria o usuário
        // procurar um problema que não existe.
        if (load.Status == ShipmentLoadStatus.Returned)
            throw new ApplicationException(
                $"A carga {load.Code} foi recusada e sua mercadoria devolvida ao armazém. " +
                "Não há mais o que faturar nela.");

        // GAC-1213: mesma consequência da Devolvida — o saldo fechou com a mercadoria perdida.
        if (load.Status == ShipmentLoadStatus.TransitLoss)
            throw new ApplicationException(
                $"A carga {load.Code} foi encerrada por quebra de trajeto. " +
                "Não há mais o que faturar nela.");

        // GAC-1181: a mercadoria está no armazém intermediário e o saldo é zero. Recusar por
        // STATUS, e não pela comparação de saldo, pelo mesmo motivo do ramo Planned: a mensagem
        // de quantidade mandaria o usuário procurar um problema que não existe.
        if (load.Status == ShipmentLoadStatus.InTransshipment)
            throw new ApplicationException(
                $"A carga {load.Code} está em transbordo. Registre a entrada e vincule a Expedição " +
                "de saída do armazém de transbordo antes de faturá-la.");

        EnsureCarrier(load, truckingCompanyCode);

        if (allowExcess)
            return false;

        var balance = await CalculateBalanceAsync(shipmentLoadKey, load.TotalQuantity);
        var available = balance.Available;
        var invoiced = balance.Invoiced;
        var returned = balance.Returned;
        var transitLoss = balance.TransitLoss;

        if (quantity > available + Tolerance)
            throw new ApplicationException(
                $"Quantidade a faturar ({quantity:N3}) maior que o saldo da carga {load.Code} " +
                // NF acima do expedido (§7.3) deixa o saldo negativo: na tela ele aparece zerado, aqui também.
                $"({Math.Max(available, decimal.Zero):N3}). Total da carga: {load.TotalQuantity:N3}, já faturado: {invoiced:N3}" +
                (returned > decimal.Zero ? $", devolvido ao armazém: {returned:N3}" : string.Empty) +
                (transitLoss > decimal.Zero ? $", quebra de trajeto: {transitLoss:N3}" : string.Empty) + ".");

        return false;
    }

    /// <summary>
    /// Transportadora: a da carga manda. A tela de faturamento já nasce com ela e travada,
    /// mas a regra vive aqui porque o endpoint aceita chamada de fora da tela.
    /// </summary>
    private static void EnsureCarrier(ShipmentLoad load, string? truckingCompanyCode)
    {
        if (string.IsNullOrWhiteSpace(load.CarrierCardCode))
            throw new ApplicationException(
                $"A carga {load.Code} está sem transportadora informada. Informe a " +
                "transportadora da carga antes de faturá-la.");

        if (!string.Equals(
                load.CarrierCardCode.Trim(),
                (truckingCompanyCode ?? string.Empty).Trim(),
                StringComparison.OrdinalIgnoreCase))
            throw new ApplicationException(
                $"A transportadora do documento de saída ({truckingCompanyCode}) é diferente da " +
                $"transportadora da carga {load.Code} (({load.CarrierCardCode}) {load.CarrierName}). " +
                "Ajuste antes de faturar.");
    }

    /// <summary>
    /// Saldo físico recalculado da carga (total − faturado − devolvido − transbordado − quebra −
    /// divergência de NF),
    /// o mesmo que <see cref="EnsureCanBillAsync"/> usa para decidir. Não valida situação da
    /// carga: quem chama decide o que fazer com o número. Carga inexistente devolve zero.
    /// </summary>
    public async Task<decimal> CalculateAvailableAsync(Guid loadKey)
    {
        var totalQuantity = await context.ShipmentLoads
            .AsNoTracking()
            .Where(x => x.Key == loadKey)
            .Select(x => x.TotalQuantity)
            .FirstOrDefaultAsync();

        return (await CalculateBalanceAsync(loadKey, totalQuantity)).Available;
    }

    private sealed record LoadBalance(decimal Available, decimal Invoiced, decimal Returned, decimal TransitLoss);

    private async Task<LoadBalance> CalculateBalanceAsync(Guid loadKey, decimal totalQuantity)
    {
        var invoiced = await ShipmentLoadsRecalculateInvoicedService.CalculateInvoicedAsync(
            context, loadKey, excludedInvoiceKeys: null);

        var returned = await ShipmentLoadsRecalculateReturnedService
            .CalculateReturnedToWarehouseAsync(context, loadKey);

        var transshipped = await ShipmentLoadsRecalculateTransshippedService
            .CalculateTransshippedAsync(context, loadKey);

        var transitLoss = await ShipmentLoadsRecalculateTransitLossService
            .CalculateTransitLossAsync(context, loadKey);

        var invoiceDivergence = await ShipmentLoadsRecalculateDivergenceService
            .CalculateAsync(context, loadKey, excludedInvoiceKeys: null);

        var available = ShipmentLoad.CalculateAvailableQuantity(
            totalQuantity, invoiced, returned, transshipped, transitLoss, invoiceDivergence);

        return new LoadBalance(available, invoiced, returned, transitLoss);
    }
}
