using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Web.Actions.Nfe;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Nfe;

/// <summary>GAC-1226 fatia 4 (Task 8): a porta de emissão do documento de entrada e o "Emitir NF-e" que a usa.</summary>
public class PurchaseInvoiceNfeIssuerTests
{
    private sealed class RecordingIssuer(bool requiresSeries) : IPurchaseInvoiceNfeIssuer
    {
        public bool RequiresSeries => requiresSeries;
        public List<(Guid Key, string User, int? Series)> Calls { get; } = [];

        public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series)
        {
            Calls.Add((key, userName, series));
            return Task.FromResult(new NfeIssueOutcomeDto { NfeStatus = NfeStatus.Authorized });
        }
    }

    private static PurchaseInvoicesIssueNfeController Controller(IPurchaseInvoiceNfeIssuer issuer) =>
        new(issuer) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    /// <summary>
    /// Sem isso o binder do OData entrega <c>parameters == null</c> quando o corpo omite a série (contra-nota do SAP) e o
    /// controller recusa antes de perguntar ao emissor se a série é necessária.
    /// </summary>
    [Fact]
    public void Edm_declares_the_series_parameter_as_optional()
    {
        var builder = new ODataConventionModelBuilder { Namespace = "SIAGROB1" };
        builder.ConfigureODataEntities();
        var action = builder.GetEdmModel().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "PurchaseInvoicesIssueNfe");

        Assert.IsType<EdmOptionalParameter>(action.Parameters.Single(p => p.Name == "Series"));
    }

    [Fact]
    public async Task Without_required_series_the_body_may_omit_it()
    {
        var issuer = new RecordingIssuer(requiresSeries: false);
        var key = Guid.NewGuid();

        var result = await Controller(issuer).PostAsync(new ODataActionParameters { ["Key"] = key });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal([(key, "Unknown", (int?)null)], issuer.Calls);
    }

    [Fact]
    public async Task With_required_series_a_body_without_it_is_refused()
    {
        var issuer = new RecordingIssuer(requiresSeries: true);

        var result = await Controller(issuer).PostAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() });

        Assert.Equal("Parâmetros obrigatórios: Key, Series.", Assert.IsType<BadRequestODataResult>(result).Error.Message);
        Assert.Empty(issuer.Calls);
    }

    [Fact]
    public async Task With_required_series_it_is_passed_on()
    {
        var issuer = new RecordingIssuer(requiresSeries: true);
        var key = Guid.NewGuid();

        var result = await Controller(issuer).PostAsync(new ODataActionParameters { ["Key"] = key, ["Series"] = 300 });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal([(key, "Unknown", (int?)300)], issuer.Calls);
    }

    [Fact]
    public async Task Missing_key_is_refused()
    {
        var result = await Controller(new RecordingIssuer(false)).PostAsync(new ODataActionParameters());

        Assert.IsType<BadRequestODataResult>(result);
    }

    [Fact]
    public async Task Sefaz_issuer_delegates_to_the_issue_service_with_the_series()
    {
        var scenario = await PurchaseNfeTestSeed.SeedAsync();
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(key => FakeNfeSefazClient.Authorized(key));
        var reservation = new FakeNfeNumberReservationService();
        var issuer = new SefazPurchaseInvoiceNfeIssuer(
            PurchaseInvoicesNfeIssueServiceTests.Issue(scenario, sefaz, reservation));

        var outcome = await issuer.IssueAsync(scenario.InvoiceKey, "tester", 300);

        Assert.True(issuer.RequiresSeries);
        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal([300], reservation.ReservedSeries);
    }
}
