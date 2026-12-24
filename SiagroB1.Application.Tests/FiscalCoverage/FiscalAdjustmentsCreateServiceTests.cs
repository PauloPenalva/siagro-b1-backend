using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using UsageService = SiagroB1.Application.Services.UsageService;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte A (spec §5.1, §6, §9): emitir o complemento e a devolução fiscal própria — criar, confirmar, ratear e
/// gerar o esboço no SAP numa transação só. NF citada: venda Normal confirmada de 40.000 kg a R$ 90,00, emitida pelo
/// Siagro no SAP (esboço 400, nota 500), na carga do cenário e alocada no contrato. Hoje (Brasília) = 22/12/2026.
/// <para>
/// O InMemory não desfaz transação: a unidade de trabalho daqui registra o protocolo (Begin/Save/Commit/Rollback) e, no
/// Rollback, apaga as linhas INSERIDAS desde o Begin (o que o SQL Server faria). Ver <see cref="Recorder"/>.
/// </para>
/// </summary>
public sealed class FiscalAdjustmentsCreateServiceTests : IDisposable
{
    private const string User = "maria";
    private const int OriginDraftEntry = 400;
    private const int OriginDocEntry = 500;
    private const int DraftEntry = 777;
    private const decimal OriginKg = SapDraftBillingScenario.Quantity;
    private const decimal OriginPrice = SapDraftBillingScenario.Price;
    private static readonly DateTime Today = new(2026, 12, 22);

    private readonly SapDraftBillingScenario _s = new();
    private readonly SapErpDbContext _sapErp = new(new DbContextOptionsBuilder<SapErpDbContext>()
        .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
    private readonly SaveLog _saves = new();
    private UnitOfWork _db = null!;
    private int _saleUsage;
    private int _complementUsage;
    private SalesInvoice _origin = null!;

    private Recorder? Transaction { get; set; }

    public void Dispose()
    {
        _sapErp.Dispose();
        _s.Dispose();
    }

    private sealed class BrasiliaClock : TimeProvider
    {
        // 01h UTC de 23/12 = 22h de 22/12 em Brasília: a data do documento é a de Brasília, não a UTC.
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => NfeIssueInputAssembler.BrasiliaZone;
    }

    // ------------------------------------------------------------------ cenário

    private async Task SeedAsync(bool adjustmentsEnabled = true, bool coverageEnabled = true)
    {
        await _s.SeedAsync();
        _db = TestDb.CreateUnitOfWork(_s.DatabaseName, _saves);

        _s.Db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            FiscalCoverageEnabled = coverageEnabled, FiscalCoverageStartDate = new DateTime(2026, 12, 1),
            FiscalAdjustmentsEnabled = adjustmentsEnabled,
        });
        await _s.Db.SaveChangesAsync();

        var usages = new UsageService(_s.Db, NullLogger<UsageService>.Instance);
        _saleUsage = (await _s.Db.Context.Usages.AsNoTracking().SingleAsync()).Code;
        _complementUsage = (await usages.CreateAsync(new UsageModel
        {
            Name = "Complemento de preço", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5102",
            CfopOutgoingOutState = "6102",
        })).Code;

        _origin = await OriginAsync();
    }

    /// <summary>NF de venda emitida pelo Siagro no SAP, confirmada e autorizada, alocada no contrato do cenário.</summary>
    private async Task<SalesInvoice> OriginAsync(string number = "9876", Action<SalesInvoice>? configure = null)
    {
        var origin = _s.Invoice();
        origin.InvoiceNumber = $"00000{number}";
        origin.TaxDocumentNumber = number;
        origin.InvoiceDate = new DateTime(2026, 12, 10);
        origin.InvoiceStatus = InvoiceStatus.Confirmed;
        origin.NfeStatus = NfeStatus.Authorized;
        origin.SapDraftEntry = OriginDraftEntry;
        origin.SapDocEntry = OriginDocEntry;
        origin.PaymentConditionCode = 1;
        var item = origin.Items.Single();
        item.UsageCode = _saleUsage;
        configure?.Invoke(origin);

        _s.Db.Context.SalesInvoices.Add(origin);
        foreach (var line in origin.Items)
            _s.Db.Context.SalesContractsAllocations.Add(new SalesContractAllocation
            {
                Key = Guid.NewGuid(), SalesContractKey = _s.Contract.Key, SalesInvoiceItemKey = line.Key!.Value,
                Volume = line.Quantity, InvoiceUnitPrice = line.UnitPrice, ContractPrice = line.UnitPrice,
                Origin = SalesContractAllocationOrigin.Billing, OwnsDeliveryDifference = true,
            });
        if (!await _sapErp.SapInvoiceLines.AnyAsync(l => l.DocEntry == OriginDocEntry))
        {
            _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
            {
                DocEntry = OriginDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = OriginKg, Price = OriginPrice,
            });
            await _sapErp.SaveChangesAsync();
        }

        await _s.Db.SaveChangesAsync();
        return origin;
    }

    private async Task UpdateOriginAsync(Action<SalesInvoice> change)
    {
        var stored = await _s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == _origin.Key);
        change(stored);
        await _s.Db.SaveChangesAsync();
    }

    /// <param name="titles">Com os serviços de título do documento (firme/devolução e sem contrato), como no container.</param>
    private FiscalAdjustmentsCreateService Service(string erp = "SAPB1", bool failCommit = false,
        ISalesInvoiceErpDraft? erpDraft = null, bool titles = false, IFiscalAdjustmentLineLock? lineLock = null)
    {
        var db = _db;
        var config = TaxTestServices.Config(erp);
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var draft = new SapSalesInvoiceDraftService(db, TaxTestServices.IssuanceGate(db, erp), _s.Sap, _s.Log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, sapErp: _sapErp);
        var create = CreateService(erp);
        var confirm = NfeLoadRefusalTestSeed.ConfirmService(db, erp: erp, erpDraft: draft,
            salesFirmSync: titles ? FinancialDocumentTestServices.SalesFirmSync(db, erp: erp) : null,
            salesNoContract: titles ? FinancialDocumentTestServices.SalesNoContract(db, erp: erp) : null);
        var links = new FiscalAdjustmentLinksService(db.Context, config, new FakeNfeNumberReservationService { NonReentrant = true });

        _saves.Steps.Clear();
        Transaction = new Recorder(db, _saves, _s.DatabaseName, failCommit);
        return new FiscalAdjustmentsCreateService(Transaction, config, create, confirm, links, usages, erpDraft ?? draft,
            TaxTestServices.IssuanceGate(db, erp), new BrasiliaClock(), NullLogger<FiscalAdjustmentsCreateService>.Instance,
            lineLock);
    }

    /// <summary>A criação do documento como no container: com a configuração do modo (SAPB1 decide a tolerância de CFOP).</summary>
    private SalesInvoicesCreateService CreateService(string erp)
    {
        var db = _db;
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var partners = new FakeBusinessPartnerService(
            names: new Dictionary<string, string> { [SapDraftBillingScenario.CardCode] = "CLIENTE TESTE" },
            states: new Dictionary<string, string> { [SapDraftBillingScenario.CardCode] = "RS" });
        return new SalesInvoicesCreateService(
            db, partners, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
            new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages, TaxTestServices.Config(erp), TaxTestServices.IssuanceGate(db, erp)),
            new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.FiscalComplement(db, erp),
            NullLogger<SalesInvoicesCreateService>.Instance, configuration: TaxTestServices.Config(erp));
    }

    private FiscalAdjustmentCreateRequest Complement(decimal amount = 1_000m, decimal quantity = 0m) =>
        new(SalesInvoiceType.Complement, _origin.Key, null, _complementUsage, quantity, amount, null, null, null, []);

    private FiscalAdjustmentCreateRequest FiscalReturn(decimal quantity = 1_000m) =>
        new(SalesInvoiceType.FiscalReturn, _origin.Key, null, null, quantity, 0m, null, null, null, []);

    private Guid OriginItemKey => _origin.Items.Single().Key!.Value;

    private FiscalAdjustmentAllocation Allocation(decimal kg, decimal amount) => new(OriginItemKey, _s.Contract.Key, kg, amount);

    private void NextDraft(decimal total, string cfop = "5102") =>
        _s.Sap.NextDraft = new SapDocumentResult(DraftEntry, null, total, null, null, [new SapDocumentLineResult("RTS-0001", cfop)]);

    private async Task<SalesInvoice> StoredAsync(Guid key)
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
    }

    private async Task<(int Invoices, int Items, int Links, int Titles, int Allocations)> CountsAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return (await context.SalesInvoices.CountAsync(), await context.SalesInvoicesItems.CountAsync(),
            await context.FiscalCoverageLinks.CountAsync(), await context.FinancialDocuments.CountAsync(),
            await context.SalesContractsAllocations.CountAsync());
    }

    private async Task<string> RefusedAsync(FiscalAdjustmentCreateRequest request, string erp = "SAPB1")
    {
        var before = await CountsAsync();
        var e = await Assert.ThrowsAnyAsync<Exception>(() => Service(erp).ExecuteAsync(request, User));
        Assert.True(e is DefaultException or NotFoundException, $"{e.GetType().Name}: {e.Message}");
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(before, await CountsAsync());
        return e.Message;
    }

    // ------------------------------------------------------------------ regra 1: chave ligada, SAPB1

    [Theory]
    [InlineData(false, true, "SAPB1")]
    [InlineData(true, false, "SAPB1")]
    [InlineData(true, true, "STANDALONE")]
    public async Task Disabled_flag_refuses_creation(bool adjustments, bool coverage, string erp)
    {
        await SeedAsync(adjustments, coverage);

        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(Complement(), erp));
    }

    // ------------------------------------------------------------------ regra 2: tipo

    [Theory]
    [InlineData(SalesInvoiceType.Normal)]
    [InlineData(SalesInvoiceType.Return)]
    [InlineData(SalesInvoiceType.IcmsComplement)]
    public async Task Only_complement_and_fiscal_return_are_created(SalesInvoiceType type)
    {
        await SeedAsync();

        Assert.Equal("O ajuste fiscal é complemento ou devolução fiscal.", await RefusedAsync(Complement() with { Type = type }));
    }

    // ------------------------------------------------------------------ regra 3: NF citada

    [Fact]
    public async Task Cited_note_must_exist()
    {
        await SeedAsync();

        Assert.Equal("NF citada não encontrada.", await RefusedAsync(Complement() with { OriginInvoiceKey = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Cited_note_must_be_a_normal_sale()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.InvoiceType = SalesInvoiceType.Return);

        Assert.Equal("A NF 9876 não é uma nota de venda normal.", await RefusedAsync(Complement()));
    }

    [Theory]
    [InlineData(InvoiceStatus.Cancelled, NfeStatus.Authorized)]
    [InlineData(InvoiceStatus.Confirmed, NfeStatus.Cancelled)]
    public async Task Cited_note_must_be_alive(InvoiceStatus status, NfeStatus nfe)
    {
        await SeedAsync();
        await UpdateOriginAsync(o => (o.InvoiceStatus, o.NfeStatus) = (status, nfe));

        Assert.Equal("A NF 9876 está cancelada ou com a confirmação estornada.", await RefusedAsync(Complement()));
    }

    [Fact]
    public async Task Cited_note_must_be_confirmed()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.InvoiceStatus = InvoiceStatus.Pending);

        Assert.Equal("A NF 9876 não está confirmada.", await RefusedAsync(Complement()));
    }

    // ------------------------------------------------------------------ esboço obrigatório

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Branch_that_does_not_issue_nfe_through_siagro_is_refused(SalesInvoiceType type)
    {
        await SeedAsync();
        var branch = await _s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesNfe = false;
        await _s.Db.SaveChangesAsync();
        var request = type == SalesInvoiceType.Complement ? Complement() : FiscalReturn();

        Assert.Equal("A filial 01 não emite NF-e pelo Siagro: ajuste fiscal não emitido.",
            await RefusedAsync(request with { Allocations = [Allocation(0m, 1_000m)] }));
        Assert.Null(Transaction!.Steps.FirstOrDefault());
    }

    [Fact]
    public async Task Draft_service_that_creates_nothing_rolls_back_everything()
    {
        await SeedAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(erpDraft: new NullSalesInvoiceErpDraft())
                .ExecuteAsync(Complement() with { Allocations = [Allocation(0m, 1_000m)] }, User));

        Assert.Equal("O esboço do ajuste fiscal não foi criado no SAP: ajuste fiscal não emitido.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Complement_needs_the_cited_note_in_the_sap()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.SapDocEntry = null);

        Assert.Equal("A NF 9876 não tem nota no SAP.", await RefusedAsync(Complement()));
    }

    [Fact]
    public async Task Complement_does_not_need_the_note_issued_by_siagro()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.SapDraftEntry = null);
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement(), User);

        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Fiscal_return_needs_the_note_issued_by_siagro(bool hasDraft, bool hasDoc)
    {
        await SeedAsync();
        await UpdateOriginAsync(o =>
        {
            o.SapDraftEntry = hasDraft ? OriginDraftEntry : null;
            o.SapDocEntry = hasDoc ? OriginDocEntry : null;
        });

        Assert.Equal(
            "A NF 9876 não foi emitida pelo Siagro: a devolução fiscal própria precisa de nota emitida por ele.",
            await RefusedAsync(FiscalReturn()));
    }

    // ------------------------------------------------------------------ regra 4: linha de origem

    [Fact]
    public async Task Note_with_many_lines_needs_the_line()
    {
        await SeedAsync();
        _origin = await OriginAsync("9877", o => o.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1_000m, UnitPrice = OriginPrice,
            SalesContractKey = _s.Contract.Key, UsageCode = _saleUsage,
        }));

        Assert.Equal("Informe a linha da NF.", await RefusedAsync(Complement()));
    }

    [Fact]
    public async Task Line_of_another_note_is_refused()
    {
        await SeedAsync();
        var other = await OriginAsync("9877");

        Assert.Equal("A linha informada não é da NF 9876.",
            await RefusedAsync(Complement() with { OriginItemKey = other.Items.Single().Key }));
    }

    [Fact]
    public async Task Informed_line_is_used()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with { OriginItemKey = OriginItemKey }, User);

        Assert.Equal(OriginItemKey, (await StoredAsync(key)).Items.Single().SalesInvoiceItemOriginKey);
    }

    // ------------------------------------------------------------------ regra 5: carga

    [Fact]
    public async Task Load_must_be_the_load_of_the_cited_note()
    {
        await SeedAsync();

        Assert.Equal("A NF 9876 não é desta carga.", await RefusedAsync(Complement() with { ShipmentLoadKey = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Load_of_the_cited_note_is_kept_on_the_document()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with { ShipmentLoadKey = _s.Load.Key }, User);

        Assert.Equal(_s.Load.Key, (await StoredAsync(key)).ShipmentLoadKey);
    }

    // ------------------------------------------------------------------ I2: pela carga, sem a permissão, só entregas da carga

    /// <summary>Outra venda do mesmo cliente e contrato, fora da carga do cenário: uma entrega que a tela avulsa alcança.</summary>
    private async Task<Guid> DeliveryOutsideTheLoadAsync()
    {
        var other = await OriginAsync("9877", o => o.ShipmentLoadKey = null);
        return other.Items.Single().Key!.Value;
    }

    private const string ForbiddenMessage = "Você não tem permissão para ajustes fiscais.";

    [Fact]
    public async Task Without_the_permission_an_allocation_outside_the_load_is_forbidden()
    {
        await SeedAsync();
        var outside = await DeliveryOutsideTheLoadAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<ForbiddenException>(() => Service().ExecuteAsync(
            Complement() with
            {
                ShipmentLoadKey = _s.Load.Key,
                Allocations = [Allocation(0m, 500m), new FiscalAdjustmentAllocation(outside, _s.Contract.Key, 0m, 500m)],
            }, User, canManage: false));

        Assert.Equal(ForbiddenMessage, e.Message);
        Assert.Null(Transaction!.Steps.FirstOrDefault());
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Without_the_permission_an_allocation_on_the_load_is_emitted()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(
            Complement() with { ShipmentLoadKey = _s.Load.Key, Allocations = [Allocation(0m, 1_000m)] }, User,
            canManage: false);

        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Without_the_permission_and_without_a_load_creation_is_forbidden()
    {
        await SeedAsync();

        var e = await Assert.ThrowsAsync<ForbiddenException>(() =>
            Service().ExecuteAsync(Complement(), User, canManage: false));

        Assert.Equal(ForbiddenMessage, e.Message);
    }

    [Fact]
    public async Task With_the_permission_an_allocation_outside_the_load_is_emitted()
    {
        await SeedAsync();
        var outside = await DeliveryOutsideTheLoadAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with
        {
            ShipmentLoadKey = _s.Load.Key,
            Allocations = [new FiscalAdjustmentAllocation(outside, _s.Contract.Key, 0m, 1_000m)],
        }, User);

        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task The_same_delivery_and_contract_twice_is_refused()
    {
        await SeedAsync();

        Assert.Equal("A entrega 9876 aparece mais de uma vez no rateio.", await RefusedAsync(Complement() with
        {
            Allocations = [Allocation(0m, 500m), Allocation(0m, 500m)],
        }));
    }

    private sealed class Perms(params string[] granted) : SiagroB1.Application.Interfaces.IUserPermissions
    {
        public Task<bool> HasAsync(string username, string permissionCode) => Task.FromResult(granted.Contains(permissionCode));
        public Task<List<string>> GetAsync(string username) => Task.FromResult(granted.ToList());
        public Task<bool> HasRoleAsync(string username, string roleCode) => Task.FromResult(granted.Contains("ROLE:" + roleCode));
    }

    /// <summary>
    /// Pelo controller (a requisição como chega da API, com o serviço real): sem a permissão, a entrega fora da carga é 403
    /// com a mensagem, e nada é gravado; com a permissão, ou ADMIN, a mesma requisição emite.
    /// </summary>
    [Theory]
    [InlineData(new string[0], 403)]
    [InlineData(new[] { SiagroB1.Application.Interfaces.PermissionCodes.FiscalAdjustmentManage }, 200)]
    [InlineData(new[] { "ROLE:" + SiagroB1.Domain.Constants.Roles.Admin }, 200)]
    public async Task Controller_answers_403_for_an_allocation_outside_the_load_without_the_permission(string[] granted, int status)
    {
        await SeedAsync();
        var outside = await DeliveryOutsideTheLoadAsync();
        NextDraft(1_000m);
        var before = await CountsAsync();
        var coverage = new FiscalCoverageSummaryService(_db.Context,
            new SiagroB1.Application.Services.SalesContracts.SalesContractsFixedVolumeService(_db.Context),
            TaxTestServices.Config("SAPB1"), new Perms(granted));
        var controller = new SiagroB1.Web.Actions.FiscalCoverage.FiscalAdjustmentsCreateController(Service(), coverage)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, User)], "test")),
                },
            },
        };

        var result = await controller.PostAsync(new Microsoft.AspNetCore.OData.Formatter.ODataActionParameters
        {
            ["Type"] = "Complement", ["OriginInvoiceKey"] = _origin.Key, ["UsageCode"] = _complementUsage,
            ["Amount"] = 1_000d, ["ShipmentLoadKey"] = _s.Load.Key,
            ["DeliveryItemKeys"] = new List<Guid> { outside }, ["SalesContractKeys"] = new List<Guid> { _s.Contract.Key },
            ["Quantities"] = new List<double> { 0d }, ["Amounts"] = new List<double> { 1_000d },
        });

        var actual = result switch
        {
            Microsoft.AspNetCore.Mvc.ObjectResult o => o.StatusCode ?? 200,
            _ => throw new InvalidOperationException(result.GetType().Name),
        };
        Assert.Equal(status, actual);
        if (status == 403)
        {
            Assert.Equal(ForbiddenMessage, ((Microsoft.AspNetCore.Mvc.ObjectResult)result).Value);
            Assert.Equal(before, await CountsAsync());
        }
    }

    // ------------------------------------------------------------------ regra 6: complemento

    [Fact]
    public async Task Complement_needs_a_usage()
    {
        await SeedAsync();

        Assert.Equal("Informe a utilização do complemento.", await RefusedAsync(Complement() with { UsageCode = null }));
    }

    [Fact]
    public async Task Complement_usage_must_exist_in_the_sap()
    {
        await SeedAsync();

        Assert.Equal("A utilização 999 não existe no SAP.", await RefusedAsync(Complement() with { UsageCode = 999 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Complement_needs_a_positive_amount(decimal amount)
    {
        await SeedAsync();

        Assert.Equal("Informe o valor do complemento.", await RefusedAsync(Complement(amount)));
    }

    [Fact]
    public async Task Complement_quantity_is_not_negative()
    {
        await SeedAsync();

        Assert.Equal("A quantidade do complemento não pode ser negativa.", await RefusedAsync(Complement(quantity: -1m)));
    }

    [Fact]
    public async Task Value_only_complement_is_one_unit_at_full_price()
    {
        await SeedAsync();
        NextDraft(1_234.56m);

        var key = await Service().ExecuteAsync(Complement(1_234.56m), User);

        var line = (await StoredAsync(key)).Items.Single();
        Assert.Equal((1m, 1_234.56m, true), (line.Quantity, line.UnitPrice, line.ValueOnly));
        Assert.Equal(SapDraftLine.Priced("SOJA", 1m, 1_234.56m, "02", _complementUsage),
            Assert.Single(Assert.Single(_s.Sap.CreatedDrafts).DocumentLines));
    }

    /// <summary>
    /// Follow-up 3 (decisão do usuário, I4/D-C): o SAP guarda o preço com 6 casas. R$ 999,99 em 30.000 kg é 0,033333 exato:
    /// nota e título saem pelo mesmo valor.
    /// </summary>
    [Fact]
    public async Task Complement_with_quantity_prices_amount_over_quantity_with_six_decimals()
    {
        await SeedAsync();
        NextDraft(999.99m);

        var key = await Service().ExecuteAsync(Complement(999.99m, 30_000m), User);

        var line = (await StoredAsync(key)).Items.Single();
        Assert.Equal((30_000m, 0.033333m, false), (line.Quantity, line.UnitPrice, line.ValueOnly));
        Assert.Equal(999.99m, line.Total);
    }

    [Fact]
    public async Task Complement_with_an_exact_unit_price_is_accepted()
    {
        await SeedAsync();
        NextDraft(2_500m);

        var key = await Service().ExecuteAsync(Complement(2_500m, 1_000m), User);

        var line = (await StoredAsync(key)).Items.Single();
        Assert.Equal((1_000m, 2.5m, 2_500m), (line.Quantity, line.UnitPrice, line.Total));
    }

    /// <summary>
    /// R$ 1.000,00 em 30.000 kg: com preço de 6 casas o SAP faz 0,033333 × 30.000 = 999,99, e a nota sairia um centavo
    /// abaixo do título. Recusa antes de numerar e antes do SAP; nada gravado.
    /// </summary>
    [Fact]
    public async Task Complement_whose_amount_does_not_close_with_a_six_decimal_price_is_refused()
    {
        await SeedAsync();
        var before = await CountsAsync();

        Assert.Equal(
            "O valor R$ 1.000,00 não fecha com a quantidade 30.000,000: com preço de 6 casas a nota sairia por R$ 999,99. " +
            "Ajuste o valor ou emita um complemento só de valor.",
            await RefusedAsync(Complement(1_000m, 30_000m)));
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    /// <summary>
    /// Follow-up 3b: produto que termina em meio centavo. 1.500,04 / 15.000 → preço 0,100003 → 1.500,045: meio para o par
    /// dá 1.500,04, meio para longe do zero dá 1.500,05. O arredondamento do SAP nesse empate não foi conferido: só fecha
    /// quando os dois dão o valor pedido; a mensagem mostra o que não é o pedido.
    /// </summary>
    [Theory]
    [InlineData("1500.04", "15000", "1.500,04", "15.000,000", "1.500,05")]
    [InlineData("0.04", "15000", "0,04", "15.000,000", "0,05")]
    public async Task Complement_whose_product_ends_in_half_a_cent_is_refused(string amount, string quantity,
        string amountText, string quantityText, string sapText)
    {
        await SeedAsync();
        var before = await CountsAsync();

        Assert.Equal(
            $"O valor R$ {amountText} não fecha com a quantidade {quantityText}: com preço de 6 casas a nota sairia por " +
            $"R$ {sapText}. Ajuste o valor ou emita um complemento só de valor.",
            await RefusedAsync(Complement(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture),
                decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Complement_whose_six_decimal_price_rounds_to_zero_is_refused()
    {
        await SeedAsync();

        Assert.Equal(
            "O valor R$ 1,00 não fecha com a quantidade 3.000.000,000: com preço de 6 casas a nota sairia por R$ 0,00. " +
            "Ajuste o valor ou emita um complemento só de valor.",
            await RefusedAsync(Complement(1m, 3_000_000m)));
    }

    [Fact]
    public async Task Complement_payment_condition_is_the_informed_one_or_the_cited_notes()
    {
        await SeedAsync();
        NextDraft(1_000m);
        var informed = await Service().ExecuteAsync(Complement() with { PaymentConditionCode = 7 }, User);
        _s.Sap.CreatedDrafts.Clear();
        NextDraft(1_000m);
        var inherited = await Service().ExecuteAsync(Complement(), User);

        Assert.Equal(7, (await StoredAsync(informed)).PaymentConditionCode);
        Assert.Equal(1, (await StoredAsync(inherited)).PaymentConditionCode);
    }

    [Fact]
    public async Task Complement_without_payment_condition_is_refused()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.PaymentConditionCode = null);

        Assert.Equal("Informe a condição de pagamento.", await RefusedAsync(Complement()));
    }

    // ------------------------------------------------------------------ regra 7: devolução fiscal

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Fiscal_return_needs_a_quantity(decimal quantity)
    {
        await SeedAsync();

        Assert.Equal("Informe a quantidade a devolver.", await RefusedAsync(FiscalReturn(quantity)));
    }

    [Fact]
    public async Task Fiscal_return_takes_price_and_usage_from_the_origin_line_and_ignores_the_amount()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");

        var key = await Service().ExecuteAsync(FiscalReturn(1_000m) with { Amount = 5m, UsageCode = _complementUsage }, User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal((1_000m, OriginPrice, _saleUsage, false), (line.Quantity, line.UnitPrice, line.UsageCode, line.ValueOnly));
        Assert.True(stored.IsNfeReturn);
        Assert.Null(stored.PaymentConditionCode);
        Assert.Equal((1_000m, 1_000m), (stored.GrossWeight, stored.NetWeight));
        Assert.Equal("DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 9876", stored.TaxPayerComments);
        Assert.Equal(DraftEntry, stored.SapDraftEntry);
        Assert.Equal("oCreditNotes", Assert.Single(_s.Sap.CreatedDrafts).DocObjectCode);
    }

    /// <summary>E2E F1: o texto da devolução fiscal (padrão ou informado) chega ao esboço da nota de crédito.</summary>
    [Theory]
    [InlineData(null, "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 9876")]
    [InlineData("  Devolução simbólica parcial  ", "Devolução simbólica parcial")]
    public async Task Fiscal_return_text_reaches_the_sap_draft(string? informed, string expected)
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");

        await Service().ExecuteAsync(FiscalReturn(1_000m) with { TaxPayerComments = informed }, User);

        Assert.Equal(expected, Assert.Single(_s.Sap.CreatedDrafts).ClosingRemarks);
    }

    // ------------------------------------------------------------------ texto e casas decimais (M3 e M5 da revisão final)

    /// <summary>
    /// M3: o texto vai inteiro para a coluna (VARCHAR(5000), o limite do infCpl da NF-e) e para o ClosingRemarks do esboço;
    /// passar disso estourava no SaveChanges depois do esboço criado no SAP. Recusa antes de qualquer coisa.
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Tax_payer_text_longer_than_the_column_is_refused(SalesInvoiceType type)
    {
        await SeedAsync();
        var request = type == SalesInvoiceType.Complement ? Complement() : FiscalReturn();

        Assert.Equal("O texto fiscal passa de 5.000 caracteres.",
            await RefusedAsync(request with { TaxPayerComments = new string('x', 5_001) }));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Tax_payer_text_at_the_limit_after_trimming_is_accepted()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var text = new string('x', 5_000);

        await Service().ExecuteAsync(FiscalReturn(1_000m) with { TaxPayerComments = $"  {text}  " }, User);

        Assert.Equal(text, Assert.Single(_s.Sap.CreatedDrafts).ClosingRemarks);
    }

    /// <summary>M5: o valor e a quantidade não são arredondados em silêncio — o documento sairia com outro número.</summary>
    [Fact]
    public async Task Complement_amount_with_more_than_two_decimals_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Informe o valor com até 2 casas decimais.", await RefusedAsync(Complement(1_000.005m)));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Complement_quantity_with_more_than_three_decimals_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Informe a quantidade com até 3 casas decimais.", await RefusedAsync(Complement(1_000m, 30_000.0005m)));
    }

    [Fact]
    public async Task Fiscal_return_quantity_with_more_than_three_decimals_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Informe a quantidade com até 3 casas decimais.", await RefusedAsync(FiscalReturn(1_000.0004m)));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Trailing_zeros_beyond_the_scale_are_not_extra_decimals()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement(1_000.000m, 40_000.0000m), User);

        Assert.Equal((40_000m, 1_000m), (await StoredAsync(key)).Items.Single() is var l ? (l.Quantity, l.Total) : default);
    }

    // ------------------------------------------------------------------ follow-up 2: natureza sem CFOP (SAP real)

    /// <summary>
    /// Na base real do cliente as utilizações de complemento (U_finNfe=2) não têm CFOP no OUSG: o SAP tira o CFOP do código
    /// de imposto. Natureza assim, criada aqui.
    /// </summary>
    private async Task<int> UsageWithoutCfopAsync(string name = "Compl. EXP Valor") =>
        (await new UsageService(_s.Db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = name, Direction = UsageDirection.Outgoing,
        })).Code;

    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    [Theory]
    [InlineData(0)]
    [InlineData(40_000)]
    public async Task Sapb1_complement_with_a_usage_without_cfop_is_issued_and_sap_decides_the_cfop(int quantity)
    {
        await SeedAsync();
        var usage = await UsageWithoutCfopAsync();
        NextDraft(1_000m, cfop: "5102");

        var key = await Service().ExecuteAsync(Complement(1_000m, quantity) with { UsageCode = usage }, User);

        // O esboço não leva CFOP (nem vazio, nem zero): quem decide é o SAP, pelo código de imposto.
        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.DoesNotContain("cfop", Json(draft), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(usage, Assert.Single(draft.DocumentLines).Usage);
        // A linha fica com o CFOP que o SAP decidiu, como no faturamento de romaneio.
        Assert.Equal("5102", (await StoredAsync(key)).Items.Single().Cfop);
    }

    [Fact]
    public async Task Sapb1_fiscal_return_whose_origin_usage_has_no_cfop_is_issued_and_sap_decides_the_cfop()
    {
        await SeedAsync();
        var usage = await UsageWithoutCfopAsync("VENDA SEM CFOP");
        await UpdateOriginAsync(o => o.Items.Single().UsageCode = usage);
        NextDraft(1_000m * OriginPrice, "1202");

        var key = await Service().ExecuteAsync(FiscalReturn(1_000m), User);

        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal("oCreditNotes", draft.DocObjectCode);
        Assert.DoesNotContain("cfop", Json(draft), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1202", (await StoredAsync(key)).Items.Single().Cfop);
    }

    /// <summary>A natureza COM CFOP segue igual: resolvida pelo cadastro e trocada pela do SAP depois do esboço.</summary>
    [Fact]
    public async Task Sapb1_complement_with_a_usage_with_cfop_is_unchanged()
    {
        await SeedAsync();
        NextDraft(1_000m, cfop: "5949");

        var key = await Service().ExecuteAsync(Complement(1_000m), User);

        Assert.DoesNotContain("cfop", Json(Assert.Single(_s.Sap.CreatedDrafts)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("5949", (await StoredAsync(key)).Items.Single().Cfop);
    }

    private SalesInvoice DirectDocument(SalesInvoiceType type, int usage)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = _origin.BranchCode, CardCode = _origin.CardCode, InvoiceType = type,
            InvoiceDate = new DateTime(2026, 12, 22), SalesInvoiceOriginKey = type == SalesInvoiceType.Normal ? null : _origin.Key,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 100m,
            UsageCode = usage, ValueOnly = type == SalesInvoiceType.Complement,
        });
        return invoice;
    }

    private const string WithoutCfopPattern = @"^Natureza de operação Compl\. EXP Valor está sem CFOP de saída (dentro|fora) do estado\.$";

    /// <summary>STANDALONE: o mesmo documento de ajuste, pela mesma entrada interna, continua recusado.</summary>
    [Fact]
    public async Task Standalone_fiscal_adjustment_document_with_a_usage_without_cfop_is_still_refused()
    {
        await SeedAsync();
        var usage = await UsageWithoutCfopAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => CreateService("STANDALONE").ExecuteAsync(
            DirectDocument(SalesInvoiceType.Complement, usage), User, fiscalAdjustment: true));

        Assert.Matches(WithoutCfopPattern, e.Message);
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>
    /// SAPB1, venda Normal avulsa (sem romaneio): antes e depois, recusada com a mesma mensagem. A tolerância é só do
    /// complemento e da devolução fiscal (e a do faturamento de romaneio, que já existia).
    /// </summary>
    [Fact]
    public async Task Sapb1_normal_sale_with_a_usage_without_cfop_is_still_refused()
    {
        await SeedAsync();
        var usage = await UsageWithoutCfopAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => CreateService("SAPB1").ExecuteAsync(
            DirectDocument(SalesInvoiceType.Normal, usage), User));

        Assert.Matches(WithoutCfopPattern, e.Message);
        Assert.Equal(before, await CountsAsync());
    }

    // ------------------------------------------------------------------ natureza que exige contrato (E2E D1)

    /// <summary>
    /// Natureza de venda que exige contrato no item, como a 70 "VENDA DE PRODUCAO" da Yokotobi. A linha do ajuste fiscal
    /// nasce sem contrato de propósito (o vínculo com o contrato é o rateio): a exigência não vale para ela.
    /// </summary>
    private async Task<int> ContractUsageAsync() =>
        (await new UsageService(_s.Db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "VENDA DE PRODUCAO", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5101",
            CfopOutgoingOutState = "6101", ContractBalanceEffect = ContractBalanceEffect.Consume, RequiresContract = true,
        })).Code;

    [Fact]
    public async Task Fiscal_return_inheriting_a_usage_that_requires_contract_is_issued()
    {
        await SeedAsync();
        var usage = await ContractUsageAsync();
        await UpdateOriginAsync(o => o.Items.Single().UsageCode = usage);
        NextDraft(1_000m * OriginPrice, "1202");

        var key = await Service().ExecuteAsync(FiscalReturn(1_000m), User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal((usage, (Guid?)null), (line.UsageCode, line.SalesContractKey));
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Equal(DraftEntry, stored.SapDraftEntry);
    }

    [Fact]
    public async Task Complement_with_a_usage_that_requires_contract_is_issued()
    {
        await SeedAsync();
        var usage = await ContractUsageAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with { UsageCode = usage }, User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal((usage, (Guid?)null), (line.UsageCode, line.SalesContractKey));
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Equal(DraftEntry, stored.SapDraftEntry);
    }

    /// <summary>E2E D1, ruling 2a: natureza que exige peso não recusa o complemento, que nunca leva peso (spec §6).</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(40_000)]
    public async Task Complement_with_a_usage_that_requires_weight_is_issued(decimal quantity)
    {
        await SeedAsync();
        var usage = (await new UsageService(_s.Db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "VENDA COM PESO", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5101",
            CfopOutgoingOutState = "6101", RequiresWeight = true,
        })).Code;
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement(1_000m, quantity) with { UsageCode = usage }, User);

        var stored = await StoredAsync(key);
        Assert.Equal((usage, 0m, 0m), (stored.Items.Single().UsageCode, stored.GrossWeight, stored.NetWeight));
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Equal(DraftEntry, stored.SapDraftEntry);
    }

    /// <summary>Devolução de outro documento sobre a mesma linha de origem, gravada como já existisse.</summary>
    private async Task ReturnOfOriginAsync(SalesInvoiceType type, decimal kg, InvoiceStatus status)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = SapDraftBillingScenario.CardCode, BranchCode = "01", InvoiceType = type,
            InvoiceStatus = status, InvoiceNumber = $"R{Guid.NewGuid():N}"[..9], InvoiceDate = new DateTime(2026, 12, 15),
            SalesInvoiceOriginKey = _origin.Key, IsNfeReturn = true, TaxDocumentKind = TaxDocumentKind.Nfe,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = kg, UnitPrice = OriginPrice,
            SalesInvoiceItemOriginKey = OriginItemKey,
        });
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Fiscal_return_ceiling_counts_live_physical_and_fiscal_returns()
    {
        await SeedAsync();
        await ReturnOfOriginAsync(SalesInvoiceType.Return, 30_000m, InvoiceStatus.Confirmed);
        await ReturnOfOriginAsync(SalesInvoiceType.FiscalReturn, 5_000m, InvoiceStatus.Pending);
        await ReturnOfOriginAsync(SalesInvoiceType.Return, 5_000m, InvoiceStatus.Cancelled);

        Assert.Equal("A devolução passa do que resta da NF: 5.000,000 KG.", await RefusedAsync(FiscalReturn(5_000.002m)));

        NextDraft(5_000m * OriginPrice, "1202");
        var key = await Service().ExecuteAsync(FiscalReturn(5_000m), User);
        Assert.Equal(5_000m, (await StoredAsync(key)).Items.Single().Quantity);
    }

    // ------------------------------------------------------------------ D-B: dois "Emitir" ao mesmo tempo

    /// <summary>
    /// Trava da linha que registra o passo no protocolo e, ao ser concedida, pode simular o que a outra emissão gravou
    /// enquanto esta esperava (no SQL Server, a segunda requisição só passa da trava depois do commit da primeira).
    /// </summary>
    private sealed class RecordingLineLock(List<string> steps, Func<Task>? whileWaiting = null) : IFiscalAdjustmentLineLock
    {
        public List<Guid> Keys { get; } = [];

        public Task LockAccessKeyAsync(string accessKey, CancellationToken ct = default) => Task.CompletedTask;

        public Task LockCustomerNumberAsync(string cardCode, string number, string series, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task LockAsync(Guid salesInvoiceItemKey, CancellationToken ct = default)
        {
            steps.Add("Lock");
            Keys.Add(salesInvoiceItemKey);
            if (whileWaiting is not null) await whileWaiting();
        }
    }

    [Fact]
    public async Task Fiscal_return_locks_the_cited_line_inside_the_transaction_before_anything_is_written()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var lineLock = new RecordingLineLock(_saves.Steps);

        await Service(lineLock: lineLock).ExecuteAsync(FiscalReturn(1_000m), User);

        Assert.Equal([OriginItemKey], lineLock.Keys);
        Assert.Equal(["Begin", "Lock"], Transaction!.Steps.Take(2));
        Assert.Equal("Commit", Transaction.Steps.Last());
    }

    [Fact]
    public async Task Fiscal_return_rereads_the_ceiling_after_the_lock_and_refuses_what_the_other_issue_consumed()
    {
        await SeedAsync();
        NextDraft(20_000m * OriginPrice, "1202");
        // 40.000 kg na NF; enquanto esta emissão esperava a trava, outra gravou uma devolução fiscal de 30.000 kg.
        var lineLock = new RecordingLineLock(_saves.Steps,
            () => ReturnOfOriginAsync(SalesInvoiceType.FiscalReturn, 30_000m, InvoiceStatus.Confirmed));
        var service = Service(lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(FiscalReturn(20_000m), User));

        Assert.Equal("A devolução passa do que resta da NF: 10.000,000 KG.", e.Message);
        Assert.Equal(["Begin", "Lock", "Rollback"], Transaction!.Steps);
        // Só a devolução da "outra emissão" a mais; desta, nada.
        Assert.Equal((before.Invoices + 1, before.Items + 1), ((await CountsAsync()).Invoices, (await CountsAsync()).Items));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    /// <summary>Follow-up D-P4-1: a emissão do ajuste fiscal mantém o próprio texto de trava esgotada.</summary>
    [Fact]
    public async Task Fiscal_return_keeps_its_own_busy_text_when_the_line_lock_times_out()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var before = await CountsAsync();
        var lineLock = new RecordingLineLock(_saves.Steps, () => throw new FiscalAdjustmentLineBusyException());

        var e = await Assert.ThrowsAsync<FiscalAdjustmentLineBusyException>(() =>
            Service(lineLock: lineLock).ExecuteAsync(FiscalReturn(1_000m), User));

        Assert.Equal("Outro ajuste fiscal da mesma NF está sendo emitido. Tente de novo em instantes.", e.Message);
        Assert.Equal(["Begin", "Lock", "Rollback"], Transaction!.Steps);
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Complement_does_not_take_the_line_lock()
    {
        await SeedAsync();
        NextDraft(1_000m);
        var lineLock = new RecordingLineLock(_saves.Steps);

        await Service(lineLock: lineLock).ExecuteAsync(Complement(), User);

        Assert.Empty(lineLock.Keys);
    }

    [Fact]
    public void Line_lock_sql_carries_the_lock_timeout_and_the_row_update_lock()
    {
        Assert.StartsWith("SET LOCK_TIMEOUT 20000;", SqlServerFiscalAdjustmentLineLock.Sql);
        Assert.Equal("20000", SqlServerFiscalAdjustmentLineLock.LockTimeoutMs);
        // Abaixo do tempo de comando padrão (30 s): quem responde é a trava (1222 → mensagem de ocupado), não o timeout.
        Assert.True(int.Parse(SqlServerFiscalAdjustmentLineLock.LockTimeoutMs) < 30_000);
        Assert.Contains("SALES_INVOICES_ITEMS WITH (UPDLOCK, ROWLOCK) WHERE [Key] = @key", SqlServerFiscalAdjustmentLineLock.Sql);
    }

    public static TheoryData<bool> Wrapped => new() { false, true };

    /// <summary>
    /// O que ainda escapar como conflito de concorrência otimista (o título firme da NF citada, compensado pela outra
    /// devolução) é recusa de negócio, não 500; e nada fica gravado. O conflito chega cru (confirmação) ou embrulhado em
    /// ApplicationException (criação).
    /// </summary>
    [Theory]
    [MemberData(nameof(Wrapped))]
    public async Task Concurrency_conflict_becomes_a_business_refusal_and_leaves_nothing(bool wrapped)
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var service = Service(titles: true);
        var before = await CountsAsync();
        Exception conflict = new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0 row(s)");
        _saves.FailAtSave = 2; // a primeira gravação da confirmação
        _saves.Failure = wrapped ? new ApplicationException(conflict.Message, conflict) : conflict;

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            service.ExecuteAsync(FiscalReturn(1_000m) with { Allocations = [Allocation(1_000m, 90_000m)] }, User));

        Assert.Equal("Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    private static Microsoft.Data.SqlClient.SqlException Sql(int number) =>
        SiagroB1.Application.Tests.FiscalStock.FiscalStockPeriodsServiceTests.FakeSqlException(number);

    public static TheoryData<string> DeadlockChains => new() { "raw", "DbUpdateException", "ApplicationException" };

    /// <summary>
    /// Follow-up 1 (revisão de 96c800c5): a trava da linha abre um impasse possível com a confirmação de uma devolução
    /// física da mesma NF (ela tem X na devolução e quer a linha; esta tem U na linha e lê as devoluções). A vítima (1205)
    /// chega crua (leitura) ou embrulhada (gravação; criação relança em ApplicationException): recusa de negócio, nada fica.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeadlockChains))]
    public async Task Deadlock_victim_becomes_a_business_refusal_and_leaves_nothing(string chain)
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var service = Service();
        var before = await CountsAsync();
        Exception deadlock = Sql(1205);
        if (chain != "raw") deadlock = new DbUpdateException("save", deadlock);
        if (chain == "ApplicationException") deadlock = new ApplicationException(deadlock.Message, deadlock);
        _saves.FailAtSave = 2;
        _saves.Failure = deadlock;

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(FiscalReturn(1_000m), User));

        Assert.Equal("Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Other_sql_error_is_not_translated()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var service = Service();
        var before = await CountsAsync();
        _saves.FailAtSave = 2;
        _saves.Failure = new DbUpdateException("save", Sql(547));

        var e = await Assert.ThrowsAsync<DbUpdateException>(() => service.ExecuteAsync(FiscalReturn(1_000m), User));

        Assert.Equal(547, Assert.IsType<Microsoft.Data.SqlClient.SqlException>(e.InnerException).Number);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>O conflito na gravação do esboço (depois de criado no SAP): o esboço é apagado no SAP, nada fica.</summary>
    [Fact]
    public async Task Concurrency_conflict_after_the_sap_draft_deletes_it_and_leaves_nothing()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var service = Service();
        var before = await CountsAsync();
        _saves.FailWhen = context => context.ChangeTracker.Entries<SalesInvoice>()
            .Any(x => x.State == EntityState.Modified && x.Entity.SapDraftEntry == DraftEntry);
        _saves.Failure = new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0 row(s)");

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(FiscalReturn(1_000m), User));

        Assert.Equal("Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.", e.Message);
        Assert.Equal("oCreditNotes", Assert.Single(_s.Sap.CreatedDrafts).DocObjectCode);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    // ------------------------------------------------------------------ regra 8 e 9: documento, confirmação, esboço

    [Fact]
    public async Task Creates_confirmed_complement_with_draft()
    {
        await SeedAsync();
        NextDraft(1_000m);
        var allocationsBefore = (await CountsAsync()).Allocations;

        var key = await Service().ExecuteAsync(Complement(), User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal((SalesInvoiceType.Complement, InvoiceStatus.Confirmed, DraftEntry), (stored.InvoiceType, stored.InvoiceStatus, stored.SapDraftEntry));
        Assert.Equal((SapDraftBillingScenario.CardCode, "CLIENTE TESTE", "01"), (stored.CardCode, stored.CardName, stored.BranchCode));
        Assert.Equal((_origin.Key, OriginItemKey), (stored.SalesInvoiceOriginKey, line.SalesInvoiceItemOriginKey));
        Assert.Equal(("SOJA", "KG", _complementUsage), (line.ItemCode, line.UnitOfMeasureCode, line.UsageCode));
        Assert.Null(line.SalesContractKey);
        Assert.Equal(Today, stored.InvoiceDate);
        Assert.Equal(TaxDocumentKind.Nfe, stored.TaxDocumentKind);
        Assert.False(stored.IsNfeReturn);
        Assert.Null(stored.ShipmentLoadKey);
        Assert.Equal("COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº 9876", stored.TaxPayerComments);
        Assert.Equal(allocationsBefore, (await CountsAsync()).Allocations);
        Assert.Equal("oInvoices", Assert.Single(_s.Sap.CreatedDrafts).DocObjectCode);
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Informed_comments_replace_the_default_text()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with { TaxPayerComments = "AJUSTE DE PREÇO DA SAFRA" }, User);

        Assert.Equal("AJUSTE DE PREÇO DA SAFRA", (await StoredAsync(key)).TaxPayerComments);
    }

    [Fact]
    public async Task Allocations_are_linked_in_the_same_transaction()
    {
        await SeedAsync();
        NextDraft(1_000m);

        var key = await Service().ExecuteAsync(Complement() with { Allocations = [Allocation(0m, 1_000m)] }, User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var link = await context.FiscalCoverageLinks.AsNoTracking().SingleAsync();
        var line = (await StoredAsync(key)).Items.Single();
        Assert.Equal((line.Key, OriginItemKey, _s.Contract.Key, 0m, 1_000m),
            (link.SalesInvoiceItemKey, link.DeliveryItemKey, link.SalesContractKey, link.Quantity, link.Amount));
        Assert.Equal((FiscalCoverageKind.Complement, FiscalCoverageStatus.Pending), (link.Kind, link.Status));
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Fiscal_return_allocation_is_negative()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");

        await Service().ExecuteAsync(FiscalReturn(1_000m) with { Allocations = [Allocation(1_000m, 90_000m)] }, User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var link = await context.FiscalCoverageLinks.AsNoTracking().SingleAsync();
        Assert.Equal((-1_000m, -90_000m, FiscalCoverageKind.FiscalReturn), (link.Quantity, link.Amount, link.Kind));
    }

    /// <summary>
    /// Todas as gravações entre o Begin e o fim (Commit ou Rollback), e nenhuma depois. O esboço no SAP vem por último,
    /// depois do rateio: a recusa do rateio não chega ao SAP.
    /// </summary>
    private void AssertProtocol(string end)
    {
        var steps = Transaction!.Steps;
        Assert.Equal("Begin", steps.First());
        Assert.Equal(end, steps.Last());
        Assert.All(steps.Skip(1).SkipLast(1), s => Assert.Equal("Save", s));
        Assert.DoesNotContain(end == "Commit" ? "Rollback" : "Commit", steps);
    }

    [Fact]
    public async Task Sap_failure_leaves_nothing()
    {
        await SeedAsync();
        _s.Sap.FailCreateWith = new InvalidOperationException("SAP recusou o esboço.");
        var before = await CountsAsync();

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            Service().ExecuteAsync(Complement() with { Allocations = [Allocation(0m, 1_000m)] }, User));

        Assert.Equal("SAP recusou o esboço.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Commit_failure_deletes_the_draft_and_leaves_nothing()
    {
        await SeedAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var before = await CountsAsync();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(failCommit: true).ExecuteAsync(FiscalReturn() with { Allocations = [Allocation(1_000m, 90_000m)] }, User));

        Assert.Equal(["Begin", "Commit", "Rollback"], Transaction!.Steps.Where(s => s != "Save"));
        Assert.Equal(before, await CountsAsync());
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Allocation_refusal_never_reaches_the_sap_and_leaves_nothing()
    {
        await SeedAsync();
        NextDraft(1_000m);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Service().ExecuteAsync(Complement() with { Allocations = [Allocation(0m, 1_000.01m)] }, User));

        Assert.StartsWith("O rateio passa do saldo do documento.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    // ------------------------------------------------------------------ títulos do documento (Tarefa 6, spec §7)

    /// <summary>Firme da NF citada (SAPB1: toda natureza gera), pelo serviço real: 40.000 kg × R$ 90,00 no contrato.</summary>
    private async Task OriginFirmAsync()
    {
        await FinancialDocumentTestServices.SalesFirmSync(_s.Db, erp: "SAPB1").EnqueueSyncAsync([OriginItemKey], User);
        await _s.Db.SaveChangesAsync();
    }

    private sealed record TitleRow(Guid Key, FinancialDocumentOrigin OriginType, FinancialDocumentNature Nature,
        decimal NetAmount, DateTime DueDate, FinancialDocumentStatus Status, decimal SettledAmount, decimal OpenAmount);

    private async Task<List<TitleRow>> TitlesAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return (await context.FinancialDocuments.AsNoTracking().ToListAsync())
            .OrderBy(d => d.Key)
            .Select(d => new TitleRow(d.Key, d.OriginType, d.Nature, d.NetAmount, d.DueDate, d.Status, d.SettledAmount,
                d.OpenAmount))
            .ToList();
    }

    [Fact]
    public async Task Complement_emitted_by_the_service_ends_with_its_title()
    {
        // SAPB1: a condição (GroupNum do SAP) não é procurada na tabela local — uma parcela na data do documento.
        await SeedAsync();
        NextDraft(10_000m);

        var key = await Service(titles: true).ExecuteAsync(Complement(10_000m), User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var title = await context.FinancialDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FinancialDocumentOrigin.SalesInvoiceNoContract, key, 10_000m, Today, FinancialDocumentNature.Firm),
            (title.OriginType, title.OriginKey!.Value, title.NetAmount, title.DueDate, title.Nature));
        Assert.Null(title.SalesContractKey);
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Sap_failure_on_a_complement_with_the_title_services_leaves_no_title()
    {
        await SeedAsync();
        _s.Sap.FailCreateWith = new InvalidOperationException("SAP recusou o esboço.");
        var before = await CountsAsync();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(titles: true).ExecuteAsync(Complement(10_000m) with { Allocations = [Allocation(0m, 10_000m)] }, User));

        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(await TitlesAsync());
    }

    [Fact]
    public async Task Fiscal_return_emitted_by_the_service_nets_the_cited_notes_firm()
    {
        await SeedAsync();
        await OriginFirmAsync();
        NextDraft(1_000m * OriginPrice, "1202");

        var key = await Service(titles: true).ExecuteAsync(FiscalReturn(1_000m), User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var refund = await context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.SalesInvoiceKey == key);
        Assert.Equal((FinancialDocumentNature.SalesReturn, 90_000m, 90_000m, _s.Contract.Key),
            (refund.Nature, refund.NetAmount, refund.SettledAmount, refund.SalesContractKey!.Value));
        var firm = await context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.SalesInvoiceKey == _origin.Key);
        Assert.Equal((40_000m * OriginPrice, 90_000m), (firm.NetAmount, firm.SettledAmount));
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Sap_failure_with_the_title_services_leaves_no_title()
    {
        // A confirmação (dentro da transação) já gravou título de devolução e compensação quando o SAP recusa: o
        // rollback apaga as linhas inseridas. O UPDATE do saldo do firme da NF citada só o SQL Server desfaz (o
        // Recorder não emula UPDATE); aqui se prova que título e baixa inseridos não sobram.
        await SeedAsync();
        await OriginFirmAsync();
        _s.Sap.FailCreateWith = new InvalidOperationException("SAP recusou o esboço.");
        var before = await CountsAsync();
        var firmKey = Assert.Single(await TitlesAsync()).Key;

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(titles: true).ExecuteAsync(FiscalReturn(1_000m) with { Allocations = [Allocation(1_000m, 90_000m)] }, User));

        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Equal(firmKey, Assert.Single(await TitlesAsync()).Key);
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        Assert.Equal(0, await context.FinancialSettlements.CountAsync());
    }

    [Fact]
    public async Task Linking_does_not_change_titles()
    {
        await SeedAsync();
        await OriginFirmAsync();
        NextDraft(1_000m * OriginPrice, "1202");
        var fiscalReturn = await Service(titles: true).ExecuteAsync(FiscalReturn(1_000m), User);
        _s.Sap.CreatedDrafts.Clear();
        NextDraft(1_000m);
        var complement = await Service(titles: true).ExecuteAsync(Complement(1_000m), User);
        var before = await TitlesAsync();
        Assert.Contains(before, t => t.Nature == FinancialDocumentNature.SalesReturn);
        Assert.Contains(before, t => t.OriginType == FinancialDocumentOrigin.SalesInvoiceNoContract);

        var config = TaxTestServices.Config("SAPB1");
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var links = new FiscalAdjustmentLinksService(context, config, reservation);
        var linkKeys = new[]
        {
            Assert.Single(await links.AddAsync(fiscalReturn, [Allocation(1_000m, 90_000m)], User)),
            Assert.Single(await links.AddAsync(complement, [Allocation(0m, 1_000m)], User)),
        };
        Assert.Equal(before, await TitlesAsync());

        foreach (var linkKey in linkKeys)
            await new FiscalCoverageReverseLinkService(context, config, reservation).ExecuteAsync(linkKey, "Rateio errado", User);
        Assert.All(await context.FiscalCoverageLinks.AsNoTracking().Where(l => linkKeys.Contains(l.Key)).ToListAsync(),
            l => Assert.Equal(FiscalCoverageStatus.Reversed, l.Status));
        Assert.Equal(before, await TitlesAsync());
    }

    // ------------------------------------------------------------------ POST cru

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Raw_post_refuses_fiscal_adjustment_documents(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var partners = new FakeBusinessPartnerService();
        var service = new SalesInvoicesCreateService(db, partners, new FakeItemService(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages), new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
            NullLogger<SalesInvoicesCreateService>.Instance);
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C1", InvoiceType = type,
            Items = [new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m }],
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(invoice, User));

        Assert.Equal("Documento de ajuste fiscal é criado pela tela de ajustes fiscais.", e.Message);
        Assert.Equal(0, await db.Context.SalesInvoices.CountAsync());
    }

    // ------------------------------------------------------------------ transação emulada

    /// <summary>Registra cada gravação e guarda as entidades inseridas (para o Rollback emulado apagá-las).</summary>
    private sealed class SaveLog : SaveChangesInterceptor
    {
        public List<string> Steps { get; } = [];
        public List<(IEntityType Type, object Entity)> Inserted { get; } = [];

        /// <summary>Número da gravação (1 = a primeira desde a limpeza dos passos) que lança <see cref="Failure"/>.</summary>
        public int? FailAtSave { get; set; }
        /// <summary>Lança <see cref="Failure"/> na gravação em que o contexto satisfaz a condição.</summary>
        public Func<DbContext, bool>? FailWhen { get; set; }
        public Exception? Failure { get; set; }

        private void Record(DbContext? context)
        {
            Steps.Add("Save");
            if (FailAtSave is { } at && Steps.Count(s => s == "Save") == at && Failure is { } failure)
                throw failure;
            if (FailWhen is { } when && context is not null && when(context) && Failure is { } conditional)
                throw conditional;
            if (context is null) return;
            Inserted.AddRange(context.ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Added)
                .Select(e => (e.Metadata, e.Entity)));
        }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Record(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Begin/Commit/Rollback do serviço. O InMemory ignora transação; no Rollback esta unidade de trabalho apaga as linhas
    /// inseridas desde o Begin, que é o que o SQL Server desfaria. Não emula UPDATE desfeito: o serviço não altera linha
    /// existente no caminho que falha (a prova disso é o protocolo: toda gravação entre Begin e Rollback).
    /// </summary>
    private sealed class Recorder(UnitOfWork inner, SaveLog saves, string databaseName, bool failCommit) : IUnitOfWork
    {
        private SaveLog Log => saves;
        public List<string> Steps => Log.Steps;
        public AppDbContext Context => inner.Context;

        public Task BeginTransactionAsync()
        {
            Log.Steps.Add("Begin");
            Log.Inserted.Clear();
            return inner.BeginTransactionAsync();
        }

        public Task CommitAsync()
        {
            Log.Steps.Add("Commit");
            return failCommit ? throw new InvalidOperationException("Falha simulada no commit.") : inner.CommitAsync();
        }

        public async Task RollbackAsync()
        {
            Log.Steps.Add("Rollback");
            await inner.RollbackAsync();
            inner.Context.ChangeTracker.Clear();

            await using var context = new AppDbContext(TestDb.Options(databaseName));
            foreach (var (type, entity) in Log.Inserted)
            {
                if (type.IsOwned() || type.HasSharedClrType)
                    continue;
                var key = type.FindPrimaryKey()!.Properties.Select(p => p.GetGetter().GetClrValue(entity)).ToArray();
                if (await context.FindAsync(type.ClrType, key) is { } row)
                    context.Remove(row);
            }

            await context.SaveChangesAsync();
            Log.Inserted.Clear();
        }

        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }
}
