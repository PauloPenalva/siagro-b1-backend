using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Recuperação da cobertura fiscal (GAC-1226, revisão final B1). O interceptor só age no que muda na gravação: o documento
/// confirmado antes de a cobertura ser ligada, e a NF autorizada enquanto ela estava desligada, ficariam sem vínculo (ou com
/// o vínculo Pending) para sempre. Aqui se faz, para eles, o que o interceptor teria feito: <see cref="FiscalCoverageLinkSync.Apply"/>,
/// que é idempotente e respeita o item estornado à mão.
/// <para>Candidatos: documento Normal ou Devolução confirmado, de data a partir do início, vivo e com NF, que não tem vínculo
/// nenhum (documento com histórico de vínculos não é "sem vínculo") e tem alocação de entrega; ou que tem vínculo Pending
/// com a NF já valendo.</para>
/// Roda ao ligar a cobertura (ou mudar a data de início) e no fim de cada rodada da sincronização com o SAP. Lotes
/// pequenos, cada um com a própria gravação; o lote que falha é refeito documento a documento, e o documento que falha (ou
/// que tem produto sem fator de kg) vai para o log e fica para a próxima rodada. Com a cobertura desligada, nada.
/// </summary>
public class FiscalCoverageBackfillService(AppDbContext context, ILogger<FiscalCoverageBackfillService>? logger = null)
{
    private const int SettingsKey = 1;
    public const int BatchSize = 50;

    /// <returns>Quantos vínculos foram criados ou ativados.</returns>
    public async Task<int> ExecuteAsync(CancellationToken ct = default)
    {
        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate })
            .FirstOrDefaultAsync(ct);
        if (settings is not { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } start })
            return 0;

        var startDate = start.Date;
        var keys = await Candidates(context, startDate).ToListAsync(ct);
        var changed = 0;

        foreach (var batch in keys.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            if (await TryApplyAsync(batch, startDate, ct) is { } count)
            {
                changed += count;
                continue;
            }

            // Um documento derrubou o lote: cada um na própria gravação, para os outros seguirem.
            foreach (var key in batch)
                changed += await TryApplyAsync([key], startDate, ct) ?? 0;
        }

        return changed;
    }

    /// <returns>Vínculos criados ou ativados; nulo quando a gravação falhou (já registrado no log).</returns>
    private async Task<int?> TryApplyAsync(Guid[] keys, DateTime startDate, CancellationToken ct)
    {
        try
        {
            FiscalCoverageLinkSync.Apply(context, keys, startDate, FiscalCoverageLinkSync.SystemUserName,
                onMissingKgFactor: (invoiceKey, message) => logger?.LogWarning(
                    "Cobertura fiscal: documento de saída {Key} sem vínculo recuperado. {Reason}", invoiceKey, message));
            var count = context.ChangeTracker.Entries<Domain.Entities.FiscalCoverageLink>()
                .Count(e => e.State is EntityState.Added or EntityState.Modified);
            await context.SaveChangesAsync(ct);
            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (keys.Length == 1)
                logger?.LogError(e, "Cobertura fiscal: falha ao recuperar os vínculos do documento de saída {Key}; a próxima rodada tenta de novo.",
                    keys[0]);
            return null;
        }
        finally
        {
            // Lote seguinte com o change tracker limpo: o que falhou não vai junto, e a memória não cresce.
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>Documentos que precisam do <see cref="FiscalCoverageLinkSync.Apply"/>. Só leitura; traduz no SQL Server.</summary>
    internal static IQueryable<Guid> Candidates(AppDbContext context, DateTime startDate)
    {
        var links = context.FiscalCoverageLinks.AsNoTracking();
        var allocations = context.SalesContractsAllocations.AsNoTracking();

        return context.SalesInvoices.AsNoTracking()
            // Os vivos de FiscalCoverageRules.StateOf (Pending ou Active): o resto nunca gera vínculo.
            .Where(i => (i.InvoiceType == SalesInvoiceType.Normal || i.InvoiceType == SalesInvoiceType.Return)
                        && i.InvoiceDate >= startDate
                        && (i.InvoiceStatus == InvoiceStatus.Confirmed || i.InvoiceStatus == InvoiceStatus.Returned)
                        && i.NfeStatus != NfeStatus.Cancelled
                        && i.SapNoteCancelledAt == null
                        && !i.WithoutTaxDocument
                        && i.TaxDocumentKind != TaxDocumentKind.Other)
            .Where(i =>
                // Nunca teve vínculo e tem entrega no contrato (sem alocação, o Apply não teria o que criar).
                (!links.Any(l => l.SalesInvoiceItemKey != null && l.SalesInvoiceItem!.SalesInvoiceKey == i.Key)
                 && i.Items.Any(it => allocations.Any(a => a.SalesInvoiceItemKey == it.Key
                                                           && a.Origin != SalesContractAllocationOrigin.FiscalAdjustment)))
                // Vínculo Pending com a NF já valendo (a NF foi autorizada ou conferida com a cobertura desligada).
                || ((i.NfeStatus == NfeStatus.Authorized
                     || i.FiscalKeyVerifiedAt != null
                     || (i.InvoiceType == SalesInvoiceType.Return && i.TaxDocumentIssuedByThirdParty
                         && i.TaxDocumentNumber != null && i.TaxDocumentNumber.Trim() != ""))
                    && links.Any(l => l.Status == FiscalCoverageStatus.Pending && l.SalesInvoiceItemKey != null
                                                     && l.SalesInvoiceItem!.SalesInvoiceKey == i.Key)))
            .OrderBy(i => i.InvoiceDate)
            .Select(i => i.Key);
    }
}
