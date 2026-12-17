using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// GAC-1226 §8: encerrar a conferência que CONCLUI a carga consulta antes as notas vivas dela no SAP e no add-on fiscal.
/// Nota achada cancelada: a conferência para com o aviso (o cancelamento já foi aplicado). Sem resposta: a conferência
/// segue e, se a carga ficou Concluída, ela recebe o aviso <see cref="UncheckedAlert"/>. Sem a consulta registrada
/// (STANDALONE) ou com a cobertura desligada, nada.
/// </summary>
/// <remarks>
/// Chamado pelo controller da linha ANTES de carregar a linha do PATCH: a consulta grava em escopo próprio, e a linha,
/// o documento e a carga são lidos depois dela. "Conclui a carga" é a regra de <c>EvaluateClosureAsync</c> com esta linha
/// já encerrada: carga Faturada ou Descarregada (o único ramo que a conferência leva a Concluída), nenhuma nota Normal
/// Pendente e todas as outras linhas das notas Normais Confirmadas já encerradas. Várias linhas encerradas num $batch: as
/// requisições correm uma depois da outra e só a última conclui, então só ela consulta.
/// </remarks>
public class ShipmentLoadsDeliveryClosingCheckService(AppDbContext context, TimeProvider clock,
    IFiscalDocumentLiveCheck? liveCheck = null)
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
                recentOnly: false, ct);
            return null;
        }
        catch (FiscalDocumentsUncheckedException)
        {
            return loadKey;
        }
    }

    /// <summary>
    /// Depois da conferência gravada sem resposta: a carga Concluída recebe o aviso. O aviso de nota morta ainda
    /// pendente na carga (documento vivo com a nota cancelada no SAP) fica: é o mais importante.
    /// </summary>
    public async Task AfterClosingAsync(Guid loadKey, CancellationToken ct = default)
    {
        var load = await context.ShipmentLoads.FirstOrDefaultAsync(l => l.Key == loadKey, ct);
        if (load is not { Status: ShipmentLoadStatus.Completed })
            return;

        if (load.FiscalAlert is not null && await SapNoteCancellation.FindLiveDeadNoteAsync(context, loadKey) is not null)
            return;

        load.FiscalAlert = UncheckedAlert;
        load.FiscalAlertAt = clock.GetLocalNow().DateTime;
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A conferência já está gravada: outra edição da carga no meio só leva o aviso, nunca a conferência.
        }
    }

    /// <summary>A carga que esta linha conclui ao ser encerrada; nulo quando não conclui.</summary>
    private async Task<Guid?> CompletedLoadAsync(Guid itemKey, CancellationToken ct)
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
