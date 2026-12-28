using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Application.Interfaces;
using SiagroB1.Domain.Enums;
using SiagroB1.Web.Actions.PurchaseCoverage;
using SiagroB1.Web.ODataConfig;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>As quatro ações da entrega futura pela URL real, com o EDM do serviço: rota, permissão, corpo ausente e recusas.</summary>
public class PurchaseFutureDeliveryActionsEndpointTests
{
    private const string Mark = "PurchaseInvoicesMarkAsFutureDeliveryMother";
    private const string Close = "PurchaseInvoicesCloseFutureDeliveryRemittances";
    private const string Reopen = "PurchaseInvoicesReopenFutureDeliveryRemittances";
    private const string SetMother = "PurchaseInvoicesSetFutureDeliveryMother";

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(Seed seed, bool allowed = true)
    {
        seed.Db.Context.ChangeTracker.Clear();
        var configuration = TestConfiguration.Erp(seed.Erp);
        var permissions = allowed ? new FakeUserPermissions(PermissionCodes.FiscalCoverageManage) : new FakeUserPermissions();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Development",
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // Só o controller testado tem as dependências registradas.
        builder.Host.UseDefaultServiceProvider(o => o.ValidateOnBuild = false);
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(PurchaseCoverageActionsController).Assembly)
            .AddControllersAsServices()
            .AddOData(o =>
            {
                // O namespace do Program.cs: sem ele o padrão do OData já é "Default" e a URL da tela passaria à toa.
                var model = new ODataConventionModelBuilder { Namespace = "SIAGROB1" };
                model.ConfigureODataEntities();
                o.EnableQueryFeatures(null);
                o.AddRouteComponents("odata", model.GetEdmModel());
            });
        builder.Services.AddTransient(_ => new PurchaseCoverageActionsController(null!, null!, null!,
            new PurchaseFutureDeliveryMarkMotherService(seed.Db, configuration, seed.Locks, seed.Rules(),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, seed.Erp)),
            new PurchaseFutureDeliveryCloseRemittancesService(seed.Db, configuration, seed.Locks),
            new PurchaseFutureDeliverySetMotherService(seed.Db, configuration, seed.Locks, seed.Rules()),
            new FiscalCoverageSummaryService(seed.Db.Context, new SalesContractsFixedVolumeService(seed.Db.Context), configuration, permissions)));

        var app = builder.Build();
        app.Use((http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test"));
            return next(http);
        });
        app.UseRouting();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, Guid key, string action, string? json = null)
    {
        var response = await client.PostAsync($"/odata/PurchaseInvoices({key})/{action}",
            json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>O cliente OData v4 da tela chama a ação ligada com o namespace na URL; sem ele também vale.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Default.")]
    public async Task The_four_actions_work_over_http(string prefix)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var remittance = await seed.AddAsync(Remittance, change: i => i.SapAdopted = true);
        var (app, client) = await StartAsync(seed);
        await using var _ = app;

        Assert.Equal((HttpStatusCode.NoContent, ""), await PostAsync(client, invoice.Key, prefix + Mark, "{}"));
        Assert.Equal((HttpStatusCode.NoContent, ""), await PostAsync(client, invoice.Key, prefix + Close, """{"Reason":"acordo"}"""));
        var closed = await seed.LoadAsync(invoice.Key);
        Assert.Equal((Mother, "acordo", "ana"),
            (closed.FutureDeliveryRole, closed.FutureDeliveryClosedReason, closed.FutureDeliveryClosedBy));
        Assert.Equal((HttpStatusCode.NoContent, ""), await PostAsync(client, invoice.Key, prefix + Reopen));
        Assert.Null((await seed.LoadAsync(invoice.Key)).FutureDeliveryClosedAt);
        Assert.Equal((HttpStatusCode.NoContent, ""),
            await PostAsync(client, remittance.Key, prefix + SetMother, $$"""{"MotherKey":"{{invoice.Key}}"}"""));
        Assert.Equal(invoice.Key, (await seed.LoadAsync(remittance.Key)).PurchaseInvoiceOriginKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_permission_all_are_forbidden_with_the_switch_on_or_off(bool switchOn)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        if (!switchOn)
            await seed.TurnOffAsync();
        var (app, client) = await StartAsync(seed, allowed: false);
        await using var _ = app;

        foreach (var action in new[] { Mark, Close, Reopen, SetMother })
        {
            var (status, body) = await PostAsync(client, invoice.Key, action, "{}");
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("Você não tem permissão para alterar a cobertura fiscal.", body);
        }

        Assert.Equal(None, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
        Assert.Equal(0, seed.Locks.LockAttempts);
    }

    /// <summary>Corpo ausente, vazio, com nulo ou inválido: a recusa de negócio, nunca 500.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"Reason":null}""")]
    [InlineData("""{"MotherKey":null}""")]
    [InlineData("""{"MotherKey":"abc"}""")]
    public async Task A_missing_parameter_is_the_business_refusal(string? json)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await seed.AddAsync(Remittance, change: i => i.SapAdopted = true);
        var (app, client) = await StartAsync(seed);
        await using var _ = app;

        var (closeStatus, closeBody) = await PostAsync(client, mother.Key, Close, json);
        var (setStatus, setBody) = await PostAsync(client, remittance.Key, SetMother, json);

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (closeStatus, setStatus));
        Assert.Contains("Informe o motivo.", closeBody);
        Assert.Contains("A NF mãe informada não é uma NF mãe confirmada deste fornecedor.", setBody);
    }

    [Fact]
    public async Task Unknown_document_is_404_and_the_switch_off_is_400()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var (app, client) = await StartAsync(seed);
        await using var _ = app;

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, Guid.NewGuid(), Mark)).Status);

        await seed.TurnOffAsync();
        var (status, body) = await PostAsync(client, invoice.Key, Mark);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("A cobertura fiscal não está ligada.", body);
    }
}
