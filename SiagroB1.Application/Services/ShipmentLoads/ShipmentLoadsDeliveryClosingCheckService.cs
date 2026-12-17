using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// GAC-1226 §8: encerrar a conferência que CONCLUI a carga consulta antes as notas vivas dela no SAP e no add-on fiscal.
/// Nota achada cancelada: a conferência para com o aviso (o cancelamento já foi aplicado). Nota adotada cancelada com
/// outra nota viva do esboço: para com a pendência gravada. Sem resposta: a conferência segue e, se a carga ficou
/// Concluída, ela recebe o aviso <see cref="UncheckedAlert"/> (o de nota morta já gravado fica). Sem a consulta registrada
/// (STANDALONE) ou com a cobertura desligada, nada.
/// </summary>
/// <remarks>
/// Chamado pelo controller da linha ANTES de carregar a linha do PATCH: a consulta grava em escopo próprio, e a linha,
/// o documento e a carga são lidos depois dela. O $batch do OData passa todas as requisições pelo MESMO escopo (conferido
/// rodando o pipeline do OData 9.4.1): o que uma requisição anterior deixou rastreado seria lido velho depois da
/// consulta, então o rastreio é limpo depois dela. "Conclui a carga" é a cópia de
/// <see cref="ShipmentLoadsRecalculateInvoicedService.EvaluateClosureAsync"/> com esta linha já encerrada (ver
/// <see cref="CompletedLoadAsync"/>). Várias linhas encerradas num $batch: as requisições correm uma depois da outra e
/// só a última conclui, então só ela consulta.
/// </remarks>
public class ShipmentLoadsDeliveryClosingCheckService(AppDbContext context, TimeProvider clock,
    IFiscalDocumentLiveCheck? liveCheck = null, ILogger<ShipmentLoadsDeliveryClosingCheckService>? logger = null)
{
    public const string UncheckedAlert =
        "Não foi possível conferir no SAP e na SEFAZ se as notas da carga continuam válidas.";

    /// <summary>Antes de encerrar a entrega da linha <paramref name="itemKey"/>.</summary>
    /// <returns>A carga, quando a conferência segue sem resposta do SAP ou do add-on; nulo, nada a anotar.</returns>
    public async Task<Guid?> BeforeClosingAsync(Guid itemKey, CancellationToken ct = default)
    {
        if (liveCheck is null || !await SapNoteCancellation.IsCoverageOnAsync(context, ct))
            return null;

        if (await CompletedLoadAsync(itemKey, ct) is not { } loadKey)
            return null;

        try
        {
            await liveCheck.EnsureAsync(await SapNoteCancellation.LiveLoadNoteKeysAsync(context, loadKey, ct),
                recentOnly: false, SapNoteCancellation.StillLiveRefusal, ct);
            return null;
        }
        catch (FiscalDocumentsUncheckedException)
        {
            return loadKey;
        }
        finally
        {
            ForgetTrackedRows();
        }
    }

    /// <summary>
    /// Depois da conferência gravada sem resposta: a carga Concluída recebe o aviso. O aviso de nota morta ainda
    /// pendente na carga (documento vivo com a nota cancelada no SAP) fica: é o mais importante. Falha ao gravar o aviso
    /// vai para o log e não sobe: a conferência já está gravada.
    /// </summary>
    public async Task AfterClosingAsync(Guid loadKey, CancellationToken ct = default)
    {
        ShipmentLoad? load = null;
        try
        {
            load = await context.ShipmentLoads.FirstOrDefaultAsync(l => l.Key == loadKey, ct);
            if (load is not { Status: ShipmentLoadStatus.Completed })
                return;

            if (load.FiscalAlert is not null && await SapNoteCancellation.FindLiveDeadNoteAsync(context, loadKey, ct) is not null)
                return;

            load.FiscalAlert = UncheckedAlert;
            load.FiscalAlertAt = clock.GetLocalNow().DateTime;
            await context.SaveChangesAsync(ct);
        }
        catch (Exception e)
        {
            logger?.LogWarning(e,
                "Conferência da carga {LoadKey} gravada sem resposta do SAP e do add-on, mas o aviso na carga não foi gravado.",
                loadKey);

            // O aviso que não gravou sai do rastreio: a próxima requisição do mesmo $batch (mesmo contexto) não tenta
            // gravá-lo de novo junto com o que for dela.
            if (load is not null)
                context.Entry(load).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// A consulta gravou em outro escopo: o que este contexto já rastreava (requisição anterior do mesmo $batch) ficou
    /// velho. Sem alteração pendente, o rastreio é limpo e tudo é relido do banco; com alteração (não acontece no
    /// controller, que grava a cada requisição), nada é descartado.
    /// </summary>
    private void ForgetTrackedRows()
    {
        if (!context.ChangeTracker.HasChanges())
            context.ChangeTracker.Clear();
        else
            logger?.LogWarning("Consulta na hora na conferência com alteração pendente no contexto: rastreio mantido.");
    }

    /// <summary>
    /// A carga que esta linha conclui ao ser encerrada; nulo quando não conclui. Cópia da regra de
    /// <see cref="ShipmentLoadsRecalculateInvoicedService.EvaluateClosureAsync"/> (com
    /// <see cref="ShipmentLoadsRecalculateInvoicedService.ResolveClosure"/>), sem rastreio e com esta linha já encerrada:
    /// carga Faturada ou Descarregada (o único ramo que a conferência leva a Concluída), nenhuma nota Normal Pendente e
    /// todas as outras linhas das notas Normais Confirmadas já encerradas. Mudou lá, muda aqui: o teste
    /// <c>Completed_load_rule_matches_the_recalculation</c> confere as duas nos mesmos dados.
    /// </summary>
    public async Task<Guid?> CompletedLoadAsync(Guid itemKey, CancellationToken ct = default)
    {
        var line = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key == itemKey)
            .Select(i => new
            {
                i.DeliveryStatus, i.SalesInvoice!.InvoiceType, i.SalesInvoice.InvoiceStatus, i.SalesInvoice.ShipmentLoadKey,
            })
            .FirstOrDefaultAsync(ct);

        if (line is not { DeliveryStatus: SalesInvoiceDeliveryStatus.Open, InvoiceType: SalesInvoiceType.Normal,
                InvoiceStatus: InvoiceStatus.Confirmed, ShipmentLoadKey: { } loadKey })
            return null;

        var status = await context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == loadKey)
            .Select(l => (ShipmentLoadStatus?)l.Status)
            .FirstOrDefaultAsync(ct);
        if (status is not (ShipmentLoadStatus.Invoiced or ShipmentLoadStatus.Discharged))
            return null;

        var pendingNormal = await context.SalesInvoices.AsNoTracking()
            .AnyAsync(i => i.ShipmentLoadKey == loadKey && i.InvoiceType == SalesInvoiceType.Normal
                           && i.InvoiceStatus == InvoiceStatus.Pending, ct);
        if (pendingNormal)
            return null;

        var otherOpenLine = await context.SalesInvoicesItems.AsNoTracking()
            .AnyAsync(i => i.Key != itemKey && i.SalesInvoice!.ShipmentLoadKey == loadKey
                           && i.SalesInvoice.InvoiceType == SalesInvoiceType.Normal
                           && i.SalesInvoice.InvoiceStatus == InvoiceStatus.Confirmed
                           && i.DeliveryStatus != SalesInvoiceDeliveryStatus.Closed, ct);

        return otherOpenLine ? null : loadKey;
    }
}
