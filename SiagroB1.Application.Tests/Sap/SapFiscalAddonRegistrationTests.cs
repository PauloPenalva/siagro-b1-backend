using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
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

    // ---------- revisão da leva final: o grafo de DI do add-on monta de verdade ----------

    /// <summary>
    /// Provider com validação de escopo: AddSapFiscalAddon mais, de mentira ou em memória, só o que ele não registra (os
    /// DbContexts, logging, relógio, empresa, a Service Layer e as opções dela, o registro de pedidos, a trava de emissão
    /// e o cancelamento do documento com as dependências dele). Nada fala com rede ou banco: só a montagem é exercitada.
    /// </summary>
    private static ServiceProvider BuildProvider(IConfiguration configuration)
    {
        var dbName = $"addon-di-{Guid.NewGuid()}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddScoped(_ => new AppDbContext(TestDb.Options(dbName)));
        services.AddScoped<SapErpDbContext>(_ => SapLookupTestContext.Create());
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddSingleton<ISapServiceLayerClient>(new FakeSapServiceLayerClient());
        services.AddSingleton(new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false,
            "SBO_X"));
        services.AddScoped<SapDocumentRequestLog>();
        services.AddSingleton<NfeNumberReservationService>(new FakeNfeNumberReservationService());
        services.AddScoped<ShipmentLoadsMovementLogService>();
        services.AddScoped<ShipmentLoadsBalanceHookService>();
        services.AddScoped<SalesShipmentReleasesRecalculateShippedService>();
        services.AddScoped<SalesContractsAllocationDeleteForInvoiceService>();
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddScoped<SalesInvoicesCancelService>();
        services.AddScoped<SalesInvoicesChangeLogService>();
        // Task 14: o cancelamento do Documento de Entrada que o "Cancelar NF-e" da contra-nota usa depois da NF-e.
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<IUnitOfWork>();
            return new PurchaseInvoicesCancelService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()));
        });

        services.AddSapFiscalAddon(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public void TaxPlusApi_services_resolve_from_the_container()
    {
        using var provider = BuildProvider(Config("TaxPlusApi"));
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapSalesInvoiceFiscalFilesService>());
        Assert.IsType<TaxPlusApiFiscalDocumentSource>(scope.ServiceProvider.GetRequiredService<ISapFiscalDocumentSource>());
        Assert.IsType<SapSalesInvoiceCancelService>(scope.ServiceProvider.GetRequiredService<ISalesInvoiceNfeCanceller>());
    }

    [Theory]
    [InlineData("InvOne", "Server=x;Database=y", typeof(InvOneFiscalDocumentSource))]
    [InlineData(null, null, typeof(NullSapFiscalDocumentSource))]
    public void Other_addons_resolve_the_source_and_the_refusing_canceller(string? addon, string? addonDb, Type source)
    {
        using var provider = BuildProvider(Config(addon, sapFiscalAddonDb: addonDb));
        using var scope = provider.CreateScope();

        Assert.IsType(source, scope.ServiceProvider.GetRequiredService<ISapFiscalDocumentSource>());
        Assert.IsType<UnavailableSalesInvoiceNfeCanceller>(scope.ServiceProvider.GetRequiredService<ISalesInvoiceNfeCanceller>());
    }

    // ---------- Task 14: "Cancelar NF-e" da contra-nota ----------

    private static Type? PurchaseCanceller(IServiceCollection services) =>
        services.Single(d => d.ServiceType == typeof(IPurchaseInvoiceNfeCanceller)).ImplementationType;

    [Fact]
    public void TaxPlusApi_resolves_the_sap_purchase_cancel_service()
    {
        using var provider = BuildProvider(Config("TaxPlusApi"));
        using var scope = provider.CreateScope();

        Assert.IsType<SapPurchaseInvoiceCancelService>(
            scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceNfeCanceller>());
        // A rodada o resolve pela classe concreta (opcional: só existe neste modo).
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapPurchaseInvoiceCancelService>());
    }

    [Theory]
    [InlineData("InvOne", "Server=x;Database=y")]
    [InlineData("InvOne", null)]
    [InlineData(null, null)]
    public void Other_addons_resolve_the_refusing_purchase_canceller(string? addon, string? addonDb)
    {
        using var provider = BuildProvider(Config(addon, sapFiscalAddonDb: addonDb));
        using var scope = provider.CreateScope();

        Assert.IsType<UnavailablePurchaseInvoiceNfeCanceller>(
            scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceNfeCanceller>());
        Assert.Null(scope.ServiceProvider.GetService<SapPurchaseInvoiceCancelService>());
    }

    // ---------- Task 11 (fatia 5): arquivos fiscais da contra-nota e da devolução de compra ----------

    [Fact]
    public void TaxPlusApi_resolves_the_sap_purchase_fiscal_files_service()
    {
        using var provider = BuildProvider(Config("TaxPlusApi"));
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapPurchaseInvoiceFiscalFilesService>());
    }

    [Theory]
    [InlineData("InvOne", "Server=x;Database=y")]
    [InlineData(null, null)]
    public void Other_addons_have_no_sap_purchase_fiscal_files_service(string? addon, string? addonDb)
    {
        using var provider = BuildProvider(Config(addon, sapFiscalAddonDb: addonDb));
        using var scope = provider.CreateScope();

        // Sem o serviço, os controllers seguem o fluxo STANDALONE (XML/DANFE do próprio Siagro).
        Assert.Null(scope.ServiceProvider.GetService<SapPurchaseInvoiceFiscalFilesService>());
    }

    [Fact]
    public void Standalone_registers_the_sefaz_purchase_canceller()
    {
        Assert.Equal(typeof(SefazPurchaseInvoiceNfeCanceller), PurchaseCanceller(new ServiceCollection().AddStandAloneServices()));
    }
}
