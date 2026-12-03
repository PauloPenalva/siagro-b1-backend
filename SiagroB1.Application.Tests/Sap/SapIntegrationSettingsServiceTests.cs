using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>GAC-1226 fatia 4: grupos de produtor rural na configuração da integração SAP.</summary>
public class SapIntegrationSettingsServiceTests
{
    private static SapIntegrationSettingsModel Model(string? groups) =>
        new() { InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15, RuralProducerGroupCodes = groups };

    [Fact]
    public async Task Save_normalizes_the_group_codes()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        var saved = await service.SaveAsync(Model("114, 112,113,112"));

        Assert.Equal("112,113,114", saved.RuralProducerGroupCodes);
    }

    [Fact]
    public async Task Save_refuses_a_non_numeric_group()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(Model("abc")));
        Assert.Equal("Informe os grupos de produtor rural pelos códigos do SAP.", e.Message);
    }

    [Fact]
    public async Task Save_without_the_field_keeps_the_stored_groups()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        await service.SaveAsync(Model("112"));

        var saved = await service.SaveAsync(Model(null));

        Assert.Equal("112", saved.RuralProducerGroupCodes);
    }

    [Fact]
    public async Task Get_without_a_row_has_no_groups()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        Assert.Null((await service.GetAsync()).RuralProducerGroupCodes);
    }

    [Fact]
    public void ParseGroupCodes_ignores_what_is_not_a_number() =>
        Assert.Equal(new HashSet<short> { 112, 113 }, SapIntegrationSettingsService.ParseGroupCodes("112,113,x"));
}
