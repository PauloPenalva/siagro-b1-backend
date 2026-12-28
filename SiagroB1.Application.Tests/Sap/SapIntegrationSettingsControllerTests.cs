using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Web.Controllers;
using SiagroB1.Web.Functions.FiscalCoverage;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>GAC-1226 revisão final B4: valor inválido num parâmetro opcional responde 400 em pt-BR, não 500 nem arredonda.</summary>
public class SapIntegrationSettingsControllerTests
{
    private sealed class Admin : IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(true);
        public Task<List<string>> GetAsync(string username) => Task.FromResult(new List<string>());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(true);
    }

    private static SapIntegrationSettingsController Controller() =>
        new(new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: TestConfiguration.With(
            ("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"))), null!, new Admin(), TestConfiguration.Erp("SAPB1"))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static ODataActionParameters With(string name, object? value) => new()
    {
        ["InvoiceSyncEnabled"] = true, ["InvoiceSyncIntervalMinutes"] = 15, [name] = value,
    };

    [Theory]
    [InlineData("NfeCancellationDeadlineHours", "abc", "O prazo de cancelamento deve ser um número inteiro de horas.")]
    [InlineData("NfeCancellationDeadlineHours", 1.5, "O prazo de cancelamento deve ser um número inteiro de horas.")]
    [InlineData("NfeCancellationDeadlineHours", 1e12, "O prazo de cancelamento deve ser um número inteiro de horas.")]
    [InlineData("CoverageToleranceQuantity", "abc", "Valor inválido em CoverageToleranceQuantity.")]
    [InlineData("FiscalCoverageEnabled", "talvez", "Valor inválido em FiscalCoverageEnabled.")]
    public async Task Bad_value_is_a_bad_request_in_portuguese(string name, object value, string message)
    {
        var result = await Controller().SaveAsync(With(name, value));

        var bad = Assert.IsType<BadRequestODataResult>(result);
        Assert.Equal(message, bad.Error.Message);
    }

    [Fact]
    public async Task Purchase_coverage_parameters_reach_the_service()
    {
        var parameters = With("PurchaseCoverageEnabled", true);
        parameters["FiscalCoverageEnabled"] = true;
        parameters["FiscalCoverageStartDate"] = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        parameters["PurchaseCoverageStartDate"] = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

        var result = await Controller().SaveAsync(parameters);

        var model = Assert.IsType<SapIntegrationSettingsModel>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.True(model.PurchaseCoverageEnabled);
        Assert.Equal(new DateTime(2026, 12, 4), model.PurchaseCoverageStartDate);
    }

    [Fact]
    public async Task Whole_number_of_hours_is_saved()
    {
        var result = await Controller().SaveAsync(With("NfeCancellationDeadlineHours", 48.0));

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(48, Assert.IsType<SapIntegrationSettingsModel>(ok.Value).NfeCancellationDeadlineHours);
    }

    // ---------------------------------------------------------------- pela URL real, com o EDM do serviço

    /// <summary>O corpo que a tela em produção manda hoje ao salvar (sem os campos da entrega futura).</summary>
    private const string CurrentScreenBody =
        """
        {"InvoiceSyncEnabled":true,"InvoiceSyncIntervalMinutes":15,"RuralProducerGroupCodes":"","FiscalCoverageEnabled":true,
         "FiscalCoverageStartDate":"2026-12-01","PurchaseCoverageEnabled":true,"PurchaseCoverageStartDate":"2026-12-01",
         "AdvanceBillingEnabled":false,"FiscalAdjustmentsEnabled":false,"CoverageRequireSameItem":true,
         "CoverageToleranceQuantity":0,"CoverageToleranceAmount":0,"NfeCancellationDeadlineHours":24,"NfeCancellationWarningText":""}
        """;

    private static async Task<UnitOfWork> SettingsDbAsync(bool purchaseOn, int? mother = null, int? remittance = null)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, FiscalCoverageStartDate = new DateTime(2026, 12, 1),
            PurchaseCoverageEnabled = purchaseOn, PurchaseCoverageStartDate = new DateTime(2026, 12, 1),
            FutureDeliveryMotherUsageCode = mother, FutureDeliveryRemittanceUsageCode = remittance,
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(UnitOfWork db, string erp = "SAPB1")
    {
        db.Context.ChangeTracker.Clear();
        var configuration = TestConfiguration.Erp(erp);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Development",
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // Só os controllers testados têm as dependências registradas.
        builder.Host.UseDefaultServiceProvider(o => o.ValidateOnBuild = false);
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(SapIntegrationSettingsController).Assembly)
            .AddControllersAsServices()
            .AddOData(o =>
            {
                var model = new ODataConventionModelBuilder();
                model.ConfigureODataEntities();
                o.EnableQueryFeatures(null);
                o.AddRouteComponents("odata", model.GetEdmModel());
            });
        builder.Services.AddTransient(sp => new SapIntegrationSettingsController(
            // Sem o Erp na configuração do serviço: a conversão da conciliação (só SAPB1) não faz parte do teste.
            new SapIntegrationSettingsService(db, configuration: TestConfiguration.With(
                ("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"))), sp, new Admin(), configuration));
        builder.Services.AddTransient(_ => new FiscalCoverageSummariesController(
            new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), configuration,
                new FakeUserPermissions())));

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

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient client, string json) =>
        client.PostAsync("/odata/SapIntegrationSettingsSave", new StringContent(json, Encoding.UTF8, "application/json"));

    /// <summary>Nome exato, como a tela lê.</summary>
    private static JsonElement Value(JsonElement root, string name) => root.GetProperty(name);

    /// <summary>Caracterização: as opções que o formulário já lê.</summary>
    [Theory]
    [InlineData("SAPB1", true, true, true)]
    [InlineData("SAPB1", false, true, false)]
    [InlineData("STANDALONE", true, false, false)]
    public async Task Options_route_answers_the_current_flags(string erp, bool purchaseOn, bool enabled, bool purchaseEnabled)
    {
        var (app, client) = await StartAsync(await SettingsDbAsync(purchaseOn), erp);
        await using var _ = app;

        var options = await ReadAsync(await client.GetAsync("/odata/FiscalCoverageOptions()"));

        Assert.Equal(enabled, Value(options, "Enabled").GetBoolean());
        Assert.Equal(purchaseEnabled, Value(options, "PurchaseEnabled").GetBoolean());
        Assert.False(Value(options, "CanManage").GetBoolean());
        Assert.False(Value(options, "CanManageAdjustments").GetBoolean());
        Assert.False(Value(options, "AdjustmentsEnabled").GetBoolean());
        Assert.False(Value(options, "AdvanceBillingEnabled").GetBoolean());
    }

    /// <summary>Caracterização: o corpo que a tela manda hoje grava e devolve a configuração.</summary>
    [Fact]
    public async Task Save_with_the_current_screen_body_is_accepted()
    {
        var (app, client) = await StartAsync(await SettingsDbAsync(purchaseOn: true));
        await using var _ = app;

        var saved = await ReadAsync(await SaveAsync(client, CurrentScreenBody));

        Assert.True(Value(saved, "PurchaseCoverageEnabled").GetBoolean());
        Assert.Equal(24, Value(saved, "NfeCancellationDeadlineHours").GetInt32());
    }

    // ---------------------------------------------------------------- utilizações padrão da entrega futura

    private static string WithUsages(string mother, string remittance) => CurrentScreenBody.TrimEnd().TrimEnd('}')
        + $",\"FutureDeliveryMotherUsageCode\":{mother},\"FutureDeliveryRemittanceUsageCode\":{remittance}}}";

    private static async Task<(int?, int?)> StoredUsagesAsync(UnitOfWork db)
    {
        var row = await db.Context.SapIntegrationSettings.AsNoTracking().SingleAsync();
        return (row.FutureDeliveryMotherUsageCode, row.FutureDeliveryRemittanceUsageCode);
    }

    private static int? Number(JsonElement root, string name) =>
        Value(root, name) is { ValueKind: JsonValueKind.Number } number ? number.GetInt32() : null;

    [Fact]
    public async Task Save_and_read_carry_the_future_delivery_usages()
    {
        var db = await SettingsDbAsync(purchaseOn: true);
        var (app, client) = await StartAsync(db);
        await using var _ = app;

        var saved = await ReadAsync(await SaveAsync(client, WithUsages("101", "102")));
        var read = await ReadAsync(await client.GetAsync("/odata/SapIntegrationSettingsGet"));

        foreach (var model in new[] { saved, read })
            Assert.Equal((101, 102), (Number(model, "FutureDeliveryMotherUsageCode"), Number(model, "FutureDeliveryRemittanceUsageCode")));
        Assert.Equal((101, 102), await StoredUsagesAsync(db));
    }

    /// <summary>A tela em produção não manda os campos: salvar nela não pode apagar o que está gravado.</summary>
    [Fact]
    public async Task Save_that_omits_the_usages_keeps_them()
    {
        var db = await SettingsDbAsync(purchaseOn: true, mother: 101, remittance: 102);
        var (app, client) = await StartAsync(db);
        await using var _ = app;

        await ReadAsync(await SaveAsync(client, CurrentScreenBody));

        Assert.Equal((101, 102), await StoredUsagesAsync(db));
    }

    /// <summary>Nulo mandado de propósito limpa o campo (não há outro jeito de tirar uma utilização padrão).</summary>
    [Fact]
    public async Task Save_with_an_explicit_null_clears_the_usage()
    {
        var db = await SettingsDbAsync(purchaseOn: true, mother: 101, remittance: 102);
        var (app, client) = await StartAsync(db);
        await using var _ = app;

        await ReadAsync(await SaveAsync(client, WithUsages("null", "103")));

        Assert.Equal((null, 103), await StoredUsagesAsync(db));
    }

    [Theory]
    [InlineData("0", "102")]
    [InlineData("101", "-1")]
    public async Task Save_refuses_a_usage_that_is_not_positive(string mother, string remittance)
    {
        var db = await SettingsDbAsync(purchaseOn: true, mother: 7, remittance: 8);
        var (app, client) = await StartAsync(db);
        await using var _ = app;

        var response = await SaveAsync(client, WithUsages(mother, remittance));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("O código da utilização da entrega futura deve ser maior que zero.",
            await response.Content.ReadAsStringAsync());
        db.Context.ChangeTracker.Clear();
        Assert.Equal((7, 8), await StoredUsagesAsync(db));
    }

    [Theory]
    [InlineData("SAPB1", true, 101, 102)]
    [InlineData("SAPB1", false, null, null)]
    [InlineData("STANDALONE", true, null, null)]
    public async Task Options_route_offers_the_usages_only_with_the_purchase_coverage_on(string erp, bool purchaseOn,
        int? mother, int? remittance)
    {
        var (app, client) = await StartAsync(await SettingsDbAsync(purchaseOn, mother: 101, remittance: 102), erp);
        await using var _ = app;

        var options = await ReadAsync(await client.GetAsync("/odata/FiscalCoverageOptions()"));

        Assert.Equal((mother, remittance),
            (Number(options, "FutureDeliveryMotherUsageCode"), Number(options, "FutureDeliveryRemittanceUsageCode")));
    }
}
