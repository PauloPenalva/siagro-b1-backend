using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>GAC-1226 A2: leitura da caixa de NF-e recebidas do SAP e o estado da cópia.</summary>
public class SapReceivedDfesQueryServiceTests
{
    private readonly IUnitOfWork _db = TestDb.CreateUnitOfWork();

    private SapReceivedDfesQueryService Service(string erp = "SAPB1") => new(_db, TestConfiguration.Erp(erp));

    private async Task SeedSettingsAsync(bool purchase = true)
    {
        _db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = purchase,
            PurchaseCoverageStartDate = new DateTime(2026, 12, 1),
        });
        await _db.SaveChangesAsync();
    }

    private async Task SeedRowAsync(long number, ReceivedDfeSource source = ReceivedDfeSource.SapAddon,
        DfeManifestationStatus manifestation = DfeManifestationStatus.Confirmed,
        DfeInvoiceSituation situation = DfeInvoiceSituation.Authorized)
    {
        _db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = number.ToString().PadLeft(44, '0'), Number = (int)number, Source = source,
            ManifestationStatus = manifestation, Situation = situation, CreatedAt = DateTimeOffset.Now,
        });
        await _db.SaveChangesAsync();
    }

    private async Task<List<int?>> NumbersAsync(IQueryable<ReceivedDfe> query) =>
        await query.OrderBy(x => x.Number).Select(x => x.Number).ToListAsync();

    [Fact]
    public async Task Lists_only_confirmed_addon_rows()
    {
        await SeedSettingsAsync();
        await SeedRowAsync(1);
        await SeedRowAsync(2, manifestation: DfeManifestationStatus.None);
        await SeedRowAsync(3, ReceivedDfeSource.Sefaz);
        await SeedRowAsync(4, manifestation: DfeManifestationStatus.Acknowledged);

        Assert.Equal([1], await NumbersAsync(Service().Query()));
    }

    [Fact]
    public async Task Cancelled_rows_are_listed_and_filterable_by_situation()
    {
        await SeedSettingsAsync();
        await SeedRowAsync(1);
        await SeedRowAsync(2, situation: DfeInvoiceSituation.Cancelled);

        Assert.Equal([1, 2], await NumbersAsync(Service().Query()));
        Assert.Equal([2], await NumbersAsync(Service().Query().Where(x => x.Situation == DfeInvoiceSituation.Cancelled)));
    }

    [Theory]
    [InlineData(false, "SAPB1")]
    [InlineData(true, "STANDALONE")]
    public async Task Empty_with_key_off(bool purchase, string erp)
    {
        await SeedSettingsAsync(purchase);
        await SeedRowAsync(1);

        Assert.Empty(await NumbersAsync(Service(erp).Query()));
        Assert.False((await Service(erp).StatusAsync()).Enabled);
    }

    [Fact]
    public async Task Status_reports_last_error()
    {
        await SeedSettingsAsync();
        var run = new DateTime(2026, 12, 26, 10, 0, 0);
        var success = run.AddMinutes(-10);
        _db.Context.SapReceivedDocumentSyncStates.Add(new SapReceivedDocumentSyncState
        {
            LastRunAt = run, LastSuccessAt = success, LastError = "Falhou.",
        });
        _db.Context.SapAddonCompanies.AddRange(
            new SapAddonCompany { CompanyId = 1, BranchCode = "01" },
            new SapAddonCompany { CompanyId = 2 },
            new SapAddonCompany { CompanyId = 3 });
        await _db.SaveChangesAsync();

        Assert.Equal(new SapReceivedDfeSyncStatusDto(true, run, success, "Falhou.", 2), await Service().StatusAsync());
    }

    [Fact]
    public async Task Status_before_the_first_run_is_empty()
    {
        await SeedSettingsAsync();

        Assert.Equal(new SapReceivedDfeSyncStatusDto(true, null, null, null, 0), await Service().StatusAsync());
    }
}
