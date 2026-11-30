using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.Nfe;
using SiagroB1.Web.Extensions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226: o "Cancelar NF-e" do documento de saída sempre resolve um <see cref="ISalesInvoiceNfeCanceller"/> — SEFAZ no
/// STANDALONE, TaxPlus no SAPB1 com a API, e uma recusa clara no SAPB1 sem ela.
/// </summary>
public class SalesInvoiceNfeCancellerRegistrationTests
{
    private static IConfiguration Config(string? addon, string? sapFiscalAddonDb = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SAPB1:FiscalAddon"] = addon,
            ["SAPB1:CompanyDB"] = "SBO_X",
            ["SAPB1:TaxPlusApi:Url"] = "http://taxplus.local:5000",
            ["SAPB1:TaxPlusApi:Token"] = "tok-secreto",
            ["ConnectionStrings:SapFiscalAddonDB"] = sapFiscalAddonDb,
            // I3 (revisão final): em TaxPlusApi a subida confere SAPB1:CompanyDB com o banco do SapDB.
            ["ConnectionStrings:SapDB"] = "Server=x;Database=SBO_X",
        }).Build();

    private static Type? Canceller(IServiceCollection services) =>
        services.Single(d => d.ServiceType == typeof(ISalesInvoiceNfeCanceller)).ImplementationType;

    [Fact]
    public void Standalone_registers_the_sefaz_canceller()
    {
        Assert.Equal(typeof(SefazSalesInvoiceNfeCanceller), Canceller(new ServiceCollection().AddStandAloneServices()));
    }

    [Fact]
    public void Sapb1_with_the_taxplus_api_registers_the_sap_cancel_service()
    {
        var services = new ServiceCollection().AddSapFiscalAddon(Config("TaxPlusApi"));

        Assert.Equal(typeof(SapSalesInvoiceCancelService), Canceller(services));
        // A rotina resolve o serviço pela classe concreta (opcional: só existe neste modo).
        Assert.Contains(services, d => d.ServiceType == typeof(SapSalesInvoiceCancelService));
    }

    [Theory]
    [InlineData("InvOne", "Server=x;Database=y")]
    [InlineData("InvOne", null)]
    [InlineData(null, null)]
    public void Sapb1_without_the_taxplus_api_registers_the_refusing_canceller(string? addon, string? connection)
    {
        var services = new ServiceCollection().AddSapFiscalAddon(Config(addon, connection));

        Assert.Equal(typeof(UnavailableSalesInvoiceNfeCanceller), Canceller(services));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(SapSalesInvoiceCancelService));
    }

    [Fact]
    public async Task Refusing_canceller_explains_how_to_cancel()
    {
        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            new UnavailableSalesInvoiceNfeCanceller().CancelAsync(Guid.NewGuid(), "justificativa qualquer", "tester"));

        Assert.Equal("O cancelamento pelo Siagro exige a API do TaxPlus configurada. Cancele a NF-e e a nota no SAP.",
            ex.Message);
    }

    private sealed class RecordingCanceller : ISalesInvoiceNfeCanceller
    {
        public List<(Guid Key, string? Justification, string User)> Calls { get; } = [];

        public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName)
        {
            Calls.Add((key, justification, userName));
            return Task.FromResult(new NfeIssueOutcomeDto { NfeStatus = NfeStatus.Cancelled });
        }
    }

    [Fact]
    public async Task Controller_delegates_to_the_canceller_of_the_mode()
    {
        var canceller = new RecordingCanceller();
        var controller = new SalesInvoicesCancelNfeController(canceller)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var key = Guid.NewGuid();

        var result = await controller.PostAsync(new ODataActionParameters
        {
            ["Key"] = key, ["Justification"] = "Pedido cancelado pelo cliente",
        });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal([(key, (string?)"Pedido cancelado pelo cliente", "Unknown")], canceller.Calls);
    }
}
