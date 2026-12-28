using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Constants;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Web.Actions.PurchaseCoverage;
using SiagroB1.Web.Functions.PurchaseCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// As quatro ações da cobertura de compra (GAC-1226 A1, Tarefa 15) exigem FISCAL_COVERAGE_MANAGE ou o papel ADMIN
/// (403 com a mensagem da cobertura), com a chave ligada ou desligada; parâmetros ausentes e listas paralelas de tamanhos
/// diferentes são 400; recusa de negócio é 400 e inexistente, 404. As leituras não pedem permissão.
/// </summary>
public class PurchaseCoveragePermissionTests
{
    private const string Forbidden = "Você não tem permissão para alterar a cobertura fiscal.";
    private const string MissingMessage = "Parâmetros obrigatórios: PurchaseInvoiceItemKey, PurchaseContractKey, Quantity, Amount.";
    private const string ParallelMessage = "As listas de romaneios e quantidades têm tamanhos diferentes.";

    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    /// <summary>Quem só tem o papel ADMIN (nenhuma permissão avulsa).</summary>
    private sealed class AdminRole : IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(false);
        public Task<List<string>> GetAsync(string username) => Task.FromResult(new List<string>());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(roleCode == Roles.Admin);
    }

    private static PurchaseCoverageActionsController Controller(PurchaseCoverageSeed seed, IUserPermissions permissions)
    {
        var context = seed.Db.Context;
        var configuration = TestConfiguration.Erp("SAPB1");
        var reservation = new FakeNfeNumberReservationService();
        var firmSync = FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1");
        var controller = new PurchaseCoverageActionsController(
            new PurchaseCoverageCreateLinkService(context, configuration, reservation, new PurchaseCoverageCarrierResolver(seed.Db), firmSync),
            new PurchaseCoverageDistributeService(context, configuration, reservation, firmSync),
            new PurchaseCoveragePlanService(context, configuration, reservation,
                new PurchaseCoverageCarrierResolver(seed.Db, new FakeRuralProducerRule(true))),
            // As ações da entrega futura têm teste próprio (PurchaseFutureDeliveryActionsEndpointTests).
            null!, null!, null!,
            new FiscalCoverageSummaryService(context, new SalesContractsFixedVolumeService(context), configuration, permissions));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")) },
        };
        return controller;
    }

    private static int Status(IActionResult result) => Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode!.Value;

    /// <summary>Corpo da resposta: o texto do 403 (ObjectResult) ou a mensagem do 400 do OData.</summary>
    private static object? Body(IActionResult result) => result switch
    {
        ObjectResult objectResult => objectResult.Value,
        BadRequestODataResult bad => bad.Error.Message,
        _ => throw new Xunit.Sdk.XunitException($"Resposta sem corpo conhecido: {result.GetType().Name}"),
    };

    /// <summary>Cenário com o que cada ação precisa: uma linha de terceiro, um vínculo só de contrato, uma linha de produtor com plano.</summary>
    private sealed record Scenario(PurchaseCoverageSeed Seed, PurchaseInvoiceItem ThirdPartyLine, FiscalCoverageLink ContractOnlyLink,
        StorageTransaction Delivery, PurchaseInvoiceItem ProducerLine, PurchaseCoveragePlan Plan)
    {
        public ODataActionParameters CreateLink(double quantity = 1_000d) => new()
        {
            ["PurchaseInvoiceItemKey"] = ThirdPartyLine.Key!.Value, ["PurchaseContractKey"] = Seed.Contract1.Key,
            ["Quantity"] = quantity, ["Amount"] = 2_000d,
        };

        public ODataActionParameters Distribute() => new()
        {
            ["Key"] = ContractOnlyLink.Key, ["StorageTransactionKeys"] = new List<Guid> { Delivery.Key }, ["Quantities"] = new List<double> { 500d },
        };

        public ODataActionParameters PlanSave() => new()
        {
            ["PurchaseInvoiceItemKey"] = ProducerLine.Key!.Value, ["PurchaseContractKey"] = Seed.Contract2.Key,
            ["Quantity"] = 1_000d, ["Amount"] = 2_000d,
        };

        public ODataActionParameters PlanRemove() => new() { ["Key"] = Plan.Key };
    }

    private static async Task<Scenario> ScenarioAsync()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        line.UsageCode = 1;
        await seed.Db.SaveChangesAsync();
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var (_, producerLine) = await seed.AddProducerInvoiceAsync();
        var plan = await seed.AddPlanAsync(producerLine, seed.Contract1, 5_000m, 10_000m);
        return new Scenario(seed, line, link, delivery, producerLine, plan);
    }

    private static Task<IActionResult>[] AllActions(PurchaseCoverageActionsController c, Scenario s) =>
    [
        c.CreateLinkAsync(s.CreateLink()), c.DistributeAsync(s.Distribute()), c.PlanSaveAsync(s.PlanSave()), c.PlanRemoveAsync(s.PlanRemove()),
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_four_actions_are_forbidden_without_permission_with_the_switch_on_or_off(bool switchOn)
    {
        var s = await ScenarioAsync();
        if (!switchOn)
        {
            await using var db = s.Seed.FreshContext();
            (await db.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
            await db.SaveChangesAsync();
        }

        var controller = Controller(s.Seed, new FakeUserPermissions());
        var results = await Task.WhenAll(AllActions(controller, s));
        // A permissão vem antes de qualquer outra conferência: sem corpo também é 403.
        var empty = new[]
        {
            await controller.CreateLinkAsync(null), await controller.DistributeAsync(null),
            await controller.PlanSaveAsync(null), await controller.PlanRemoveAsync(null),
        };

        Assert.All(results.Concat(empty), result =>
        {
            Assert.Equal(403, Status(result));
            Assert.Equal(Forbidden, Body(result));
        });
        // Nada foi gravado: o vínculo manual não existe e o plano segue lá.
        Assert.Single(await s.Seed.ReadLinksAsync());
        await using var read = s.Seed.FreshContext();
        Assert.Single(await read.PurchaseCoveragePlans.ToListAsync());
    }

    [Fact]
    public async Task The_four_actions_work_with_FISCAL_COVERAGE_MANAGE()
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));

        var created = await controller.CreateLinkAsync(s.CreateLink());
        Assert.Equal(200, Status(created));
        Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(created).Value);

        Assert.Equal(204, Status(await controller.DistributeAsync(s.Distribute())));

        var saved = await controller.PlanSaveAsync(s.PlanSave());
        Assert.Equal(200, Status(saved));
        Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(saved).Value);

        Assert.Equal(204, Status(await controller.PlanRemoveAsync(s.PlanRemove())));

        var links = await s.Seed.ReadLinksAsync();
        Assert.Contains(links, l => l.Origin == FiscalCoverageOrigin.Manual && l.Quantity == 1_000m && l.StorageTransactionKey == null);
        Assert.Contains(links, l => l.StorageTransactionKey == s.Delivery.Key && l.Quantity == 500m);
        Assert.Equal(FiscalCoverageStatus.Reversed, links.Single(l => l.Key == s.ContractOnlyLink.Key).Status);
        await using var read = s.Seed.FreshContext();
        var plan = Assert.Single(await read.PurchaseCoveragePlans.ToListAsync());
        Assert.Equal(s.Seed.Contract2.Key, plan.PurchaseContractKey);
    }

    [Fact]
    public async Task The_ADMIN_role_alone_is_enough()
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new AdminRole());

        var results = new[]
        {
            await controller.CreateLinkAsync(s.CreateLink()), await controller.DistributeAsync(s.Distribute()),
            await controller.PlanSaveAsync(s.PlanSave()), await controller.PlanRemoveAsync(s.PlanRemove()),
        };

        Assert.Equal([200, 204, 200, 204], results.Select(Status));
    }

    [Fact]
    public async Task Missing_parameters_are_a_bad_request_with_the_documented_message()
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));
        var withoutAmount = s.CreateLink();
        withoutAmount.Remove("Amount");
        var withoutItem = s.PlanSave();
        withoutItem.Remove("PurchaseInvoiceItemKey");

        foreach (var result in new[]
                 {
                     await controller.CreateLinkAsync(null), await controller.CreateLinkAsync(withoutAmount),
                     await controller.PlanSaveAsync(null), await controller.PlanSaveAsync(withoutItem),
                 })
        {
            Assert.Equal(400, Status(result));
            Assert.Equal(MissingMessage, Body(result));
        }

        Assert.Equal(400, Status(await controller.DistributeAsync(null)));
        Assert.Equal(400, Status(await controller.PlanRemoveAsync(null)));
        Assert.Equal(400, Status(await controller.PlanRemoveAsync(new ODataActionParameters())));
    }

    [Theory]
    [InlineData("abc", 1d)]
    [InlineData(1d, "abc")]
    [InlineData(double.NaN, 1d)]
    [InlineData(1d, double.PositiveInfinity)]
    public async Task Non_numeric_quantity_or_amount_is_a_bad_request_and_never_an_error(object quantity, object amount)
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));
        var parameters = s.CreateLink();
        parameters["Quantity"] = quantity;
        parameters["Amount"] = amount;

        Assert.Equal(400, Status(await controller.CreateLinkAsync(parameters)));
    }

    [Fact]
    public async Task Parallel_lists_of_different_sizes_are_a_bad_request()
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));
        var parameters = s.Distribute();
        parameters["Quantities"] = new List<double> { 300d, 200d };

        var result = await controller.DistributeAsync(parameters);

        Assert.Equal(400, Status(result));
        Assert.Equal(ParallelMessage, Body(result));
        Assert.Equal(FiscalCoverageStatus.Active, (await s.Seed.ReadLinksAsync()).Single(l => l.Key == s.ContractOnlyLink.Key).Status);
    }

    [Fact]
    public async Task Business_refusals_are_400_with_the_message_and_missing_records_are_404()
    {
        var s = await ScenarioAsync();
        var controller = Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage));

        // Kg acima do saldo da linha: recusa de negócio do serviço.
        var tooMuch = await controller.CreateLinkAsync(s.CreateLink(quantity: 99_999d));
        Assert.Equal(400, Status(tooMuch));
        Assert.False(string.IsNullOrWhiteSpace(Body(tooMuch) as string));

        var unknownLine = s.CreateLink();
        unknownLine["PurchaseInvoiceItemKey"] = Guid.NewGuid();
        Assert.Equal(404, Status(await controller.CreateLinkAsync(unknownLine)));
        Assert.Equal(404, Status(await controller.PlanRemoveAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() })));
        var unknownLink = s.Distribute();
        unknownLink["Key"] = Guid.NewGuid();
        Assert.Equal(404, Status(await controller.DistributeAsync(unknownLink)));
    }

    [Fact]
    public async Task With_the_switch_off_an_allowed_user_is_refused_by_the_service_as_a_business_error()
    {
        var s = await ScenarioAsync();
        await using (var db = s.Seed.FreshContext())
        {
            (await db.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
            await db.SaveChangesAsync();
        }

        var result = await Controller(s.Seed, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage)).CreateLinkAsync(s.CreateLink());

        Assert.Equal(400, Status(result));
        Assert.Equal(PurchaseCoverageCreateLinkService.DisabledMessage, Body(result));
    }

    // ---------------------------------------------------------------- leituras e rotas

    [Fact]
    public async Task Reads_need_no_permission_and_map_a_missing_record_to_404()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var service = new PurchaseCoverageSummaryService(seed.FreshContext(), TestConfiguration.Erp("SAPB1"), new PurchaseCoverageCarrierResolver(seed.Db));
        var controller = new PurchaseCoverageSummariesController(service,
            new PurchaseFutureDeliveryBalanceService(seed.FreshContext(), TestConfiguration.Erp("SAPB1")));

        var ok = Assert.IsType<OkObjectResult>((await controller.ForInvoiceAsync(invoice.Key)).Result);
        Assert.Equal("Self", Assert.IsType<PurchaseCoverageInvoiceDto>(ok.Value).Carrier);
        Assert.IsType<OkObjectResult>((await controller.LinkableContractsAsync(line.Key!.Value)).Result);
        Assert.IsType<OkObjectResult>((await controller.LinkableDeliveriesAsync(line.Key!.Value, seed.Contract1.Key)).Result);
        Assert.IsType<OkObjectResult>((await controller.ForContractAsync(seed.Contract1.Key)).Result);

        Assert.Equal(404, Status((await controller.ForInvoiceAsync(Guid.NewGuid())).Result!));
        Assert.Equal(404, Status((await controller.LinkableContractsAsync(Guid.NewGuid())).Result!));
        Assert.Equal(404, Status((await controller.LinkableDeliveriesAsync(Guid.NewGuid(), seed.Contract1.Key)).Result!));
        Assert.Equal(404, Status((await controller.ForContractAsync(Guid.NewGuid())).Result!));
        Assert.Equal(404, Status((await controller.FutureDeliveryBalanceAsync(Guid.NewGuid())).Result!));
        // Documento que não é NF mãe: recusa de negócio.
        var notAMother = (await controller.FutureDeliveryBalanceAsync(invoice.Key)).Result!;
        Assert.Equal((400, PurchaseFutureDeliveryBalanceService.NotAMotherMessage), (Status(notAMother), Body(notAMother)));
    }

    [Fact]
    public void Routes_are_declared_in_the_attributes_with_the_parameter_names_of_the_EDM()
    {
        static string Route<T>(string method) where T : class =>
            typeof(T).GetMethod(method)!.GetCustomAttributes<HttpMethodAttribute>().Single().Template!;

        Assert.Equal("odata/PurchaseCoverageForInvoice(Key={key})", Route<PurchaseCoverageSummariesController>("ForInvoiceAsync"));
        Assert.Equal("odata/PurchaseCoverageLinkableContracts(Key={key})", Route<PurchaseCoverageSummariesController>("LinkableContractsAsync"));
        Assert.Equal("odata/PurchaseCoverageLinkableDeliveries(Key={key},PurchaseContractKey={purchaseContractKey})",
            Route<PurchaseCoverageSummariesController>("LinkableDeliveriesAsync"));
        Assert.Equal("odata/PurchaseCoverageForContract(Key={key})", Route<PurchaseCoverageSummariesController>("ForContractAsync"));
        Assert.Equal("odata/PurchaseInvoicesFutureDeliveryBalance(Key={key})",
            Route<PurchaseCoverageSummariesController>("FutureDeliveryBalanceAsync"));
        Assert.Equal("odata/PurchaseCoverageCreateLink", Route<PurchaseCoverageActionsController>("CreateLinkAsync"));
        Assert.Equal("odata/PurchaseCoverageDistribute", Route<PurchaseCoverageActionsController>("DistributeAsync"));
        Assert.Equal("odata/PurchaseCoveragePlanSave", Route<PurchaseCoverageActionsController>("PlanSaveAsync"));
        Assert.Equal("odata/PurchaseCoveragePlanRemove", Route<PurchaseCoverageActionsController>("PlanRemoveAsync"));
    }
}
