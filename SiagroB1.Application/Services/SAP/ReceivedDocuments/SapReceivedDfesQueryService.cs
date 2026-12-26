using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Estado da cópia das NF-e recebidas do add-on. <c>UnmappedCompanies</c> são as empresas do add-on ainda sem filial: os
/// documentos delas não entram na caixa.
/// </summary>
public sealed record SapReceivedDfeSyncStatusDto(
    bool Enabled, DateTime? LastRunAt, DateTime? LastSuccessAt, string? LastError, int UnmappedCompanies);

/// <summary>
/// Caixa "NF-e recebidas" do SAPB1 (GAC-1226 A2), somente leitura: as NF-e copiadas do add-on fiscal que já têm a
/// confirmação da operação, inclusive as canceladas depois. Com a cobertura de compra desligada a caixa vem vazia.
/// </summary>
public class SapReceivedDfesQueryService(IUnitOfWork db, IConfiguration configuration)
{
    public IQueryable<ReceivedDfe> Query()
    {
        var rows = db.Context.ReceivedDfes.AsNoTracking();

        // Síncrono porque o OData compõe sobre o IQueryable; vazio continua sendo um IQueryable do EF.
        return PurchaseCoverageSettings.TryRead(db.Context, ErpMode.IsSapB1(configuration)) is null
            ? rows.Where(_ => false)
            : rows.Where(x => x.Source == ReceivedDfeSource.SapAddon
                              && x.ManifestationStatus == DfeManifestationStatus.Confirmed);
    }

    /// <summary>Recusa a ação da caixa com a cobertura de compra desligada.</summary>
    public async Task EnsureEnabledAsync(CancellationToken ct = default)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(db.Context, ErpMode.IsSapB1(configuration), ct) is null)
            throw new DefaultException(FiscalCoverageManualGuard.DisabledMessage);
    }

    public async Task<SapReceivedDfeSyncStatusDto> StatusAsync(CancellationToken ct = default)
    {
        var enabled = await PurchaseCoverageSettings.TryReadAsync(db.Context, ErpMode.IsSapB1(configuration), ct) is not null;
        var state = await db.Context.SapReceivedDocumentSyncStates.AsNoTracking().FirstOrDefaultAsync(s => s.Key == 1, ct);
        var unmapped = await db.Context.SapAddonCompanies.CountAsync(c => c.BranchCode == null, ct);

        return new SapReceivedDfeSyncStatusDto(enabled, state?.LastRunAt, state?.LastSuccessAt, state?.LastError, unmapped);
    }
}
