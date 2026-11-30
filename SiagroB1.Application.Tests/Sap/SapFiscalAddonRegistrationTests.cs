using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Web.Extensions;

namespace SiagroB1.Application.Tests.Sap;

public class SapFiscalAddonRegistrationTests
{
    private static IConfiguration Config(string? addon, string? token = "tok-secreto", string? url = "http://taxplus.local:5000",
        string? sapFiscalAddonDb = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["SAPB1:FiscalAddon"] = addon,
            ["SAPB1:CompanyDB"] = "SBO_X",
            ["SAPB1:TaxPlusApi:Url"] = url,
            ["SAPB1:TaxPlusApi:Token"] = token,
            ["ConnectionStrings:SapFiscalAddonDB"] = sapFiscalAddonDb,
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static Type? SourceImplementation(IServiceCollection services) =>
        services.Single(d => d.ServiceType == typeof(ISapFiscalDocumentSource)).ImplementationType;

    [Theory]
    [InlineData("TaxPlusApi")]
    [InlineData("taxplusapi")]
    public void TaxPlusApi_complete_registers_the_taxplus_source(string addon)
    {
        var services = new ServiceCollection();

        services.AddSapFiscalAddon(Config(addon));

        Assert.Equal(typeof(TaxPlusApiFiscalDocumentSource), SourceImplementation(services));
        Assert.Contains(services, d => d.ServiceType == typeof(TaxPlusBatchResolver));
        Assert.Contains(services, d => d.ServiceType == typeof(ITaxPlusApiClient));
    }

    [Fact]
    public void TaxPlusApi_without_token_throws_naming_the_key_but_not_secrets()
    {
        var ex = Assert.Throws<DefaultException>(() =>
            new ServiceCollection().AddSapFiscalAddon(Config("TaxPlusApi", token: " ")));

        Assert.Equal("A API do TaxPlus não está configurada. Falta preencher: SAPB1:TaxPlusApi:Token.", ex.Message);
    }

    [Fact]
    public void InvOne_with_connection_string_registers_the_invone_source_and_context()
    {
        var services = new ServiceCollection();

        services.AddSapFiscalAddon(Config("InvOne", sapFiscalAddonDb: "Server=x;Database=y"));

        Assert.Equal(typeof(InvOneFiscalDocumentSource), SourceImplementation(services));
        Assert.Contains(services, d => d.ServiceType == typeof(InvOneDbContext));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("InvOne")] // sem connection string
    public void Other_values_register_the_null_source(string? addon)
    {
        var services = new ServiceCollection();

        services.AddSapFiscalAddon(Config(addon));

        Assert.Equal(typeof(NullSapFiscalDocumentSource), SourceImplementation(services));
    }
}
