using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>GAC-1226 cobertura de compra: a leitura das chaves só liga com SAPB1 + venda ligada + compra ligada + data.</summary>
public class PurchaseCoverageSettingsTests
{
    private static readonly DateTime Start = new(2026, 12, 1);

    private static AppDbContext Db(bool fiscal, bool purchase, DateTime? start, bool requireSameItem = true)
    {
        var context = new AppDbContext(TestDb.Options(Guid.NewGuid().ToString()));
        context.Set<SapIntegrationSettings>().Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = fiscal, PurchaseCoverageEnabled = purchase,
            PurchaseCoverageStartDate = start, CoverageRequireSameItem = requireSameItem,
        });
        context.SaveChanges();
        return context;
    }

    private static IConfiguration Erp(string? mode) =>
        new ConfigurationBuilder().AddInMemoryCollection(mode is null ? [] : new Dictionary<string, string?> { ["Erp"] = mode }).Build();

    [Fact]
    public void Standalone_reads_null_even_with_everything_on()
    {
        using var db = Db(true, true, Start);
        Assert.Null(PurchaseCoverageSettings.TryRead(db, isSapB1: false));
    }

    [Fact]
    public void Sales_coverage_off_reads_null()
    {
        using var db = Db(false, true, Start);
        Assert.Null(PurchaseCoverageSettings.TryRead(db, isSapB1: true));
    }

    [Fact]
    public void Purchase_coverage_off_reads_null()
    {
        using var db = Db(true, false, Start);
        Assert.Null(PurchaseCoverageSettings.TryRead(db, isSapB1: true));
    }

    [Fact]
    public void Missing_start_date_reads_null()
    {
        using var db = Db(true, true, null);
        Assert.Null(PurchaseCoverageSettings.TryRead(db, isSapB1: true));
    }

    [Fact]
    public void Everything_on_reads_the_date_without_time_and_the_same_item_flag()
    {
        using var db = Db(true, true, Start.AddHours(14), requireSameItem: false);

        var settings = PurchaseCoverageSettings.TryRead(db, isSapB1: true);

        Assert.Equal(new PurchaseCoverageSettings(Start, false), settings);
    }

    [Fact]
    public async Task Async_overloads_follow_the_same_rules()
    {
        using var on = Db(true, true, Start);
        using var off = Db(true, false, Start);

        Assert.Equal(new PurchaseCoverageSettings(Start, true), await PurchaseCoverageSettings.TryReadAsync(on, isSapB1: true));
        Assert.Null(await PurchaseCoverageSettings.TryReadAsync(off, isSapB1: true));
        Assert.Null(await PurchaseCoverageSettings.TryReadAsync(on, isSapB1: false));
        Assert.Equal(new PurchaseCoverageSettings(Start, true), await PurchaseCoverageSettings.TryReadAsync(on, Erp("SAPB1")));
        Assert.Null(await PurchaseCoverageSettings.TryReadAsync(on, Erp("STANDALONE")));
        Assert.Null(await PurchaseCoverageSettings.TryReadAsync(on, Erp(null)));
        Assert.Null(await PurchaseCoverageSettings.TryReadAsync(on, (IConfiguration?)null));
    }

    [Fact]
    public void Missing_settings_row_reads_null()
    {
        using var db = new AppDbContext(TestDb.Options(Guid.NewGuid().ToString()));
        Assert.Null(PurchaseCoverageSettings.TryRead(db, isSapB1: true));
    }

    [Fact]
    public async Task Carries_the_future_delivery_default_usages()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SapIntegrationSettings.Add(new SiagroB1.Domain.Entities.SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = true, PurchaseCoverageStartDate = Start,
            FutureDeliveryMotherUsageCode = 101, FutureDeliveryRemittanceUsageCode = 102,
        });
        await db.SaveChangesAsync();

        var settings = await PurchaseCoverageSettings.TryReadAsync(db.Context, isSapB1: true);

        Assert.Equal((101, 102), (settings!.MotherUsageCode, settings.RemittanceUsageCode));
    }
}
