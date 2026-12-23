using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>GAC-1226 ajustes fiscais, parte A, tarefa 1: tipos, chave e permissão.</summary>
public class FiscalAdjustmentModelTests
{
    private const string User = "maria";

    [Theory]
    [InlineData(SalesInvoiceType.Normal, false, false)]
    [InlineData(SalesInvoiceType.Return, false, true)]
    [InlineData(SalesInvoiceType.IcmsComplement, false, false)]
    [InlineData(SalesInvoiceType.Complement, true, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, true, true)]
    public void Type_helpers(SalesInvoiceType type, bool fiscalOnly, bool returnDocument)
    {
        Assert.Equal(fiscalOnly, type.IsFiscalOnly());
        Assert.Equal(returnDocument, type.IsReturnDocument());
    }

    [Fact]
    public void New_enum_values_are_stable()
    {
        Assert.Equal(3, (int)SalesInvoiceType.Complement);
        Assert.Equal(4, (int)SalesInvoiceType.FiscalReturn);
        Assert.Equal(2, (int)FiscalCoverageKind.Complement);
        Assert.Equal(3, (int)FiscalCoverageKind.FiscalReturn);
        Assert.Equal(4, (int)FiscalCoverageKind.AccountingAdjustment);
    }

    private sealed class AdminRole : IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(false);
        public Task<List<string>> GetAsync(string username) => Task.FromResult(new List<string>());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(roleCode == Roles.Admin);
    }

    private static FiscalCoverageSummaryService Service(FiscalCoverageSeed seed, IUserPermissions permissions)
    {
        var db = seed.NewDb();
        var erp = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), erp, permissions);
    }

    [Fact]
    public async Task Options_follow_the_key_and_the_new_permission()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var off = await Service(seed, new FakeUserPermissions()).OptionsAsync(User);
        Assert.False(off.AdjustmentsEnabled);
        Assert.False(off.CanManageAdjustments);

        var db = seed.NewDb();
        (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalAdjustmentsEnabled = true;
        await db.SaveChangesAsync();

        var on = await Service(seed, new FakeUserPermissions()).OptionsAsync(User);
        Assert.True(on.AdjustmentsEnabled);
        Assert.False(on.CanManageAdjustments);

        Assert.True((await Service(seed, new FakeUserPermissions(PermissionCodes.FiscalAdjustmentManage)).OptionsAsync(User)).CanManageAdjustments);
        Assert.True((await Service(seed, new AdminRole()).OptionsAsync(User)).CanManageAdjustments);
        // A permissão da cobertura não basta.
        Assert.False((await Service(seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage)).OptionsAsync(User)).CanManageAdjustments);
        Assert.False(await Service(seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage)).CanManageAdjustmentsAsync(User));
    }
}
