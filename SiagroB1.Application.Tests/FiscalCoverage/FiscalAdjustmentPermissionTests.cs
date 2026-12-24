using Microsoft.AspNetCore.Http;
using SiagroB1.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Web.Actions.FiscalCoverage;
using SiagroB1.Web.Functions.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §9/§10: quem pode criar (sem carga), ratear e estornar vínculo de ajuste. Emitir pela carga não pede permissão
/// própria; estornar vínculo da NF normal segue FISCAL_COVERAGE_MANAGE. Controllers testados nos ramos que não chegam ao serviço.
/// </summary>
public class FiscalAdjustmentPermissionTests
{
    private sealed class Perms(params string[] granted) : IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(granted.Contains(permissionCode));
        public Task<List<string>> GetAsync(string username) => Task.FromResult(granted.ToList());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(granted.Contains("ROLE:" + roleCode));
    }

    private static readonly IConfiguration Erp =
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build();

    private static FiscalCoverageSummaryService Coverage(FiscalCoverageSeed seed, params string[] granted)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp, new Perms(granted));
    }

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "maria")], "test")) },
        };
        return controller;
    }

    private static async Task<Guid> LinkOfKindAsync(FiscalCoverageSeed seed, FiscalCoverageKind kind)
    {
        var delivery = await seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized);
        var note = await seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized);
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = note.Items.Single().Key, DeliveryItemKey = delivery.Items.Single().Key!.Value,
            SalesContractKey = seed.Contract45.Key, Quantity = 1m, Amount = 1m, Kind = kind, Origin = FiscalCoverageOrigin.Manual,
            Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.UtcNow, CreatedBy = "x",
        };
        seed.Db.Context.FiscalCoverageLinks.Add(link);
        await seed.Db.SaveChangesAsync();
        return link.Key;
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Create_needs_the_permission_only_without_a_load(bool withLoad, bool withPermission, bool allowed)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var coverage = Coverage(seed, withPermission ? [PermissionCodes.FiscalAdjustmentManage] : []);
        Assert.Equal(allowed || withPermission, await coverage.CanCreateAdjustmentAsync("maria", withLoad));
    }

    [Fact]
    public async Task Admin_role_counts_as_permission()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        Assert.True(await Coverage(seed, "ROLE:" + Roles.Admin).CanCreateAdjustmentAsync("maria", false));
    }

    [Theory]
    [InlineData(FiscalCoverageKind.Complement, PermissionCodes.FiscalAdjustmentManage, true)]
    [InlineData(FiscalCoverageKind.Complement, PermissionCodes.FiscalCoverageManage, false)]
    [InlineData(FiscalCoverageKind.FiscalReturn, PermissionCodes.FiscalAdjustmentManage, true)]
    [InlineData(FiscalCoverageKind.FiscalReturn, PermissionCodes.FiscalCoverageManage, false)]
    [InlineData(FiscalCoverageKind.AccountingAdjustment, PermissionCodes.FiscalAdjustmentManage, true)]
    [InlineData(FiscalCoverageKind.AccountingAdjustment, PermissionCodes.FiscalCoverageManage, false)]
    [InlineData(FiscalCoverageKind.Invoice, PermissionCodes.FiscalCoverageManage, true)]
    [InlineData(FiscalCoverageKind.Invoice, PermissionCodes.FiscalAdjustmentManage, false)]
    [InlineData(FiscalCoverageKind.Return, PermissionCodes.FiscalCoverageManage, true)]
    public async Task Reverse_permission_depends_on_the_kind_of_the_link(FiscalCoverageKind kind, string granted, bool allowed)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var key = await LinkOfKindAsync(seed, kind);

        Assert.Equal(allowed, await Coverage(seed, granted).CanReverseLinkAsync(key, "maria"));
    }

    [Fact]
    public async Task Reverse_of_an_unknown_link_follows_the_project_one_rule()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        Assert.True(await Coverage(seed, PermissionCodes.FiscalCoverageManage).CanReverseLinkAsync(Guid.NewGuid(), "maria"));
        Assert.False(await Coverage(seed, PermissionCodes.FiscalAdjustmentManage).CanReverseLinkAsync(Guid.NewGuid(), "maria"));
    }

    [Fact]
    public async Task Controllers_answer_403_without_the_permission_and_pass_it_with()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var none = Coverage(seed);
        var manager = Coverage(seed, PermissionCodes.FiscalAdjustmentManage);
        var empty = new ODataActionParameters();
        var adjustmentMessage = "Você não tem permissão para ajustes fiscais.";
        var coverageMessage = "Você não tem permissão para alterar a cobertura fiscal.";

        // Criar sem carga: 403 sem permissão; com permissão passa (400 por parâmetros, sem chegar ao serviço).
        Assert.Equal(403, Status(await WithUser(new FiscalAdjustmentsCreateController(null!, none)).PostAsync(empty)));
        Assert.Equal(400, Status(await WithUser(new FiscalAdjustmentsCreateController(null!, manager)).PostAsync(empty)));

        // Criar com carga: sem permissão própria; parâmetros inválidos dão 400, nunca 403.
        var withLoad = new ODataActionParameters { ["ShipmentLoadKey"] = Guid.NewGuid() };
        Assert.Equal(400, Status(await WithUser(new FiscalAdjustmentsCreateController(null!, none)).PostAsync(withLoad)));

        // Ratear depois.
        Assert.Equal(403, Status(await WithUser(new FiscalAdjustmentsAllocateController(null!, none)).PostAsync(empty)));
        Assert.Equal(400, Status(await WithUser(new FiscalAdjustmentsAllocateController(null!, manager)).PostAsync(empty)));

        // Estornar vínculo de ajuste e da NF normal.
        var adjustmentLink = await LinkOfKindAsync(seed, FiscalCoverageKind.Complement);
        var invoiceLink = await LinkOfKindAsync(seed, FiscalCoverageKind.Invoice);
        var onAdjustment = new ODataActionParameters { ["Key"] = adjustmentLink };
        var onInvoice = new ODataActionParameters { ["Key"] = invoiceLink };
        var coverageManager = Coverage(seed, PermissionCodes.FiscalCoverageManage);
        var adjustmentDenied = await WithUser(new FiscalCoverageReverseLinkController(null!, coverageManager)).PostAsync(onAdjustment);
        Assert.Equal(403, Status(adjustmentDenied));
        Assert.Equal(adjustmentMessage, ((ObjectResult)adjustmentDenied).Value);
        var invoiceDenied = await WithUser(new FiscalCoverageReverseLinkController(null!, manager)).PostAsync(onInvoice);
        Assert.Equal(403, Status(invoiceDenied));
        Assert.Equal(coverageMessage, ((ObjectResult)invoiceDenied).Value);
        Assert.Equal(adjustmentMessage, ((ObjectResult)await WithUser(new FiscalAdjustmentsCreateController(null!, none)).PostAsync(empty)).Value);
    }

    [Fact]
    public async Task List_needs_the_permission_but_search_only_authentication()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var empty = new ODataActionParameters();
        FiscalAdjustmentsController Controller(params string[] granted)
        {
            var coverage = Coverage(seed, granted);
            var db = seed.NewDb();
            return WithUser(new FiscalAdjustmentsController(new FiscalAdjustmentsQueryService(db.Context, Erp, coverage), coverage));
        }

        var denied = await Controller().ListAsync(empty);
        Assert.Equal(403, Status(denied));
        Assert.Equal("Você não tem permissão para ajustes fiscais.", ((ObjectResult)denied).Value);
        Assert.Equal(200, Status(await Controller(PermissionCodes.FiscalAdjustmentManage).ListAsync(empty)));
        Assert.Equal(200, Status(await Controller("ROLE:" + Roles.Admin).ListAsync(empty)));
        Assert.Equal(403, Status(await Controller(PermissionCodes.FiscalCoverageManage).ListAsync(empty)));

        // A busca não pede permissão: sem chave nem linha é 400 (e não 403).
        Assert.Equal(400, Status(await Controller().SearchDeliveriesAsync(empty)));
        Assert.Equal(400, Status(await Controller(PermissionCodes.FiscalAdjustmentManage).ListAsync(new ODataActionParameters { ["DateFrom"] = "ontem" })));
    }

    [Fact]
    public async Task Search_by_customer_needs_the_permission_but_by_document_or_line_only_authentication()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        FiscalAdjustmentsController Controller(params string[] granted)
        {
            var coverage = Coverage(seed, granted);
            var db = seed.NewDb();
            return WithUser(new FiscalAdjustmentsController(new FiscalAdjustmentsQueryService(db.Context, Erp, coverage), coverage));
        }
        var byCustomer = new ODataActionParameters { ["CardCode"] = FiscalCoverageSeed.Customer };
        var byDocument = new ODataActionParameters { ["Key"] = Guid.NewGuid(), ["CardCode"] = FiscalCoverageSeed.Customer };
        var byLine = new ODataActionParameters { ["OriginItemKey"] = Guid.NewGuid(), ["CardCode"] = FiscalCoverageSeed.Customer };

        var denied = await Controller().SearchDeliveriesAsync(byCustomer);
        Assert.Equal(403, Status(denied));
        Assert.Equal("Você não tem permissão para ajustes fiscais.", ((ObjectResult)denied).Value);
        Assert.Equal(403, Status(await Controller(PermissionCodes.FiscalCoverageManage).SearchDeliveriesAsync(byCustomer)));
        Assert.Equal(200, Status(await Controller(PermissionCodes.FiscalAdjustmentManage).SearchDeliveriesAsync(byCustomer)));
        Assert.Equal(200, Status(await Controller("ROLE:" + Roles.Admin).SearchDeliveriesAsync(byCustomer)));

        // Com a chave do documento ou a linha citada (parte A) não há permissão: a chave inexistente dá 404, nunca 403.
        Assert.Equal(404, Status(await Controller().SearchDeliveriesAsync(byDocument)));
        Assert.Equal(404, Status(await Controller().SearchDeliveriesAsync(byLine)));

        // Sem caminho algum, com ou sem permissão: 400.
        Assert.Equal(400, Status(await Controller().SearchDeliveriesAsync(new ODataActionParameters())));
        Assert.Equal(400, Status(await Controller(PermissionCodes.FiscalAdjustmentManage).SearchDeliveriesAsync(new ODataActionParameters())));
    }

    [Theory]
    [InlineData("Quantity", double.NaN, "Quantity")]
    [InlineData("Amount", double.PositiveInfinity, "Amount")]
    [InlineData("Quantity", "abc", "Quantity")]
    public async Task Create_refuses_a_sent_but_invalid_number_naming_the_field(string name, object value, string field)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var parameters = new ODataActionParameters
        {
            ["Type"] = "Complement", ["OriginInvoiceKey"] = Guid.NewGuid(), [name] = value,
        };

        var result = await WithUser(new FiscalAdjustmentsCreateController(null!, Coverage(seed, PermissionCodes.FiscalAdjustmentManage)))
            .PostAsync(parameters);

        Assert.Equal(400, Status(result));
        Assert.Contains(field, ((Microsoft.AspNetCore.OData.Results.BadRequestODataResult)result).Error.Message);
    }

    [Fact]
    public async Task Create_treats_absent_quantity_and_amount_as_zero_and_goes_on_to_the_service()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var parameters = new ODataActionParameters { ["Type"] = "FiscalReturn", ["OriginInvoiceKey"] = Guid.NewGuid() };

        // Passou de toda validação: só o serviço (nulo aqui) ainda faltou.
        await Assert.ThrowsAsync<NullReferenceException>(() =>
            WithUser(new FiscalAdjustmentsCreateController(null!, Coverage(seed, PermissionCodes.FiscalAdjustmentManage))).PostAsync(parameters));
    }

    [Fact]
    public async Task New_part_b_actions_answer_403_without_the_permission_and_pass_it_with()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var empty = new ODataActionParameters();
        var message = "Você não tem permissão para ajustes fiscais.";

        foreach (var granted in new[] { Array.Empty<string>(), [PermissionCodes.FiscalCoverageManage] })
        {
            var register = await WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!, Coverage(seed, granted))).PostAsync(empty);
            Assert.Equal(403, Status(register));
            Assert.Equal(message, ((ObjectResult)register).Value);
            var accounting = await WithUser(new FiscalAccountingAdjustmentsCreateController(null!, Coverage(seed, granted))).PostAsync(empty);
            Assert.Equal(403, Status(accounting));
            Assert.Equal(message, ((ObjectResult)accounting).Value);
        }

        // Com FISCAL_ADJUSTMENT_MANAGE e com ADMIN passa da permissão: 400 por parâmetros, sem chegar ao serviço.
        foreach (var granted in new[] { PermissionCodes.FiscalAdjustmentManage, "ROLE:" + Roles.Admin })
        {
            Assert.Equal(400, Status(await WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!, Coverage(seed, granted))).PostAsync(empty)));
            Assert.Equal(400, Status(await WithUser(new FiscalAccountingAdjustmentsCreateController(null!, Coverage(seed, granted))).PostAsync(empty)));
        }
    }

    private static ODataActionParameters CustomerReturn(object? issueDate) => new()
    {
        ["CardCode"] = "C0001", ["BranchCode"] = "01", ["AccessKey"] = new string('1', 44), ["Number"] = "10", ["Series"] = "1",
        ["IssueDate"] = issueDate, ["Quantity"] = 100d, ["Amount"] = 200d,
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ontem")]
    [InlineData("2026-13-45")]
    public async Task Register_customer_return_refuses_a_missing_or_invalid_issue_date(string? issueDate)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var result = await WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!,
            Coverage(seed, PermissionCodes.FiscalAdjustmentManage))).PostAsync(CustomerReturn(issueDate));

        Assert.Equal(400, Status(result));
        Assert.Equal("Data de emissão inválida.", Message(result));
    }

    [Theory]
    [InlineData("Quantity", double.NaN)]
    [InlineData("Amount", double.PositiveInfinity)]
    public async Task Register_customer_return_refuses_a_sent_but_invalid_number_naming_the_field(string name, double value)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var parameters = CustomerReturn("2026-12-20");
        parameters[name] = value;

        var result = await WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!,
            Coverage(seed, PermissionCodes.FiscalAdjustmentManage))).PostAsync(parameters);

        Assert.Equal(400, Status(result));
        Assert.Contains(name, Message(result));
    }

    [Fact]
    public async Task Register_customer_return_passes_valid_parameters_and_signed_allocations_to_the_service()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var parameters = CustomerReturn("2026-12-20");
        parameters["DeliveryItemKeys"] = new List<Guid> { Guid.NewGuid() };
        parameters["SalesContractKeys"] = new List<Guid> { Guid.NewGuid() };
        parameters["Quantities"] = new List<double> { -300d };
        parameters["Amounts"] = new List<double> { -270d };

        // Passou de toda validação (data e rateio com sinal): só o serviço (nulo aqui) ainda faltou.
        await Assert.ThrowsAsync<NullReferenceException>(() =>
            WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!, Coverage(seed, PermissionCodes.FiscalAdjustmentManage)))
                .PostAsync(parameters));
        // O leitor é internal em Web (sem InternalsVisibleTo, sem precedente): lido por reflexão, como outros testes do projeto fazem.
        var reader = typeof(FiscalAdjustmentsCreateController).Assembly
            .GetType("SiagroB1.Web.Actions.FiscalCoverage.FiscalCoverageActionParameters")!.GetMethod("Allocations")!;
        var (allocations, error) = ((List<FiscalAdjustmentAllocation> Allocations, string? Error))reader.Invoke(null, [parameters])!;
        Assert.Null(error);
        Assert.Equal((-300m, -270m), (allocations.Single().Quantity, allocations.Single().Amount));
    }

    [Fact]
    public async Task Register_customer_return_refuses_mismatched_allocation_lists()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var parameters = CustomerReturn("2026-12-20");
        parameters["DeliveryItemKeys"] = new List<Guid> { Guid.NewGuid() };

        var result = await WithUser(new FiscalAdjustmentsRegisterCustomerReturnController(null!,
            Coverage(seed, PermissionCodes.FiscalAdjustmentManage))).PostAsync(parameters);

        Assert.Equal(400, Status(result));
    }

    [Fact]
    public async Task Accounting_adjustment_without_keys_is_400_and_missing_text_gets_the_service_message()
    {
        var (seed, delivery) = await FiscalAccountingAdjustmentsCreateServiceTests.ScenarioAsync();
        FiscalAccountingAdjustmentsCreateController Controller() => WithUser(new FiscalAccountingAdjustmentsCreateController(
            FiscalAccountingAdjustmentsCreateServiceTests.Service(seed), Coverage(seed, PermissionCodes.FiscalAdjustmentManage)));
        var item = delivery.Items.Single().Key!.Value;

        var noKeys = await Controller().PostAsync(new ODataActionParameters { ["Quantity"] = -500d, ["Amount"] = -450d });
        Assert.Equal(400, Status(noKeys));

        // Motivo e referência ausentes chegam ao serviço, que responde com a mensagem dele.
        var noReason = await Controller().PostAsync(new ODataActionParameters
        {
            ["DeliveryItemKey"] = item, ["SalesContractKey"] = seed.Contract45.Key, ["Quantity"] = -500d, ["Amount"] = -450d,
            ["AccountingReference"] = "LC 4512",
        });
        Assert.Equal(400, Status(noReason));
        Assert.Equal(FiscalAccountingAdjustmentsCreateService.ReasonRequiredMessage, Message(noReason));
        var noReference = await Controller().PostAsync(new ODataActionParameters
        {
            ["DeliveryItemKey"] = item, ["SalesContractKey"] = seed.Contract45.Key, ["Quantity"] = -500d, ["Amount"] = -450d,
            ["Reason"] = "Quebra aceita",
        });
        Assert.Equal(FiscalAccountingAdjustmentsCreateService.ReferenceRequiredMessage, Message(noReference));

        var unknown = await Controller().PostAsync(new ODataActionParameters
        {
            ["DeliveryItemKey"] = Guid.NewGuid(), ["SalesContractKey"] = seed.Contract45.Key, ["Quantity"] = -500d, ["Amount"] = -450d,
            ["Reason"] = "x", ["AccountingReference"] = "y",
        });
        Assert.Equal(404, Status(unknown));
    }

    [Fact]
    public async Task Accounting_adjustment_goes_through_with_signed_values_and_returns_the_key()
    {
        var (seed, delivery) = await FiscalAccountingAdjustmentsCreateServiceTests.ScenarioAsync();
        var controller = WithUser(new FiscalAccountingAdjustmentsCreateController(
            FiscalAccountingAdjustmentsCreateServiceTests.Service(seed), Coverage(seed, PermissionCodes.FiscalAdjustmentManage)));

        var result = await controller.PostAsync(new ODataActionParameters
        {
            ["DeliveryItemKey"] = delivery.Items.Single().Key!.Value, ["SalesContractKey"] = seed.Contract45.Key,
            ["Quantity"] = -500d, ["Amount"] = -450d, ["Reason"] = "Quebra aceita", ["AccountingReference"] = "LC 4512",
        });

        Assert.Equal(200, Status(result));
        var link = Assert.Single((await seed.LinksAsync()).Where(l => l.Kind == FiscalCoverageKind.AccountingAdjustment));
        Assert.Equal(link.Key, ((ObjectResult)result).Value);
        Assert.Equal((-500m, -450m), (link.Quantity, link.Amount));
    }

    private static string Message(IActionResult result) => result switch
    {
        Microsoft.AspNetCore.OData.Results.BadRequestODataResult b => b.Error.Message,
        ObjectResult o => o.Value?.ToString() ?? string.Empty,
        _ => string.Empty,
    };

    private static int Status(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };
}
