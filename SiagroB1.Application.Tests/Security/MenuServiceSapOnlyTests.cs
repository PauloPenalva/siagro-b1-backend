using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities.Common;
using SiagroB1.Infra.Context;
using SiagroB1.Security.Services;

namespace SiagroB1.Application.Tests.Security;

/// <summary>
/// GAC-1226: a tela "Integração SAP" só existe em SAPB1. O modelo de menu não tem marca "só SAP" (sem mudança de
/// esquema), então a regra fica no MenuService, ao lado do filtro StandaloneOnly.
/// </summary>
public class MenuServiceSapOnlyTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static async Task<List<string?>> ChildKeysAsync(string? erp)
    {
        var db = new CommonDbContext(new DbContextOptionsBuilder<CommonDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        db.UserProfiles.Add(new UserProfile { UserId = UserId, ProfileCode = "P1", CompanyCode = "0001" });
        db.ProfileRoles.Add(new ProfileRole { ProfileCode = "P1", RoleCode = "ADMIN" });
        db.MenuItems.AddRange(
            new MenuItem { Key = "registers", Title = "Cadastros", Order = 2 },
            new MenuItem { Key = "usages", Title = "Naturezas", Order = 13, ParentKey = "registers" },
            new MenuItem { Key = "sapIntegrationSettings", Title = "Integração SAP", Order = 20, ParentKey = "registers" });
        db.RolesMenus.AddRange(
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "registers" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "usages" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "sapIntegrationSettings" });
        await db.SaveChangesAsync();

        var menu = await new MenuService(db, TaxTestServices.Config(erp), new FakeCompanyContext("0001")).GetMenuAsync(UserId);
        return Assert.Single(menu.Navigation).Items!.Select(i => i.Key).Order().ToList();
    }

    [Fact]
    public async Task Sapb1_shows_the_sap_integration_item() =>
        Assert.Equal(["sapIntegrationSettings", "usages"], await ChildKeysAsync("SAPB1"));

    [Fact]
    public async Task Standalone_hides_the_sap_integration_item() =>
        Assert.Equal(["usages"], await ChildKeysAsync("STANDALONE"));

    [Fact]
    public async Task Missing_erp_key_hides_the_sap_integration_item() =>
        Assert.Equal(["usages"], await ChildKeysAsync(null));

    /// <summary>
    /// GAC-1226 parte A (E2E D3): "Ajustes fiscais de venda" é tela só do SAPB1. A migration semeia o item com
    /// StandaloneOnly = false em todos os bancos; quem o esconde fora do SAPB1 é a lista fixa do MenuService.
    /// </summary>
    private static async Task<List<string?>> SalesChildKeysAsync(string? erp)
    {
        var db = new CommonDbContext(new DbContextOptionsBuilder<CommonDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        db.UserProfiles.Add(new UserProfile { UserId = UserId, ProfileCode = "P1", CompanyCode = "0001" });
        db.ProfileRoles.Add(new ProfileRole { ProfileCode = "P1", RoleCode = "ADMIN" });
        db.MenuItems.AddRange(
            new MenuItem { Key = "sales", Title = "Vendas", Order = 3 },
            new MenuItem { Key = "salesInvoices", Title = "Documentos de saída", Order = 5, ParentKey = "sales" },
            new MenuItem { Key = "salesFiscalAdjustments", Title = "Ajustes fiscais de venda", Order = 17, ParentKey = "sales" });
        db.RolesMenus.AddRange(
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "sales" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "salesInvoices" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "salesFiscalAdjustments" });
        await db.SaveChangesAsync();

        var menu = await new MenuService(db, TaxTestServices.Config(erp), new FakeCompanyContext("0001")).GetMenuAsync(UserId);
        return Assert.Single(menu.Navigation).Items!.Select(i => i.Key).Order().ToList();
    }

    [Fact]
    public async Task Sapb1_shows_the_sales_fiscal_adjustments_item() =>
        Assert.Equal(["salesFiscalAdjustments", "salesInvoices"], await SalesChildKeysAsync("SAPB1"));

    [Theory]
    [InlineData("STANDALONE")]
    [InlineData(null)]
    public async Task Outside_sapb1_the_sales_fiscal_adjustments_item_is_hidden(string? erp) =>
        Assert.Equal(["salesInvoices"], await SalesChildKeysAsync(erp));

    /// <summary>GAC-1226 A2: a caixa "NF-e recebidas" do SAPB1 (a do STANDALONE é outra tela).</summary>
    private static async Task<List<string?>> PurchaseChildKeysAsync(string? erp)
    {
        var db = new CommonDbContext(new DbContextOptionsBuilder<CommonDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        db.UserProfiles.Add(new UserProfile { UserId = UserId, ProfileCode = "P1", CompanyCode = "0001" });
        db.ProfileRoles.Add(new ProfileRole { ProfileCode = "P1", RoleCode = "ADMIN" });
        db.MenuItems.AddRange(
            new MenuItem { Key = "purchases", Title = "Compras", Order = 4 },
            new MenuItem { Key = "purchaseInvoices", Title = "Documentos de Entrada", Order = 9, ParentKey = "purchases" },
            new MenuItem { Key = "sapReceivedDfes", Title = "NF-e recebidas", Order = 18, ParentKey = "purchases" });
        db.RolesMenus.AddRange(
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "purchases" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "purchaseInvoices" },
            new RoleMenu { RoleCode = "ADMIN", MenuItemKey = "sapReceivedDfes" });
        await db.SaveChangesAsync();

        var menu = await new MenuService(db, TaxTestServices.Config(erp), new FakeCompanyContext("0001")).GetMenuAsync(UserId);
        return Assert.Single(menu.Navigation).Items!.Select(i => i.Key).Order().ToList();
    }

    [Fact]
    public async Task Sapb1_shows_the_sap_received_dfes_item() =>
        Assert.Equal(["purchaseInvoices", "sapReceivedDfes"], await PurchaseChildKeysAsync("SAPB1"));

    [Theory]
    [InlineData("STANDALONE")]
    [InlineData(null)]
    public async Task Outside_sapb1_the_sap_received_dfes_item_is_hidden(string? erp) =>
        Assert.Equal(["purchaseInvoices"], await PurchaseChildKeysAsync(erp));
}
