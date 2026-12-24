using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;
using SiagroB1.Web.Extensions;
using UsageService = SiagroB1.Application.Services.UsageService;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 6 (spec §5.1, §5.2, §6, §7): registrar a devolução do cliente — documento <c>FiscalReturn</c> com
/// a NF emitida pelo CLIENTE (<c>TaxDocumentIssuedByThirdParty</c>), criado, confirmado e rateado numa transação, com a nota
/// de crédito externa lançada no SAP por último. NF citada (opcional): venda Normal confirmada de 40.000 kg a R$ 90,00,
/// emitida no SAP (esboço 400, nota 500), de 10/12/2026. Cobertura desde 01/12/2026. Hoje (Brasília) = 22/12/2026.
/// <para>
/// A transação é emulada como na parte A (<see cref="Recorder"/>): o Rollback apaga as linhas inseridas desde o Begin.
/// </para>
/// </summary>
public sealed class FiscalCustomerReturnCreateServiceTests : IDisposable
{
    private const string User = "maria";
    private const string OtherCustomer = "C0002";
    private const int OriginDocEntry = 500;
    private const int CustomerDraftEntry = 9100;
    private const int CreditMemoEntry = 18900;
    private const decimal OriginPrice = SapDraftBillingScenario.Price;
    private static readonly DateTime Today = new(2026, 12, 22);
    private static readonly DateTime CustomerIssueDate = new(2026, 12, 18);

    private readonly SapDraftBillingScenario _s = new();
    private readonly SapErpDbContext _sapErp = new(new DbContextOptionsBuilder<SapErpDbContext>()
        .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
    private readonly SaveLog _saves = new();
    private readonly TestLogger<SapSalesReturnTaxDocumentService> _sapLogger = new();
    private UnitOfWork _db = null!;
    private int _saleUsage;
    private SalesInvoice _origin = null!;

    private Recorder? Transaction { get; set; }

    public void Dispose()
    {
        _sapErp.Dispose();
        _s.Dispose();
    }

    private sealed class BrasiliaClock : TimeProvider
    {
        // 01h UTC de 23/12 = 22h de 22/12 em Brasília.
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

        _saleUsage = (await _s.Db.Context.Usages.AsNoTracking().SingleAsync()).Code;
        _origin = await OriginAsync();
        ProgramSap();
        await SapSalesUnitAsync("KG");
    }

    /// <summary>OITM do SAP de mentira: SOJA com a unidade de venda (<c>SalUnitMsr</c>) dada; nula = item fora do OITM.</summary>
    private async Task SapSalesUnitAsync(string? salesUnit, bool exists = true)
    {
        var item = await _sapErp.Items.SingleOrDefaultAsync(i => i.ItemCode == "SOJA");
        if (item is not null) _sapErp.Items.Remove(item);
        if (exists)
            _sapErp.Items.Add(new Domain.Entities.SAP.Item
                { ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", SalesUom = salesUnit, InventoryUom = "KG" });
        await _sapErp.SaveChangesAsync();
    }

    /// <summary>NF de venda emitida no SAP, confirmada e autorizada, alocada no contrato do cenário.</summary>
    private async Task<SalesInvoice> OriginAsync(string number = "9876", Action<SalesInvoice>? configure = null)
    {
        var origin = _s.Invoice();
        origin.InvoiceNumber = $"00000{number}";
        origin.TaxDocumentNumber = number;
        origin.InvoiceDate = new DateTime(2026, 12, 10);
        origin.InvoiceStatus = InvoiceStatus.Confirmed;
        origin.NfeStatus = NfeStatus.Authorized;
        origin.SapDraftEntry = 400;
        origin.SapDocEntry = OriginDocEntry;
        origin.PaymentConditionCode = 1;
        origin.Items.Single().UsageCode = _saleUsage;
        configure?.Invoke(origin);

        _s.Db.Context.SalesInvoices.Add(origin);
        foreach (var line in origin.Items)
            _s.Db.Context.SalesContractsAllocations.Add(new SalesContractAllocation
            {
                Key = Guid.NewGuid(), SalesContractKey = _s.Contract.Key, SalesInvoiceItemKey = line.Key!.Value,
                Volume = line.Quantity, InvoiceUnitPrice = line.UnitPrice, ContractPrice = line.UnitPrice,
                Origin = SalesContractAllocationOrigin.Billing, OwnsDeliveryDifference = true,
            });
        await _s.Db.SaveChangesAsync();
        return origin;
    }

    private async Task UpdateOriginAsync(Action<SalesInvoice> change)
    {
        var stored = await _s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == _origin.Key);
        change(stored);
        await _s.Db.SaveChangesAsync();
    }

    /// <summary>Esboço externo 9100 (CFOP 1202 na linha) e, na efetivação, a nota de crédito 18900 (NF 1234 série 1).</summary>
    private void ProgramSap()
    {
        _s.Sap.DraftFactory = d => new SapDocumentResult(CustomerDraftEntry, null, 0m, null, null,
            d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());
        _s.Sap.CreditMemoAfterConvert = new SapDocumentResult(CreditMemoEntry, CreditMemoEntry, 0m, 1234, "1", []);
    }

    private static FakeBusinessPartnerService Partners() => new(
        names: new Dictionary<string, string>
        {
            [SapDraftBillingScenario.CardCode] = "CLIENTE TESTE", [OtherCustomer] = "OUTRO CLIENTE",
        },
        states: new Dictionary<string, string> { [SapDraftBillingScenario.CardCode] = "RS", [OtherCustomer] = "PR" });

    private static FakeItemService Items() => new(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" });

    private static readonly SapServiceLayerOptions SapOptions =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    private FiscalCustomerReturnCreateService Service(string erp = "SAPB1", bool failCommit = false, bool titles = false,
        IFiscalAdjustmentLineLock? lineLock = null, bool withSap = true, bool withSalesUnits = true,
        SapItemSalesUnitReader? salesUnitReader = null)
    {
        var db = _db;
        var config = TaxTestServices.Config(erp);
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var gate = TaxTestServices.IssuanceGate(db, erp);
        var draft = new SapSalesInvoiceDraftService(db, gate, _s.Sap, _s.Log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, sapErp: _sapErp);
        var confirm = NfeLoadRefusalTestSeed.ConfirmService(db, erp: erp, erpDraft: draft,
            salesFirmSync: titles ? FinancialDocumentTestServices.SalesFirmSync(db, erp: erp) : null,
            salesNoContract: titles ? FinancialDocumentTestServices.SalesNoContract(db, erp: erp) : null);
        var links = new FiscalAdjustmentLinksService(db.Context, config, new FakeNfeNumberReservationService { NonReentrant = true });

        _saves.Steps.Clear();
        Transaction = new Recorder(db, _saves, _s.DatabaseName, failCommit);
        var clock = new BrasiliaClock();
        var issue = new SapSalesInvoiceIssueService(Transaction, gate, _s.Sap, _s.Log, clock,
            NullLogger<SapSalesInvoiceIssueService>.Instance, new FakeNfeNumberReservationService(),
            new SapInvoiceDraftKeyLookup(_sapErp), draft);
        var sapTaxDocument = withSap
            ? new SapSalesReturnTaxDocumentService(Transaction, _s.Sap, _s.Log, SapOptions, issue, draft, clock, _sapLogger)
            : null;
        var partners = Partners();
        return new FiscalCustomerReturnCreateService(Transaction, config, CreateService(erp, partners), confirm, links,
            usages, Items(), partners, new CustomerTaxDocumentChecks(Transaction, partners, clock), gate, clock,
            NullLogger<FiscalCustomerReturnCreateService>.Instance,
            lineLock ?? new SqlServerFiscalAdjustmentLineLock(db.Context), sapTaxDocument,
            salesUnitReader ?? (withSalesUnits ? new SapItemSalesUnitReader(_sapErp) : null));
    }

    private SalesInvoicesCreateService CreateService(string erp, FakeBusinessPartnerService partners)
    {
        var db = _db;
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        return new SalesInvoicesCreateService(
            db, partners, Items(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages, TaxTestServices.Config(erp), TaxTestServices.IssuanceGate(db, erp)),
            new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.FiscalComplement(db, erp),
            NullLogger<SalesInvoicesCreateService>.Instance, configuration: TaxTestServices.Config(erp));
    }

    /// <summary>Chave de NF-e do cliente coerente com número e série; DV pela guarda.</summary>
    private static string Key(string number = "1234", string series = "1", string issuer = "07526557000100")
    {
        var first43 = "41" + "2612" + issuer + "55" + series.PadLeft(3, '0') + number.PadLeft(9, '0') + "1" + "12345678";
        return first43 + SupplierNfeKeyGuard.CheckDigit(first43);
    }

    /// <summary>Devolução do cliente sem NF citada: 1.000 kg de SOJA por R$ 90.000,00, utilização da venda.</summary>
    private CustomerReturnCreateRequest Uncited(decimal quantity = 1_000m, decimal amount = 90_000m) =>
        new(SapDraftBillingScenario.CardCode, "01", Key(), "1234", "001", CustomerIssueDate, null, null, "SOJA", _saleUsage,
            quantity, amount, null, []);

    /// <summary>Devolução do cliente citando a NF 9876 (a linha única): 1.000 kg por R$ 90.000,00.</summary>
    private CustomerReturnCreateRequest Cited(decimal quantity = 1_000m, decimal amount = 90_000m) =>
        Uncited(quantity, amount) with { OriginInvoiceKey = _origin.Key, ItemCode = null, UsageCode = null };

    private Guid OriginItemKey => _origin.Items.Single().Key!.Value;

    private FiscalAdjustmentAllocation Allocation(Guid delivery, decimal kg, decimal amount) =>
        new(delivery, _s.Contract.Key, kg, amount);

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

    private async Task<string> RefusedAsync(CustomerReturnCreateRequest request, string erp = "SAPB1", bool withSap = true)
    {
        var before = await CountsAsync();
        var e = await Assert.ThrowsAnyAsync<Exception>(() => Service(erp, withSap: withSap).ExecuteAsync(request, User));
        Assert.True(e is DefaultException or NotFoundException, $"{e.GetType().Name}: {e.Message}");
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(before, await CountsAsync());
        return e.Message;
    }

    private void AssertProtocol(string end)
    {
        var steps = Transaction!.Steps;
        Assert.Equal("Begin", steps.First());
        Assert.Equal(end, steps.Last());
        Assert.All(steps.Skip(1).SkipLast(1), s => Assert.True(s is "Save" or "Lock" or "KeyLock" or "NumberLock", s));
        Assert.DoesNotContain(end == "Commit" ? "Rollback" : "Commit", steps);
    }

    // ------------------------------------------------------------------ regra 1: ligado

    [Theory]
    [InlineData(false, true, "SAPB1")]
    [InlineData(true, false, "SAPB1")]
    [InlineData(true, true, "STANDALONE")]
    public async Task Disabled_flag_refuses_registration(bool adjustments, bool coverage, string erp)
    {
        await SeedAsync(adjustments, coverage);

        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(Uncited(), erp));
    }

    [Fact]
    public async Task Without_the_sap_tax_document_service_registration_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Os ajustes fiscais não estão ligados.", await RefusedAsync(Uncited(), withSap: false));
    }

    // ------------------------------------------------------------------ regra 2: texto e rateio

    [Fact]
    public async Task Tax_payer_text_longer_than_the_column_is_refused()
    {
        await SeedAsync();

        Assert.Equal("O texto fiscal passa de 5.000 caracteres.",
            await RefusedAsync(Uncited() with { TaxPayerComments = new string('x', 5_001) }));
    }

    [Fact]
    public async Task The_same_delivery_and_contract_twice_is_refused()
    {
        await SeedAsync();

        Assert.Equal("A entrega 9876 aparece mais de uma vez no rateio.", await RefusedAsync(Uncited() with
        {
            Allocations = [Allocation(OriginItemKey, -500m, -45_000m), Allocation(OriginItemKey, -500m, -45_000m)],
        }));
    }

    // ------------------------------------------------------------------ regra 3: cliente e filial

    [Fact]
    public async Task Customer_must_exist()
    {
        await SeedAsync();

        Assert.Equal("Cliente C9999 não encontrado.", await RefusedAsync(Uncited() with { CardCode = "C9999" }));
    }

    [Fact]
    public async Task Branch_must_exist()
    {
        await SeedAsync();

        Assert.Equal("Filial 99 não encontrada.", await RefusedAsync(Uncited() with { BranchCode = "99" }));
    }

    // ------------------------------------------------------------------ regra 4: NF citada

    [Fact]
    public async Task Cited_note_must_exist()
    {
        await SeedAsync();

        Assert.Equal("NF citada não encontrada.", await RefusedAsync(Cited() with { OriginInvoiceKey = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Cited_note_must_be_a_normal_sale()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.InvoiceType = SalesInvoiceType.Return);

        Assert.Equal("A NF 9876 não é uma nota de venda normal.", await RefusedAsync(Cited()));
    }

    [Fact]
    public async Task Cited_note_must_be_alive()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.InvoiceStatus = InvoiceStatus.Cancelled);

        Assert.Equal("A NF 9876 está cancelada ou com a confirmação estornada.", await RefusedAsync(Cited()));
    }

    [Fact]
    public async Task Cited_note_needs_the_note_in_the_sap()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.SapDocEntry = null);

        Assert.Equal("A NF 9876 não tem nota no SAP.", await RefusedAsync(Cited()));
    }

    [Fact]
    public async Task Cited_note_does_not_need_to_be_issued_by_siagro()
    {
        await SeedAsync();
        await UpdateOriginAsync(o => o.SapDraftEntry = null);

        var key = await Service().ExecuteAsync(Cited(), User);

        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Cited_note_of_another_customer_is_refused()
    {
        await SeedAsync();
        var other = await OriginAsync("9877", o => o.CardCode = OtherCustomer);

        Assert.Equal("A NF 9877 é de outro cliente.", await RefusedAsync(Cited() with { OriginInvoiceKey = other.Key }));
    }

    [Fact]
    public async Task Cited_note_of_another_branch_is_refused()
    {
        await SeedAsync();
        var other = await OriginAsync("9877", o => o.BranchCode = "02");

        Assert.Equal("A NF 9877 é da filial 02.", await RefusedAsync(Cited() with { OriginInvoiceKey = other.Key }));
    }

    [Fact]
    public async Task Cited_note_with_many_lines_needs_the_line()
    {
        await SeedAsync();
        _origin = await OriginAsync("9877", o => o.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1_000m, UnitPrice = OriginPrice,
            SalesContractKey = _s.Contract.Key, UsageCode = _saleUsage,
        }));

        Assert.Equal("Informe a linha da NF.", await RefusedAsync(Cited()));
    }

    [Fact]
    public async Task Line_of_another_note_is_refused()
    {
        await SeedAsync();
        var other = await OriginAsync("9877");

        Assert.Equal("A linha informada não é da NF 9876.",
            await RefusedAsync(Cited() with { OriginItemKey = other.Items.Single().Key }));
    }

    /// <summary>Pela ação OData: o que falta chega ao serviço, que responde 400 com a mensagem dele (tarefa 11, correção 1).</summary>
    [Theory]
    [InlineData(null, 1, "Informe o produto.")]
    [InlineData("SOJA", null, "Informe a utilização.")]
    public async Task Action_passes_missing_item_or_usage_to_the_service_which_answers_its_own_message(string? itemCode, int? usage, string message)
    {
        await SeedAsync();
        var coverage = new FiscalCoverageSummaryService(_db.Context, new SalesContractsFixedVolumeService(_db.Context),
            TaxTestServices.Config("SAPB1"), new FakeUserPermissions(SiagroB1.Application.Interfaces.PermissionCodes.FiscalAdjustmentManage));
        var controller = new SiagroB1.Web.Actions.FiscalCoverage.FiscalAdjustmentsRegisterCustomerReturnController(Service(), coverage)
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
        var parameters = new Microsoft.AspNetCore.OData.Formatter.ODataActionParameters
        {
            ["CardCode"] = SapDraftBillingScenario.CardCode, ["BranchCode"] = "01", ["AccessKey"] = Key(), ["Number"] = "1234",
            ["Series"] = "001", ["IssueDate"] = "2026-12-18", ["Quantity"] = 1_000d, ["Amount"] = 90_000d,
        };
        if (itemCode is not null)
            parameters["ItemCode"] = itemCode;
        if (usage is { } u)
            parameters["UsageCode"] = u;

        var result = await controller.PostAsync(parameters);

        var bad = Assert.IsType<Microsoft.AspNetCore.OData.Results.BadRequestODataResult>(result);
        Assert.Equal(message, bad.Error.Message);
    }

    [Fact]
    public async Task Without_cited_note_the_item_is_required()
    {
        await SeedAsync();

        Assert.Equal("Informe o produto.", await RefusedAsync(Uncited() with { ItemCode = "  " }));
    }

    [Fact]
    public async Task Without_cited_note_the_item_must_exist()
    {
        await SeedAsync();

        Assert.Equal("Produto MILHO não encontrado.", await RefusedAsync(Uncited() with { ItemCode = "MILHO" }));
    }

    [Fact]
    public async Task Without_cited_note_the_usage_is_required()
    {
        await SeedAsync();

        Assert.Equal("Informe a utilização.", await RefusedAsync(Uncited() with { UsageCode = null }));
    }

    [Fact]
    public async Task Without_cited_note_the_usage_must_exist_in_the_sap()
    {
        await SeedAsync();

        Assert.Equal("A utilização 999 não existe no SAP.", await RefusedAsync(Uncited() with { UsageCode = 999 }));
    }

    [Fact]
    public async Task Without_cited_note_uses_chosen_item_usage_and_kg()
    {
        await SeedAsync();

        var key = await Service().ExecuteAsync(Uncited(), User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal(("SOJA", "SOJA EM GRAOS", "KG", _saleUsage), (line.ItemCode, line.ItemName, line.UnitOfMeasureCode, line.UsageCode));
        Assert.Equal((1_000m, 90m), (line.Quantity, line.UnitPrice));
        Assert.Null(stored.SalesInvoiceOriginKey);
        Assert.Null(line.SalesInvoiceItemOriginKey);
        Assert.Equal(SapDraftLine.Priced("SOJA", 1_000m, 90m, "02", _saleUsage),
            Assert.Single(Assert.Single(_s.Sap.CreatedDrafts).DocumentLines));
    }

    [Fact]
    public async Task With_cited_note_ignores_requested_item_and_usage()
    {
        await SeedAsync();

        var key = await Service().ExecuteAsync(Cited() with { ItemCode = "MILHO", UsageCode = 999 }, User);

        var stored = await StoredAsync(key);
        var line = stored.Items.Single();
        Assert.Equal(("SOJA", "KG", _saleUsage), (line.ItemCode, line.UnitOfMeasureCode, line.UsageCode));
        Assert.Equal((_origin.Key, OriginItemKey), (stored.SalesInvoiceOriginKey, line.SalesInvoiceItemOriginKey));
        Assert.Null(line.SalesContractKey);
    }

    // ------------------------------------------------------------------ unidade de venda no SAP (S-4)

    /// <summary>
    /// S-4 da conferência real: a linha da nota de crédito vai ao SAP em kg e sem unidade, e o SAP lê a quantidade na
    /// unidade de venda do item (<c>OITM.SalUnitMsr</c>). Só KG garante o número certo; o resto é recusado antes de tudo.
    /// </summary>
    [Theory]
    [InlineData("KG")]
    [InlineData("kg ")]
    [InlineData(" Kg")]
    public async Task Item_sold_in_kg_in_the_sap_is_accepted(string salesUnit)
    {
        await SeedAsync();
        await SapSalesUnitAsync(salesUnit);

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal("KG", (await StoredAsync(key)).Items.Single().UnitOfMeasureCode);
        Assert.Single(_s.Sap.CreatedDrafts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Item_not_sold_in_kg_in_the_sap_is_refused_before_anything(bool cited)
    {
        await SeedAsync();
        await SapSalesUnitAsync("SC");

        Assert.Equal("O produto SOJA não está em KG no SAP (SC). A devolução do cliente só é lançada para produto em KG.",
            await RefusedAsync(cited ? Cited() : Uncited()));
        Assert.Null(Transaction!.Steps.FirstOrDefault());
        Assert.Empty(_s.Sap.ConvertedDrafts);
    }

    public static TheoryData<string?, bool> UnknownUnits => new() { { null, true }, { "  ", true }, { null, false } };

    [Theory]
    [MemberData(nameof(UnknownUnits))]
    public async Task Item_without_sales_unit_in_the_sap_is_refused_before_anything(string? salesUnit, bool exists)
    {
        await SeedAsync();
        await SapSalesUnitAsync(salesUnit, exists);

        Assert.Equal("O produto SOJA está sem unidade de venda no SAP. A devolução do cliente só é lançada para produto em KG.",
            await RefusedAsync(Uncited()));
        Assert.Null(Transaction!.Steps.FirstOrDefault());
    }

    /// <summary>Sem o leitor do SAP (registro faltando), a unidade não pode ser garantida: recusa.</summary>
    [Fact]
    public async Task Without_the_sales_unit_reader_registration_is_refused()
    {
        await SeedAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => Service(withSalesUnits: false).ExecuteAsync(Uncited(), User));

        Assert.Equal("O produto SOJA está sem unidade de venda no SAP. A devolução do cliente só é lançada para produto em KG.",
            e.Message);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>Leitor do OITM cujo banco do SAP não responde (conexão caída, tempo esgotado, permissão).</summary>
    private sealed class DownSalesUnitReader(Exception failure) : SapItemSalesUnitReader(null!)
    {
        internal override Task<string?> ReadAsync(string itemCode, CancellationToken ct) => throw failure;
    }

    [Fact]
    public async Task Sap_database_down_on_the_sales_unit_read_refuses_with_the_friendly_message_and_writes_nothing()
    {
        await SeedAsync();
        var before = await CountsAsync();
        var reader = new DownSalesUnitReader(new TimeoutException("Execution Timeout Expired"));

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => Service(salesUnitReader: reader).ExecuteAsync(Uncited(), User));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Empty(Transaction!.Steps);
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(before, await CountsAsync());
    }

    // ------------------------------------------------------------------ regra 5: quantidade, valor, preço

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Quantity_must_be_positive(decimal quantity)
    {
        await SeedAsync();

        Assert.Equal("Informe a quantidade devolvida.", await RefusedAsync(Uncited(quantity)));
    }

    [Fact]
    public async Task Quantity_with_more_than_three_decimals_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Informe a quantidade com até 3 casas decimais.", await RefusedAsync(Uncited(1_000.0004m)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Amount_must_be_positive(decimal amount)
    {
        await SeedAsync();

        Assert.Equal("Informe o valor da nota do cliente.", await RefusedAsync(Uncited(amount: amount)));
    }

    [Fact]
    public async Task Amount_with_more_than_two_decimals_is_refused()
    {
        await SeedAsync();

        Assert.Equal("Informe o valor com até 2 casas decimais.", await RefusedAsync(Uncited(amount: 90_000.005m)));
    }

    [Fact]
    public async Task Price_that_does_not_close_is_refused_before_sap()
    {
        await SeedAsync();

        Assert.Equal(
            "O valor R$ 1.000,00 não fecha com a quantidade 30.000,000: com preço de 6 casas a nota sairia por R$ 999,99. " +
            "Ajuste o valor ou emita um complemento só de valor.",
            await RefusedAsync(Uncited(30_000m, 1_000m)));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    // ------------------------------------------------------------------ regra 6: teto da linha citada

    /// <summary>Devolução de outro documento sobre a linha citada, gravada como já existisse.</summary>
    private async Task ReturnOfLineAsync(Guid originKey, Guid originItemKey, SalesInvoiceType type, decimal kg,
        InvoiceStatus status = InvoiceStatus.Confirmed, bool byCustomer = false)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = SapDraftBillingScenario.CardCode, BranchCode = "01", InvoiceType = type,
            InvoiceStatus = status, InvoiceNumber = $"R{Guid.NewGuid():N}"[..9], InvoiceDate = new DateTime(2026, 12, 15),
            SalesInvoiceOriginKey = originKey, IsNfeReturn = true, TaxDocumentKind = TaxDocumentKind.Nfe,
            TaxDocumentIssuedByThirdParty = byCustomer, TaxDocumentNumber = byCustomer ? "000004321" : null,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = kg, UnitPrice = OriginPrice,
            SalesInvoiceItemOriginKey = originItemKey,
        });
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Cited_line_ceiling_counts_live_returns()
    {
        await SeedAsync();
        await ReturnOfLineAsync(_origin.Key, OriginItemKey, SalesInvoiceType.Return, 39_500m);

        Assert.Equal("A devolução passa do que resta da NF: 500,000 KG.", await RefusedAsync(Cited(1_000m)));
    }

    [Fact]
    public async Task Without_cited_note_there_is_no_ceiling()
    {
        await SeedAsync();
        await ReturnOfLineAsync(_origin.Key, OriginItemKey, SalesInvoiceType.Return, 40_000m);

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
    }

    // ------------------------------------------------------------------ regra 7: nota do cliente

    [Fact]
    public async Task Invalid_key_is_refused()
    {
        await SeedAsync();

        Assert.Equal(SalesReturnInformTaxDocumentService.KeyLengthMessage,
            await RefusedAsync(Uncited() with { AccessKey = "123" }));
    }

    [Fact]
    public async Task Number_that_does_not_match_the_key_is_refused()
    {
        await SeedAsync();

        Assert.Equal(SalesReturnInformTaxDocumentService.NumberSeriesMessage,
            await RefusedAsync(Uncited() with { Number = "1235" }));
    }

    [Fact]
    public async Task With_cited_note_the_issue_date_cannot_precede_the_cited_note()
    {
        await SeedAsync();

        Assert.Equal("A data de emissão não pode ser anterior à data da nota de origem (10/12/2026) nem posterior a hoje.",
            await RefusedAsync(Cited() with { IssueDate = new DateTime(2026, 12, 9) }));
    }

    [Theory]
    [InlineData(2026, 11, 30)]
    [InlineData(2026, 12, 23)]
    public async Task Without_cited_note_the_issue_date_is_within_the_coverage_and_today(int year, int month, int day)
    {
        await SeedAsync();

        Assert.Equal(
            "A data de emissão não pode ser anterior ao início da cobertura fiscal (01/12/2026) nem posterior a hoje.",
            await RefusedAsync(Uncited() with { IssueDate = new DateTime(year, month, day) }));
    }

    [Fact]
    public async Task Without_cited_note_the_first_day_of_coverage_and_today_are_accepted()
    {
        await SeedAsync();

        await Service().ExecuteAsync(Uncited() with { IssueDate = new DateTime(2026, 12, 1) }, User);
        _s.Sap.CreatedDrafts.Clear();
        var key = await Service().ExecuteAsync(Uncited() with { AccessKey = Key("1235"), Number = "1235", IssueDate = Today }, User);

        Assert.Equal(Today, (await StoredAsync(key)).TaxDocumentIssueDate);
    }

    [Fact]
    public async Task Same_number_and_series_of_another_customer_is_accepted()
    {
        await SeedAsync();
        var other = _s.Invoice(OtherCustomer);
        other.InvoiceNumber = "000005555";
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.TaxDocumentNumber = "000001234";
        other.TaxDocumentSeries = "1";
        other.ChaveNFe = Key(issuer: "11222333000181");
        _s.Db.Context.SalesInvoices.Add(other);
        await _s.Db.SaveChangesAsync();

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal(("000001234", "1"), ((await StoredAsync(key)).TaxDocumentNumber, (await StoredAsync(key)).TaxDocumentSeries));
    }

    /// <summary>
    /// Devolução do cliente já registrada (nota emitida pelo cliente) com a NF 1234 série 1 e OUTRA chave (outro código
    /// numérico): a conferência real no SAP de teste (S-1) mostrou que o SAP aceita a segunda nota de crédito.
    /// </summary>
    private async Task CustomerReturnWithTheSameNumberAsync(string cardCode = SapDraftBillingScenario.CardCode,
        InvoiceStatus status = InvoiceStatus.Confirmed, bool byCustomer = true)
    {
        var other = _s.Invoice(cardCode);
        other.InvoiceNumber = "000005556";
        other.InvoiceType = SalesInvoiceType.FiscalReturn;
        other.IsNfeReturn = true;
        other.InvoiceStatus = status;
        other.TaxDocumentNumber = "000001234";
        other.TaxDocumentSeries = "1";
        other.TaxDocumentIssuedByThirdParty = byCustomer;
        other.ChaveNFe = Key()[..35] + "87654321" + "0";
        _s.Db.Context.SalesInvoices.Add(other);
        await _s.Db.SaveChangesAsync();
    }

    private const string SameNumberMessage =
        "Já existe uma nota do cliente com o número 000001234 e a série 1 registrada no documento 000005556. " +
        "Confira o número informado.";

    [Fact]
    public async Task Same_number_and_series_of_the_same_customer_with_another_key_is_refused()
    {
        await SeedAsync();
        await CustomerReturnWithTheSameNumberAsync();

        Assert.Equal(SameNumberMessage, await RefusedAsync(Uncited()));
        Assert.Null(Transaction!.Steps.FirstOrDefault());
    }

    [Fact]
    public async Task Leading_zeros_do_not_defeat_the_same_number_check()
    {
        await SeedAsync();
        await CustomerReturnWithTheSameNumberAsync();

        Assert.Equal(SameNumberMessage, await RefusedAsync(Uncited() with { Number = "0000001234", Series = "001" }));
    }

    [Fact]
    public async Task Same_number_and_series_of_another_customer_issued_by_the_customer_is_accepted()
    {
        await SeedAsync();
        await CustomerReturnWithTheSameNumberAsync(cardCode: OtherCustomer);

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal("000001234", (await StoredAsync(key)).TaxDocumentNumber);
    }

    [Fact]
    public async Task Same_number_and_series_of_a_cancelled_customer_return_is_accepted()
    {
        await SeedAsync();
        await CustomerReturnWithTheSameNumberAsync(status: InvoiceStatus.Cancelled);

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal("000001234", (await StoredAsync(key)).TaxDocumentNumber);
    }

    [Fact]
    public async Task Same_number_and_series_of_our_own_note_to_the_same_customer_is_accepted()
    {
        await SeedAsync();
        await CustomerReturnWithTheSameNumberAsync(byCustomer: false);

        var key = await Service().ExecuteAsync(Uncited(), User);

        Assert.Equal("000001234", (await StoredAsync(key)).TaxDocumentNumber);
    }

    [Theory]
    [InlineData("sale")]
    [InlineData("purchase")]
    public async Task Key_already_used_is_refused(string where)
    {
        await SeedAsync();
        string number;
        if (where == "sale")
        {
            var other = _s.Invoice(OtherCustomer);
            other.InvoiceNumber = number = "000005555";
            other.InvoiceStatus = InvoiceStatus.Confirmed;
            other.ChaveNFe = Key();
            _s.Db.Context.SalesInvoices.Add(other);
        }
        else
        {
            var purchase = SapPurchaseInvoiceTestData.Invoice(SapPurchaseInvoiceTestData.Line("SOJA", 1m, 1m, null));
            purchase.ChaveNFe = Key();
            purchase.InvoiceStatus = InvoiceStatus.Confirmed;
            number = purchase.InvoiceNumber!;
            _s.Db.Context.PurchaseInvoices.Add(purchase);
        }
        await _s.Db.SaveChangesAsync();

        Assert.Equal($"Esta chave de acesso já está em outro documento ({number}).", await RefusedAsync(Uncited()));
    }

    // ------------------------------------------------------------------ regra 8: portão

    [Fact]
    public async Task Branch_that_does_not_issue_nfe_through_siagro_is_refused()
    {
        await SeedAsync();
        var branch = await _s.Db.Context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesNfe = false;
        await _s.Db.SaveChangesAsync();

        Assert.Equal("A filial 01 não emite NF-e pelo Siagro: devolução do cliente não registrada.",
            await RefusedAsync(Uncited()));
        Assert.Null(Transaction!.Steps.FirstOrDefault());
    }

    // ------------------------------------------------------------------ regras 9 e 10: documento, transação, SAP

    [Fact]
    public async Task Registers_confirmed_customer_return_with_credit_memo()
    {
        await SeedAsync();
        var allocationsBefore = (await CountsAsync()).Allocations;

        var key = await Service().ExecuteAsync(Uncited() with { TaxPayerComments = "  Devolução por avaria  " }, User);

        var stored = await StoredAsync(key);
        Assert.Equal((SalesInvoiceType.FiscalReturn, InvoiceStatus.Confirmed), (stored.InvoiceType, stored.InvoiceStatus));
        Assert.True(stored.IsNfeReturn);
        Assert.True(stored.TaxDocumentIssuedByThirdParty);
        Assert.Equal(("000001234", "1", Key()), (stored.TaxDocumentNumber, stored.TaxDocumentSeries, stored.ChaveNFe));
        Assert.Equal(CustomerIssueDate, stored.TaxDocumentIssueDate);
        Assert.Equal(Today, stored.InvoiceDate);
        Assert.Equal((SapDraftBillingScenario.CardCode, "CLIENTE TESTE", "01"), (stored.CardCode, stored.CardName, stored.BranchCode));
        Assert.Null(stored.ShipmentLoadKey);
        Assert.Equal(TaxDocumentKind.Nfe, stored.TaxDocumentKind);
        Assert.Equal("Devolução por avaria", stored.TaxPayerComments);
        Assert.Equal((CustomerDraftEntry, CreditMemoEntry), (stored.SapDraftEntry!.Value, stored.SapDocEntry!.Value));
        Assert.Equal("1202", stored.Items.Single().Cfop);
        Assert.Null(stored.Items.Single().SalesContractKey);

        // Um esboço só: o externo (sequência −2, sem base). A confirmação em Deferred não cria o baseado.
        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal(-2, draft.SequenceCode);
        Assert.All(draft.DocumentLines, l => Assert.Null(l.BaseType));
        Assert.Equal([CustomerDraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CancelledCreditMemos);

        Assert.Equal(CoverageDocumentState.Active, FiscalCoverageRules.StateOf(stored, new DateTime(2026, 12, 1)).State);
        Assert.Equal(allocationsBefore, (await CountsAsync()).Allocations);
        AssertProtocol("Commit");
    }

    /// <summary>S-3 da conferência real: o texto fiscal digitado chega ao SAP (ClosingRemarks), aparado como é gravado.</summary>
    [Fact]
    public async Task Tax_payer_text_goes_to_the_credit_memo()
    {
        await SeedAsync();

        await Service().ExecuteAsync(Uncited() with { TaxPayerComments = "  Devolução por avaria  " }, User);

        Assert.Equal("Devolução por avaria", Assert.Single(_s.Sap.CreatedDrafts).ClosingRemarks);
    }

    [Fact]
    public async Task Blank_text_sends_no_closing_remarks()
    {
        await SeedAsync();

        await Service().ExecuteAsync(Uncited() with { TaxPayerComments = "   " }, User);

        Assert.Null(Assert.Single(_s.Sap.CreatedDrafts).ClosingRemarks);
    }

    [Fact]
    public async Task Blank_text_is_stored_as_null()
    {
        await SeedAsync();

        var key = await Service().ExecuteAsync(Uncited() with { TaxPayerComments = "   " }, User);

        Assert.Null((await StoredAsync(key)).TaxPayerComments);
    }

    [Fact]
    public async Task Allocations_are_signed_and_active()
    {
        await SeedAsync();
        var other = (await OriginAsync("9877")).Items.Single().Key!.Value;

        var key = await Service().ExecuteAsync(Uncited() with
        {
            Allocations = [Allocation(OriginItemKey, -1_500m, -120_000m), Allocation(other, 500m, 30_000m)],
        }, User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var line = (await StoredAsync(key)).Items.Single();
        var links = await context.FiscalCoverageLinks.AsNoTracking().OrderBy(l => l.Quantity).ToListAsync();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal((line.Key, FiscalCoverageKind.FiscalReturn, FiscalCoverageStatus.Active),
            (l.SalesInvoiceItemKey!.Value, l.Kind, l.Status)));
        Assert.Equal([(-1_500m, -120_000m, OriginItemKey), (500m, 30_000m, other)],
            links.Select(l => (l.Quantity, l.Amount, l.DeliveryItemKey)));
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Allocation_refusal_leaves_nothing()
    {
        await SeedAsync();
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(titles: true).ExecuteAsync(
            Uncited() with { Allocations = [Allocation(OriginItemKey, -2_000m, -90_000m)] }, User));

        Assert.StartsWith("O rateio da devolução do cliente precisa somar entre \u22121.000,000 kg e zero", e.Message);
        Assert.Empty(await TitlesAsync());
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Sap_refusal_leaves_nothing()
    {
        await SeedAsync();
        _s.Sap.FailCreateWith = new DefaultException("SAP recusou o esboço.");
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(titles: true).ExecuteAsync(
            Uncited() with { Allocations = [Allocation(OriginItemKey, -1_000m, -90_000m)] }, User));

        Assert.Equal("SAP recusou o esboço.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Empty(_s.Sap.CancelledCreditMemos);
    }

    [Fact]
    public async Task Convert_refusal_deletes_the_external_draft_and_leaves_nothing()
    {
        await SeedAsync();
        _s.Sap.FailConvertWith = new DefaultException("SAP recusou a efetivação.");
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().ExecuteAsync(Uncited(), User));

        Assert.Equal("SAP recusou a efetivação.", e.Message);
        Assert.Equal([CustomerDraftEntry], _s.Sap.DeletedDrafts);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Commit_failure_cancels_credit_memo()
    {
        await SeedAsync();
        var before = await CountsAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => Service(failCommit: true, titles: true).ExecuteAsync(
            Uncited() with { Allocations = [Allocation(OriginItemKey, -1_000m, -90_000m)] }, User));

        Assert.Equal(["Begin", "Commit", "Rollback"], Transaction!.Steps.Where(s => s != "Save"));
        Assert.Equal([CreditMemoEntry], _s.Sap.CancelledCreditMemos);
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>A gravação da nota de crédito no documento falha depois da efetivação: o texto do SAP passa como está.</summary>
    [Fact]
    public async Task Save_failure_after_the_credit_memo_cancels_it_and_keeps_the_sap_text()
    {
        await SeedAsync();
        var before = await CountsAsync();
        _saves.FailWhen = context => context.ChangeTracker.Entries<SalesInvoice>()
            .Any(x => x.State == EntityState.Modified && x.Entity.SapDocEntry == CreditMemoEntry);
        _saves.Failure = new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0 row(s)");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().ExecuteAsync(Uncited(), User));

        Assert.Equal(SapSalesReturnTaxDocumentService.CustomerReturnSaveFailedMessage, e.Message);
        Assert.Equal([CreditMemoEntry], _s.Sap.CancelledCreditMemos);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
    }

    public static TheoryData<bool> Wrapped => new() { false, true };

    [Theory]
    [MemberData(nameof(Wrapped))]
    public async Task Concurrency_conflict_becomes_a_business_refusal_and_leaves_nothing(bool wrapped)
    {
        await SeedAsync();
        var service = Service(titles: true);
        var before = await CountsAsync();
        Exception conflict = new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0 row(s)");
        _saves.FailAtSave = 2; // a primeira gravação da confirmação
        _saves.Failure = wrapped ? new ApplicationException(conflict.Message, conflict) : conflict;

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Cited(), User));

        Assert.Equal("Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.", e.Message);
        AssertProtocol("Rollback");
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    // ------------------------------------------------------------------ trava da linha citada

    /// <summary>
    /// Registra as travas no protocolo ("KeyLock" a da chave, "Lock" a da linha) e, ao concedê-las, pode simular o que a
    /// outra requisição gravou enquanto esta esperava.
    /// </summary>
    private sealed class RecordingLineLock(List<string> steps, Func<Task>? whileWaiting = null,
        Func<Task>? whileWaitingForKey = null, Func<Task>? whileWaitingForNumber = null) : IFiscalAdjustmentLineLock
    {
        public List<Guid> Keys { get; } = [];
        public List<string> AccessKeys { get; } = [];
        public List<(string CardCode, string Number, string Series)> Numbers { get; } = [];

        public async Task LockCustomerNumberAsync(string cardCode, string number, string series, CancellationToken ct = default)
        {
            steps.Add("NumberLock");
            Numbers.Add((cardCode, number, series));
            if (whileWaitingForNumber is not null) await whileWaitingForNumber();
        }

        public async Task LockAccessKeyAsync(string accessKey, CancellationToken ct = default)
        {
            steps.Add("KeyLock");
            AccessKeys.Add(accessKey);
            if (whileWaitingForKey is not null) await whileWaitingForKey();
        }

        public async Task LockAsync(Guid salesInvoiceItemKey, CancellationToken ct = default)
        {
            steps.Add("Lock");
            Keys.Add(salesInvoiceItemKey);
            if (whileWaiting is not null) await whileWaiting();
        }
    }

    [Fact]
    public async Task With_cited_note_the_key_then_the_line_are_locked_inside_the_transaction_before_anything_is_written()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps);

        await Service(lineLock: lineLock).ExecuteAsync(Cited(), User);

        Assert.Equal([Key()], lineLock.AccessKeys);
        Assert.Equal([OriginItemKey], lineLock.Keys);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Lock"], Transaction!.Steps.Take(4));
        Assert.Equal("Commit", Transaction.Steps.Last());
    }

    [Fact]
    public async Task Without_cited_note_only_the_key_is_locked()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps);

        await Service(lineLock: lineLock).ExecuteAsync(Uncited() with { AccessKey = $" {Key()[..22]}.{Key()[22..]} " }, User);

        // A chave normalizada (sem espaços nem pontos) é o recurso da trava.
        Assert.Equal([Key()], lineLock.AccessKeys);
        Assert.Empty(lineLock.Keys);
        Assert.Equal(["Begin", "KeyLock", "NumberLock"], Transaction!.Steps.Take(3));
    }

    /// <summary>Documento vivo com a mesma chave, gravado por "outra requisição" enquanto esta esperava a trava da chave.</summary>
    private async Task SaleWithTheSameKeyAsync()
    {
        var other = _s.Invoice(OtherCustomer);
        other.InvoiceNumber = "000005555";
        other.InvoiceStatus = InvoiceStatus.Confirmed;
        other.ChaveNFe = Key();
        _s.Db.Context.SalesInvoices.Add(other);
        await _s.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Concurrent_registration_of_the_same_key_without_cited_note_is_refused_after_the_key_lock()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps, whileWaitingForKey: SaleWithTheSameKeyAsync);
        var service = Service(titles: true, lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Uncited(), User));

        Assert.Equal("Esta chave de acesso já está em outro documento (000005555).", e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Rollback"], Transaction!.Steps);
        var after = await CountsAsync();
        Assert.Equal(before with { Invoices = before.Invoices + 1, Items = before.Items + 1 }, after);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Concurrent_registration_of_the_same_key_with_cited_note_is_refused_after_the_locks()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps, whileWaitingForKey: SaleWithTheSameKeyAsync);
        var service = Service(titles: true, lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Cited(), User));

        Assert.Equal("Esta chave de acesso já está em outro documento (000005555).", e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Lock", "Rollback"], Transaction!.Steps);
        var after = await CountsAsync();
        Assert.Equal(before with { Invoices = before.Invoices + 1, Items = before.Items + 1 }, after);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    /// <summary>
    /// A mesma NF do mesmo cliente com outra chave, gravada por "outra requisição" enquanto esta esperava a trava: o número
    /// e a série são relidos dentro da transação.
    /// </summary>
    [Fact]
    public async Task Concurrent_registration_of_the_same_number_is_refused_inside_the_transaction()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps,
            whileWaitingForKey: () => CustomerReturnWithTheSameNumberAsync());
        var service = Service(titles: true, lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Uncited(), User));

        Assert.Equal(SameNumberMessage, e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Rollback"], Transaction!.Steps);
        var after = await CountsAsync();
        Assert.Equal(before with { Invoices = before.Invoices + 1, Items = before.Items + 1 }, after);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task The_customer_number_lock_is_taken_after_the_key_lock_with_the_stored_number_and_series()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps);

        await Service(lineLock: lineLock).ExecuteAsync(Uncited(), User);

        Assert.Equal([(SapDraftBillingScenario.CardCode, "000001234", "1")], lineLock.Numbers);
        Assert.Equal(["Begin", "KeyLock", "NumberLock"], Transaction!.Steps.Take(3));
    }

    /// <summary>
    /// Mesma NF do mesmo cliente com OUTRA chave, gravada por "outra requisição" enquanto esta esperava a trava do número
    /// (a trava da chave não as enfileira): a releitura do número, depois das duas travas, a enxerga.
    /// </summary>
    [Fact]
    public async Task Same_number_saved_while_waiting_for_the_number_lock_is_caught_by_the_recheck()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps, whileWaitingForNumber: () => CustomerReturnWithTheSameNumberAsync());
        var service = Service(titles: true, lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Uncited(), User));

        Assert.Equal(SameNumberMessage, e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Rollback"], Transaction!.Steps);
        var after = await CountsAsync();
        Assert.Equal(before with { Invoices = before.Invoices + 1, Items = before.Items + 1 }, after);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Busy_customer_number_lock_refuses_with_the_busy_message_and_rolls_back()
    {
        await SeedAsync();
        var lineLock = new RecordingLineLock(_saves.Steps,
            whileWaitingForNumber: () => throw new FiscalAdjustmentLineBusyException());
        var service = Service(titles: true, lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<FiscalAdjustmentLineBusyException>(() => service.ExecuteAsync(Cited(), User));

        Assert.Equal(SqlServerFiscalAdjustmentLineLock.BusyMessage, e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Rollback"], Transaction!.Steps);
        Assert.Equal(before, await CountsAsync());
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public void Customer_number_lock_resource_has_its_own_prefix_and_stays_within_the_applock_limit()
    {
        var normal = SqlServerFiscalAdjustmentLineLock.CustomerNumberResource(" c0001 ", "000001234", "1");
        var longCode = SqlServerFiscalAdjustmentLineLock.CustomerNumberResource(new string('X', 300), "000001234", "1");

        Assert.Equal("siagro:customer-tax-number:C0001:000001234:1", normal);
        Assert.True(longCode.Length <= 255);
        Assert.StartsWith("siagro:customer-tax-number:", longCode);
        Assert.EndsWith(":000001234:1", longCode);
        Assert.NotEqual(longCode, SqlServerFiscalAdjustmentLineLock.CustomerNumberResource(new string('Y', 300), "000001234", "1"));
    }

    [Fact]
    public void Access_key_lock_is_a_transaction_owned_applock_with_the_line_lock_timeout()
    {
        Assert.Equal(
            "EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', " +
            "@LockTimeout = 20000;", SqlServerFiscalAdjustmentLineLock.AccessKeySql);
        Assert.Equal("siagro:customer-tax-document:", SqlServerFiscalAdjustmentLineLock.AccessKeyResourcePrefix);
        Assert.True(("siagro:customer-tax-document:" + Key()).Length <= 255);
    }

    [Fact]
    public async Task Second_customer_return_sees_first()
    {
        await SeedAsync();
        // 40.000 kg na NF; enquanto esta esperava a trava, outra devolução do cliente gravou 39.500 kg.
        var lineLock = new RecordingLineLock(_saves.Steps,
            () => ReturnOfLineAsync(_origin.Key, OriginItemKey, SalesInvoiceType.FiscalReturn, 39_500m, byCustomer: true));
        var service = Service(lineLock: lineLock);
        var before = await CountsAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(Cited(), User));

        Assert.Equal("A devolução passa do que resta da NF: 500,000 KG.", e.Message);
        Assert.Equal(["Begin", "KeyLock", "NumberLock", "Lock", "Rollback"], Transaction!.Steps);
        var after = await CountsAsync();
        Assert.Equal((before.Invoices + 1, before.Items + 1), (after.Invoices, after.Items));
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    // ------------------------------------------------------------------ Review Focus 2: teto da devolução física

    /// <summary>Linha de 3.000 kg com 1.100 kg devolvidos fisicamente e a devolução do cliente de 150 kg citando-a.</summary>
    private async Task<(Guid LineKey, Guid ReturnKey)> CustomerReturnOnSmallLineAsync()
    {
        await SeedAsync();
        var sale = await OriginAsync("9877", o => o.Items.Single().Quantity = 3_000m);
        var lineKey = sale.Items.Single().Key!.Value;
        await ReturnOfLineAsync(sale.Key, lineKey, SalesInvoiceType.Return, 1_100m);

        var returnKey = await Service().ExecuteAsync(
            Uncited(150m, 150m * OriginPrice) with { OriginInvoiceKey = sale.Key, ItemCode = null, UsageCode = null }, User);
        return (lineKey, returnKey);
    }

    private PhysicalReturnFiscalGuard Guard() => NfeLoadRefusalTestSeed.FiscalReturnGuard(TestDb.CreateUnitOfWork(_s.DatabaseName), "SAPB1");

    [Fact]
    public async Task Live_customer_return_reduces_physical_return_ceiling()
    {
        var (lineKey, _) = await CustomerReturnOnSmallLineAsync();

        var fiscal = await Guard().FiscallyReturnedAsync([lineKey]);
        Assert.Equal(1_750m, 3_000m - 1_100m - fiscal[lineKey]);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Guard().EnsureWithinAsync([new PhysicalReturnLine(lineKey, 1_751m)]));
        Assert.Equal("A NF 9877 tem devolução fiscal 000001234 de 150,000 KG: cancele-a antes de devolver esta quantidade.",
            e.Message);
        await Guard().EnsureWithinAsync([new PhysicalReturnLine(lineKey, 1_750m)]);
    }

    [Fact]
    public async Task Cancelled_customer_return_frees_ceiling()
    {
        var (lineKey, returnKey) = await CustomerReturnOnSmallLineAsync();
        var stored = await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returnKey);
        stored.InvoiceStatus = InvoiceStatus.Cancelled;
        await _s.Db.SaveChangesAsync();

        Assert.Empty(await Guard().FiscallyReturnedAsync([lineKey]));
        await Guard().EnsureWithinAsync([new PhysicalReturnLine(lineKey, 1_900m)]);
    }

    // ------------------------------------------------------------------ títulos (Tarefa 5 pelo fluxo real)

    private async Task<List<FinancialDocument>> TitlesAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.FinancialDocuments.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Title_without_cited_note()
    {
        await SeedAsync();

        var key = await Service(titles: true).ExecuteAsync(Uncited(), User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var title = await context.FinancialDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FinancialDocumentOrigin.SalesInvoiceNoContract, key, FinancialDocumentNature.SalesReturn, 90_000m, Today),
            (title.OriginType, title.OriginKey!.Value, title.Nature, title.NetAmount, title.DueDate));
        Assert.Null(title.SalesContractKey);
        Assert.Equal(0m, title.SettledAmount);
        AssertProtocol("Commit");
    }

    [Fact]
    public async Task Title_with_cited_note()
    {
        await SeedAsync();
        await FinancialDocumentTestServices.SalesFirmSync(_s.Db, erp: "SAPB1").EnqueueSyncAsync([OriginItemKey], User);
        await _s.Db.SaveChangesAsync();

        var key = await Service(titles: true).ExecuteAsync(Cited(), User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var refund = await context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.SalesInvoiceKey == key);
        Assert.Equal((FinancialDocumentNature.SalesReturn, 90_000m, 90_000m, _s.Contract.Key),
            (refund.Nature, refund.NetAmount, refund.SettledAmount, refund.SalesContractKey!.Value));
        var firm = await context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.SalesInvoiceKey == _origin.Key);
        Assert.Equal(90_000m, firm.SettledAmount);
        AssertProtocol("Commit");
    }

    // ------------------------------------------------------------------ registro no container

    [Fact]
    public void Registered_in_both_modes()
    {
        Assert.Contains(new ServiceCollection().AddStandAloneServices().AddApplicationServices(),
            d => d.ServiceType == typeof(FiscalCustomerReturnCreateService));
        Assert.Contains(new ServiceCollection().AddSapServices().AddApplicationServices(),
            d => d.ServiceType == typeof(FiscalCustomerReturnCreateService));
    }

    /// <summary>S-4: o leitor da unidade de venda do SAP existe em SAPB1 (sem ele, toda devolução do cliente é recusada).</summary>
    [Fact]
    public void Sales_unit_reader_is_registered_in_sapb1()
    {
        Assert.Contains(new ServiceCollection().AddSapServices(), d => d.ServiceType == typeof(SapItemSalesUnitReader));
        Assert.DoesNotContain(new ServiceCollection().AddStandAloneServices(),
            d => d.ServiceType == typeof(SapItemSalesUnitReader));
    }

    // ------------------------------------------------------------------ transação emulada (a mesma da parte A)

    private sealed class SaveLog : SaveChangesInterceptor
    {
        public List<string> Steps { get; } = [];
        public List<(IEntityType Type, object Entity)> Inserted { get; } = [];
        public int? FailAtSave { get; set; }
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

    private sealed class Recorder(UnitOfWork inner, SaveLog saves, string databaseName, bool failCommit) : IUnitOfWork
    {
        public List<string> Steps => saves.Steps;
        public AppDbContext Context => inner.Context;

        public Task BeginTransactionAsync()
        {
            saves.Steps.Add("Begin");
            saves.Inserted.Clear();
            return inner.BeginTransactionAsync();
        }

        public Task CommitAsync()
        {
            saves.Steps.Add("Commit");
            return failCommit ? throw new InvalidOperationException("Falha simulada no commit.") : inner.CommitAsync();
        }

        public async Task RollbackAsync()
        {
            saves.Steps.Add("Rollback");
            await inner.RollbackAsync();
            inner.Context.ChangeTracker.Clear();

            await using var context = new AppDbContext(TestDb.Options(databaseName));
            foreach (var (type, entity) in saves.Inserted)
            {
                if (type.IsOwned() || type.HasSharedClrType)
                    continue;
                var key = type.FindPrimaryKey()!.Properties.Select(p => p.GetGetter().GetClrValue(entity)).ToArray();
                if (await context.FindAsync(type.ClrType, key) is { } row)
                    context.Remove(row);
            }

            await context.SaveChangesAsync();
            saves.Inserted.Clear();
        }

        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }
}
