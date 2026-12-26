using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Models;
using SiagroB1.Web.Controllers;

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
}
