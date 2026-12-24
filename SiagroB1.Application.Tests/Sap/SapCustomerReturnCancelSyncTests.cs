using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.SalesInvoices;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Sap;
using UsageService = SiagroB1.Application.Services.UsageService;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 parte B, tarefa 7 (spec §7): a devolução do cliente (<c>FiscalReturn</c> com a NF emitida pelo cliente, lançada
/// no SAP como nota de crédito externa) NÃO se cancela pelo Siagro: o usuário cancela a nota de crédito no SAP e a
/// sincronização acompanha (<c>SalesInvoicesCancelService.CancelForSapCancelledCreditMemoAsync</c>). Os documentos nascem
/// do serviço da tarefa 6, com e sem NF citada. Nada fala com SAP, Service Layer ou TaxPlus reais.
/// </summary>
public sealed class SapCustomerReturnCancelSyncTests : IDisposable
{
    private const string User = "maria";
    private const int OriginDocEntry = 500;
    private const int CustomerDraftEntry = 9100;
    private const int CreditMemoEntry = 18900;
    private static readonly DateTime CustomerIssueDate = new(2026, 12, 18);

    private static readonly SapServiceLayerOptions SapOptions =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    private readonly SapDraftBillingScenario _s = new();
    private readonly SapErpDbContext _sapErp = new(new DbContextOptionsBuilder<SapErpDbContext>()
        .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly InMemorySapInvoiceSyncLock _lock = new();
    private UnitOfWork _db = null!;
    private ServiceProvider _provider = null!;
    private int _saleUsage;
    private SalesInvoice _origin = null!;

    public void Dispose()
    {
        _provider?.Dispose();
        _sapErp.Dispose();
        _s.Dispose();
    }

    private sealed class BrasiliaClock : TimeProvider
    {
        // 01h UTC de 23/12 = 22h de 22/12 em Brasília.
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => NfeIssueInputAssembler.BrasiliaZone;
    }

    /// <summary>Add-on de mentira que registra toda pergunta: a nota do cliente nunca o consulta.</summary>
    private sealed class CountingFiscal : ISapFiscalDocumentSource
    {
        public List<int> Asked { get; } = [];
        public bool IsAvailable => true;
        public bool QueriesPerDocument => false;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            Asked.AddRange(invoices.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            Asked.AddRange(invoices.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                new Dictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>());
        }

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
            IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default)
        {
            Asked.AddRange(creditMemos.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());
        }
    }

    // ------------------------------------------------------------------ cenário

    private async Task SeedAsync()
    {
        await _s.SeedAsync();
        // Sem interceptor: a criação é a da tarefa 6, provada à parte; o do cancelamento vai nos escopos da sincronização.
        _db = TestDb.CreateUnitOfWork(_s.DatabaseName);

        _s.Db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            FiscalCoverageEnabled = true, FiscalCoverageStartDate = new DateTime(2026, 12, 1), FiscalAdjustmentsEnabled = true,
        });
        await _s.Db.SaveChangesAsync();

        _saleUsage = (await _s.Db.Context.Usages.AsNoTracking().SingleAsync()).Code;
        _origin = await OriginAsync();

        _s.Sap.DraftFactory = d => new SapDocumentResult(CustomerDraftEntry, null, 0m, null, null,
            d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());
        _s.Sap.CreditMemoAfterConvert = new SapDocumentResult(CreditMemoEntry, CreditMemoEntry, 0m, 1234, "1", []);
        // OITM: SOJA vendida em KG (a devolução do cliente só é lançada para produto em KG no SAP).
        _sapErp.Items.Add(new Domain.Entities.SAP.Item { ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", SalesUom = "KG" });
        await _sapErp.SaveChangesAsync();

        BuildProvider();
    }

    /// <summary>NF de venda emitida no SAP (NF 9876), confirmada e autorizada, alocada no contrato do cenário.</summary>
    private async Task<SalesInvoice> OriginAsync()
    {
        var origin = _s.Invoice();
        origin.InvoiceNumber = "000009876";
        origin.TaxDocumentNumber = "9876";
        origin.InvoiceDate = new DateTime(2026, 12, 10);
        origin.InvoiceStatus = InvoiceStatus.Confirmed;
        origin.NfeStatus = NfeStatus.Authorized;
        origin.SapDraftEntry = 400;
        origin.SapDocEntry = OriginDocEntry;
        origin.PaymentConditionCode = 1;
        origin.Items.Single().UsageCode = _saleUsage;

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

    private static FakeBusinessPartnerService Partners() => new(
        names: new Dictionary<string, string> { [SapDraftBillingScenario.CardCode] = "CLIENTE TESTE" },
        states: new Dictionary<string, string> { [SapDraftBillingScenario.CardCode] = "RS" });

    private static FakeItemService Items() => new(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" });

    /// <summary>O serviço da tarefa 6, com os títulos (firme da venda e da devolução) ligados.</summary>
    private FiscalCustomerReturnCreateService CreateReturnService()
    {
        var db = _db;
        const string erp = "SAPB1";
        var config = TaxTestServices.Config(erp);
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        var gate = TaxTestServices.IssuanceGate(db, erp);
        var draft = new SapSalesInvoiceDraftService(db, gate, _s.Sap, _s.Log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, sapErp: _sapErp);
        var confirm = NfeLoadRefusalTestSeed.ConfirmService(db, erp: erp, erpDraft: draft,
            salesFirmSync: FinancialDocumentTestServices.SalesFirmSync(db, erp: erp),
            salesNoContract: FinancialDocumentTestServices.SalesNoContract(db, erp: erp));
        var links = new FiscalAdjustmentLinksService(db.Context, config, new FakeNfeNumberReservationService { NonReentrant = true });
        var clock = new BrasiliaClock();
        var issue = new SapSalesInvoiceIssueService(db, gate, _s.Sap, _s.Log, clock,
            NullLogger<SapSalesInvoiceIssueService>.Instance, new FakeNfeNumberReservationService(),
            new SapInvoiceDraftKeyLookup(_sapErp), draft);
        var sapTaxDocument = new SapSalesReturnTaxDocumentService(db, _s.Sap, _s.Log, SapOptions, issue, draft, clock,
            new TestLogger<SapSalesReturnTaxDocumentService>());
        var partners = Partners();
        var create = new SalesInvoicesCreateService(
            db, partners, Items(), new FakeDocNumberSequenceService(),
            new SalesInvoicesUsageGuardService(usages, config, gate),
            new SalesInvoicesCfopResolveService(db, usages, partners),
            TaxTestServices.InactiveApply(db), TaxTestServices.FiscalComplement(db, erp),
            NullLogger<SalesInvoicesCreateService>.Instance, configuration: config);
        return new FiscalCustomerReturnCreateService(db, config, create, confirm, links, usages, Items(), partners,
            new CustomerTaxDocumentChecks(db, partners, clock), gate, clock,
            NullLogger<FiscalCustomerReturnCreateService>.Instance, new SqlServerFiscalAdjustmentLineLock(db.Context),
            sapTaxDocument, new SapItemSalesUnitReader(_sapErp));
    }

    private static string Key(string number = "1234", string series = "1", string issuer = "07526557000100")
    {
        var first43 = "41" + "2612" + issuer + "55" + series.PadLeft(3, '0') + number.PadLeft(9, '0') + "1" + "12345678";
        return first43 + SupplierNfeKeyGuard.CheckDigit(first43);
    }

    private CustomerReturnCreateRequest Uncited() =>
        new(SapDraftBillingScenario.CardCode, "01", Key(), "1234", "001", CustomerIssueDate, null, null, "SOJA", _saleUsage,
            1_000m, 90_000m, null, []);

    private CustomerReturnCreateRequest Cited() =>
        Uncited() with { OriginInvoiceKey = _origin.Key, ItemCode = null, UsageCode = null };

    private Guid OriginItemKey => _origin.Items.Single().Key!.Value;

    /// <summary>
    /// A devolução do cliente criada pelo serviço da tarefa 6 e a nota de crédito dela no banco do SAP (cancelada ou não).
    /// O <c>BPLId</c> do SAP é o código da filial em texto: o cenário usa "01", a nota de crédito "1".
    /// </summary>
    private async Task<Guid> CustomerReturnAsync(bool cited, bool withAllocation = true, string canceled = "N")
    {
        var request = (cited ? Cited() : Uncited()) with
        {
            Allocations = withAllocation
                ? [new FiscalAdjustmentAllocation(OriginItemKey, _s.Contract.Key, -1_000m, -90_000m)]
                : [],
        };
        var key = await CreateReturnService().ExecuteAsync(request, User);

        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var stored = await context.SalesInvoices.SingleAsync(i => i.Key == key);
        stored.BranchCode = "1";
        await context.SaveChangesAsync();

        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CreditMemoEntry, CustomerDraftEntry, 1, 90_000m,
            serial: 1234, seriesStr: "1", canceled: canceled);
        return key;
    }

    private async Task CancelCreditMemoInSapAsync()
    {
        (await _sapErp.SapCreditMemos.SingleAsync(i => i.DocEntry == CreditMemoEntry)).Canceled = "Y";
        await _sapErp.SaveChangesAsync();
    }

    private AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(_s.DatabaseName)
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
        .AddInterceptors(new FiscalCoverageSyncInterceptor(false))
        .Options);

    private void BuildProvider()
    {
        var clock = new BrasiliaClock();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => NewContext());
        services.AddScoped(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<NfeNumberReservationService>(_emission);
        services.AddScoped(sp => CancelService(sp.GetRequiredService<UnitOfWork>()));
        _provider = services.BuildServiceProvider();
    }

    /// <summary>O cancelamento do container de SAPB1: títulos da venda e sem contrato ligados.</summary>
    private SalesInvoicesCancelService CancelService(UnitOfWork uow)
    {
        var ctx = uow.Context;
        var draft = new SapSalesInvoiceDraftService(uow, TaxTestServices.IssuanceGate(uow, "SAPB1"), _s.Sap, _s.Log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, draftKeyLookup: new SapInvoiceDraftKeyLookup(_sapErp),
            sapErp: _sapErp);
        return new SalesInvoicesCancelService(uow, new SalesShipmentReleasesRecalculateShippedService(ctx),
            new SalesContractsAllocationDeleteForInvoiceService(uow),
            new ShipmentLoadsBalanceHookService(ctx, new ShipmentLoadsMovementLogService(ctx)),
            NullLogger<SalesInvoicesCancelService>.Instance,
            salesFirmSync: FinancialDocumentTestServices.SalesFirmSync(uow, erp: "SAPB1"),
            salesNoContract: FinancialDocumentTestServices.SalesNoContract(uow, erp: "SAPB1"),
            erpDraft: draft, clock: new BrasiliaClock());
    }

    private SapInvoiceSyncService Sync(ISapFiscalDocumentSource? fiscal = null) =>
        new(NewContext(), _sapErp, fiscal ?? new CountingFiscal(), _provider.GetRequiredService<IServiceScopeFactory>(),
            new BrasiliaClock(), NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext(), _lock, _s.Sap, _s.Log,
            SapOptions, new SapInvoiceDraftKeyLookup(_sapErp));

    private Task RoundAsync(ISapFiscalDocumentSource? fiscal = null) =>
        Sync(fiscal).ExecuteAsync(CancellationToken.None, force: true);

    // ------------------------------------------------------------------ leitura

    private async Task<SalesInvoice> StoredAsync(Guid key)
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
    }

    private async Task<FiscalOnlyEffectsSnapshot> SnapshotAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await FiscalOnlyEffectsSnapshot.TakeAsync(context, _s.Contract.Key, _s.Load.Key, _origin.Key);
    }

    private async Task<List<FinancialDocument>> TitlesAsync(Guid invoiceKey)
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.FinancialDocuments.AsNoTracking().Where(d => d.SalesInvoiceKey == invoiceKey || d.OriginKey == invoiceKey)
            .ToListAsync();
    }

    private async Task<List<FiscalCoverageLink>> LinksAsync(Guid invoiceKey)
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var itemKeys = await context.SalesInvoicesItems.Where(i => i.SalesInvoiceKey == invoiceKey).Select(i => i.Key).ToListAsync();
        return await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => itemKeys.Contains(l.SalesInvoiceItemKey)).ToListAsync();
    }

    // ------------------------------------------------------------------ rodada sem mudança

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round_without_change_in_the_sap_changes_nothing(bool cited)
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited);
        var before = await StoredAsync(key);
        var snapshot = await SnapshotAsync();
        var titles = (await TitlesAsync(key)).Select(t => (t.Key, t.Nature, t.NetAmount, t.SettledAmount, t.Status)).ToList();
        var fiscal = new CountingFiscal();

        await RoundAsync(fiscal);

        var saved = await StoredAsync(key);
        Assert.Empty(fiscal.Asked); // a nota do cliente não consulta a fonte fiscal
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Equal(before.TaxDocumentNumber, saved.TaxDocumentNumber);
        Assert.Equal(before.ChaveNFe, saved.ChaveNFe);
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(titles, (await TitlesAsync(key)).Select(t => (t.Key, t.Nature, t.NetAmount, t.SettledAmount, t.Status)).ToList());
        Assert.All(await LinksAsync(key), l => Assert.NotEqual(FiscalCoverageStatus.Reversed, l.Status));
        Assert.Equal(snapshot, await SnapshotAsync());
    }

    // ------------------------------------------------------------------ nota de crédito cancelada no SAP

    [Fact]
    public async Task Credit_memo_cancelled_in_the_sap_without_a_cited_note_cancels_the_return_and_its_title()
    {
        await SeedAsync();
        var before = await SnapshotAsync();
        var key = await CustomerReturnAsync(cited: false);
        var customerNote = await StoredAsync(key);
        Assert.Equal(before, await SnapshotAsync());
        var title = Assert.Single(await TitlesAsync(key));
        Assert.Equal((FinancialDocumentNature.SalesReturn, FinancialDocumentOrigin.SalesInvoiceNoContract),
            (title.Nature, title.OriginType));
        var fiscal = new CountingFiscal();
        await CancelCreditMemoInSapAsync();

        await RoundAsync(fiscal);

        var saved = await StoredAsync(key);
        AssertCancelledKeepingCustomerNote(saved, customerNote);
        Assert.Empty(fiscal.Asked);
        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(await TitlesAsync(key)).Status);
        var links = await LinksAsync(key);
        Assert.NotEmpty(links);
        Assert.All(links, l => Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada"), (l.Status, l.ReversalReason)));
        Assert.All(links, l => Assert.False(l.ReversedManually));
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Credit_memo_cancelled_in_the_sap_with_a_cited_note_cancels_the_titles_and_undoes_the_netting()
    {
        await SeedAsync();
        await FinancialDocumentTestServices.SalesFirmSync(_s.Db, erp: "SAPB1").EnqueueSyncAsync([OriginItemKey], User);
        await _s.Db.SaveChangesAsync();
        var before = await SnapshotAsync();
        var key = await CustomerReturnAsync(cited: true);
        var customerNote = await StoredAsync(key);
        var nettedFirm = Assert.Single(await TitlesAsync(_origin.Key));
        Assert.Equal(90_000m, nettedFirm.SettledAmount);
        await CancelCreditMemoInSapAsync();

        await RoundAsync();

        var saved = await StoredAsync(key);
        AssertCancelledKeepingCustomerNote(saved, customerNote);
        var returnTitles = await TitlesAsync(key);
        Assert.NotEmpty(returnTitles);
        Assert.All(returnTitles, t => Assert.Equal(FinancialDocumentStatus.Canceled, t.Status));
        var firm = Assert.Single(await TitlesAsync(_origin.Key));
        Assert.Equal(0m, firm.SettledAmount);
        Assert.Equal(FinancialDocumentStatus.Open, firm.Status);
        var links = await LinksAsync(key);
        Assert.NotEmpty(links);
        Assert.All(links, l => Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada"), (l.Status, l.ReversalReason)));
        Assert.Equal(before, await SnapshotAsync());
    }

    /// <summary>Cancelada, com a NF do cliente intacta (D-4): o documento segue dizendo de qual NF era.</summary>
    private static void AssertCancelledKeepingCustomerNote(SalesInvoice saved, SalesInvoice before)
    {
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(before.TaxDocumentNumber, saved.TaxDocumentNumber);
        Assert.Equal(before.TaxDocumentSeries, saved.TaxDocumentSeries);
        Assert.Equal(before.ChaveNFe, saved.ChaveNFe);
        Assert.Equal(before.TaxDocumentIssueDate, saved.TaxDocumentIssueDate);
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Sync_cancel_of_customer_return_keeps_the_customer_note()
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited: false);
        var before = await StoredAsync(key);
        Assert.True(before.TaxDocumentIssuedByThirdParty);
        Assert.False(string.IsNullOrEmpty(before.ChaveNFe));
        Assert.NotNull(before.TaxDocumentNumber);
        Assert.NotNull(before.TaxDocumentSeries);
        Assert.NotNull(before.TaxDocumentIssueDate);
        await CancelCreditMemoInSapAsync();

        await RoundAsync();

        AssertCancelledKeepingCustomerNote(await StoredAsync(key), before);
    }

    [Fact]
    public async Task Same_customer_note_can_be_registered_again_after_the_cancel()
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited: false);
        await CancelCreditMemoInSapAsync();
        await RoundAsync();
        var cancelled = await StoredAsync(key);
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.InvoiceStatus);
        Assert.False(string.IsNullOrEmpty(cancelled.ChaveNFe));

        var checks = new CustomerTaxDocumentChecks(TestDb.CreateUnitOfWork(_s.DatabaseName), Partners(), new BrasiliaClock());
        await checks.EnsureAccessKeyNotUsedAsync(cancelled.ChaveNFe!);
    }

    [Fact]
    public async Task Already_cancelled_customer_return_answers_already_cancelled_not_cancel_in_the_sap()
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited: false);
        await CancelCreditMemoInSapAsync();
        await RoundAsync();
        await using var scope = _provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>();

        var cancel = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(key, User));
        var rehearsal = await Assert.ThrowsAsync<DefaultException>(() => service.EnsureCanCancelAsync(key));

        Assert.Equal("Documento já está cancelado.", cancel.Message);
        Assert.Equal("Documento já está cancelado.", rehearsal.Message);
    }

    // ------------------------------------------------------------------ "Cancelar" do Siagro e do TaxPlus

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_from_siagro_is_refused(bool cited)
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited);
        var snapshot = await SnapshotAsync();
        await using var scope = _provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>();

        var cancel = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(key, User));
        var rehearsal = await Assert.ThrowsAsync<DefaultException>(() => service.EnsureCanCancelAsync(key));
        var afterTaxPlus = await Assert.ThrowsAsync<DefaultException>(() => service.EnsureCanCancelAsync(key, sapIssuedCancellation: true));

        Assert.Equal(SalesInvoicesCancelService.CustomerReturnCancelMessage, cancel.Message);
        Assert.Equal(SalesInvoicesCancelService.CustomerReturnCancelMessage, rehearsal.Message);
        Assert.Equal(SalesInvoicesCancelService.CustomerReturnCancelMessage, afterTaxPlus.Message);
        Assert.Equal("A devolução do cliente se cancela no SAP: cancele a nota de crédito lá e o Siagro acompanha pela sincronização.",
            SalesInvoicesCancelService.CustomerReturnCancelMessage);
        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
        Assert.Equal(snapshot, await SnapshotAsync());
    }

    [Fact]
    public async Task Physical_return_with_an_informed_note_keeps_the_informed_note_message()
    {
        await SeedAsync();
        var physical = _s.Invoice();
        physical.InvoiceType = SalesInvoiceType.Return;
        physical.IsNfeReturn = true;
        physical.TaxDocumentIssuedByThirdParty = true;
        physical.InvoiceStatus = InvoiceStatus.Confirmed;
        physical.SalesInvoiceOriginKey = _origin.Key;
        _s.Db.Context.SalesInvoices.Add(physical);
        await _s.Db.SaveChangesAsync();
        await using var scope = _provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>();

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(physical.Key, User));

        Assert.Equal(SalesInvoicesCancelService.InformedNoteMessage, e.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_through_taxplus_path_is_refused(bool cited)
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited);
        var snapshot = await SnapshotAsync();
        await using var scope = _provider.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<UnitOfWork>();
        var service = new SapSalesInvoiceCancelService(uow, null!, null!, _s.Sap, SapOptions, _sapErp, _s.Log,
            scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>(), _emission, new BrasiliaClock(),
            NullLogger<SapSalesInvoiceCancelService>.Instance);

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.CancelAsync(key, "Justificativa de teste", User));

        Assert.Equal(SapSalesInvoiceCancelService.CustomerNoteMessage, e.Message);
        Assert.Empty(_s.Sap.CancelledCreditMemos);
        Assert.Equal(InvoiceStatus.Confirmed, (await StoredAsync(key)).InvoiceStatus);
        Assert.Equal(snapshot, await SnapshotAsync());
    }

    // ------------------------------------------------------------------ RG9

    [Fact]
    public async Task Live_customer_return_blocks_cancelling_the_cited_note_and_is_named()
    {
        await SeedAsync();
        var key = await CustomerReturnAsync(cited: true);
        var returnNumber = (await StoredAsync(key)).InvoiceNumber;

        var dependents = await SalesInvoiceDependents.ListAsync(NewContext(), _origin.Key);

        Assert.Equal([$"devolução fiscal {returnNumber} (Confirmada)"], dependents);

        await using var scope = _provider.CreateAsyncScope();
        var cancel = scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>();
        var e = await Assert.ThrowsAsync<DefaultException>(() => cancel.EnsureCanCancelAsync(_origin.Key, sapIssuedCancellation: true));
        Assert.Contains($"devolução fiscal {returnNumber} (Confirmada)", e.Message);

        // Cancelada a devolução (pela sincronização), a NF citada deixa de ter dependentes.
        await CancelCreditMemoInSapAsync();
        await RoundAsync();

        Assert.Empty(await SalesInvoiceDependents.ListAsync(NewContext(), _origin.Key));
    }
}
