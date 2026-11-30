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
        string? sapFiscalAddonDb = null, string? sapDb = "Server=x;Database=SBO_X;User Id=u;Password=senha-secreta")
    {
        var values = new Dictionary<string, string?>
        {
            ["SAPB1:FiscalAddon"] = addon,
            ["SAPB1:CompanyDB"] = "SBO_X",
            ["SAPB1:TaxPlusApi:Url"] = url,
            ["SAPB1:TaxPlusApi:Token"] = token,
            ["ConnectionStrings:SapFiscalAddonDB"] = sapFiscalAddonDb,
            // I3 (revisão final): em TaxPlusApi a subida confere SAPB1:CompanyDB com o banco do SapDB.
            ["ConnectionStrings:SapDB"] = sapDb,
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

    // ---------- I3 (revisão final): guarda de ambiente na subida ----------

    [Fact]
    public void I3_TaxPlusApi_with_company_db_different_from_the_sapdb_database_refuses_to_start()
    {
        var ex = Assert.Throws<DefaultException>(() => new ServiceCollection().AddSapFiscalAddon(
            Config("TaxPlusApi", sapDb: "Server=x;Database=SBO_PRODUCAO;User Id=u;Password=senha-secreta")));

        Assert.Contains("SAPB1:CompanyDB", ex.Message);
        Assert.Contains("ConnectionStrings:SapDB", ex.Message);
        Assert.DoesNotContain("senha-secreta", ex.Message);
        Assert.DoesNotContain("tok-secreto", ex.Message);
        Assert.DoesNotContain("Server=", ex.Message);
    }

    [Theory]
    [InlineData("Server=x;User Id=u;Password=senha-secreta")]
    [InlineData(null)]
    public void I3_TaxPlusApi_without_a_database_in_sapdb_refuses_to_start(string? sapDb)
    {
        var ex = Assert.Throws<DefaultException>(() =>
            new ServiceCollection().AddSapFiscalAddon(Config("TaxPlusApi", sapDb: sapDb)));

        Assert.Contains("ConnectionStrings:SapDB", ex.Message);
        Assert.DoesNotContain("senha-secreta", ex.Message);
    }

    [Fact]
    public void I3_TaxPlusApi_compares_the_database_names_ignoring_case()
    {
        var services = new ServiceCollection();

        services.AddSapFiscalAddon(Config("TaxPlusApi", sapDb: "Server=x;Database=sbo_x;User Id=u;Password=p"));

        Assert.Equal(typeof(TaxPlusApiFiscalDocumentSource), SourceImplementation(services));
    }

    [Fact]
    public void I3_InvOne_does_not_check_the_sapdb_database()
    {
        var services = new ServiceCollection();

        services.AddSapFiscalAddon(Config("InvOne", sapFiscalAddonDb: "Server=x;Database=y", sapDb: null));

        Assert.Equal(typeof(InvOneFiscalDocumentSource), SourceImplementation(services));
    }
}
