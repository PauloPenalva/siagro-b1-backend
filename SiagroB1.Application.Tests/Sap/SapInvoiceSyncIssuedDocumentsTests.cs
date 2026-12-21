using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using SiagroB1.Web.Actions.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 parte B (B12): a sincronização traz do SAP a situação da nota emitida pelo Siagro (documento com
/// <c>SapDraftEntry</c>). O documento do vínculo manual antigo segue o código de antes (SapInvoiceSyncServiceTests).
/// Nada aqui fala com o SAP: Service Layer, add-on fiscal e banco do SAP são de mentira.
/// </summary>
public class SapInvoiceSyncIssuedDocumentsTests
{
    private const int DraftEntry = 131416;
    private const int InvoiceEntry = 310026;
    private const string Reference = "A1B2C3D4E5F6";
    private const string Protocol = "135260000123456";

    private const string VanishedDraft =
        "O esboço deste documento não existe mais no SAP: estorne a confirmação e confirme de novo.";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly InMemorySapInvoiceSyncLock _lock = new();
    private readonly FakeSapServiceLayerClient _serviceLayer = new();
    private readonly SapDocumentRequestLog _requests;
    private readonly FakeNfeNumberReservationService _emission = new();

    public SapInvoiceSyncIssuedDocumentsTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ShipmentLoadsMovementLogService>();
        services.AddScoped<ShipmentLoadsBalanceHookService>();
        services.AddScoped<SalesShipmentReleasesRecalculateShippedService>();
        services.AddScoped<SalesContractsAllocationDeleteForInvoiceService>();
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddScoped<SalesInvoicesCancelService>();
        services.AddScoped<SalesInvoicesDeleteService>();
        services.AddScoped<SalesInvoicesChangeLogService>();
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        // Limpeza de órfãos chamada no fim da rodada (resolvida do escopo da empresa).
        services.AddSingleton<ISapServiceLayerClient>(_serviceLayer);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(WritableServiceLayer);
        services.AddScoped(sp => new SapDocumentRequestLog(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
        services.AddScoped<SapDraftOrphanCleaner>();
        // Trava de emissão do "Transmitir" (resolvida do escopo pelo ramo do esboço).
        services.AddSingleton<SiagroB1.Application.Services.Nfe.NfeNumberReservationService>(_emission);
        _provider = services.BuildServiceProvider();
        _context = new AppDbContext(TestDb.Options(_dbName));
        _requests = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
    }

    private static readonly SapServiceLayerOptions WritableServiceLayer =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    /// <summary>Add-on de mentira: várias linhas por DocEntry (InvOne compartilhado), a linha única é a primeira.</summary>
    private sealed class FakeFiscal(params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public bool IsAvailable => true;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry).ToDictionary(g => g.Key, g => g.First()));
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<SapFiscalDocumentInfo>)g.ToList()));
        }
    }

    private SapInvoiceSyncService Service(ISapFiscalDocumentSource? fiscal = null, bool withServiceLayer = true,
        ISapServiceLayerClient? serviceLayer = null, SapServiceLayerOptions? options = null) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, fiscal ?? new FakeFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock,
            withServiceLayer ? serviceLayer ?? _serviceLayer : null, withServiceLayer ? _requests : null, options);

    /// <summary>
    /// Chave de acesso: cUF(2) AAMM(4) CNPJ(14) mod(2) série(3) nNF(9) tpEmis(1) cNF(8) cDV(1).
    /// </summary>
    private static string AccessKey(string series = "001", string number = "000198233") =>
        "35" + "2611" + "12345678000199" + "55" + series + number + "1" + "12345678" + "9";

    // ---------- semeadura ----------

    /// <summary>Documento emitido pelo Siagro já efetivado no SAP (Transmitir): nota 310026, NF 198233 série 1.</summary>
    private async Task<SalesInvoice> SeedIssuedAsync(NfeStatus nfeStatus = NfeStatus.Processing,
        string? number = "000198233", string? series = "001", string? chave = null)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            BranchCode = "3",
            InvoiceNumber = "DS000001",
            InvoiceStatus = InvoiceStatus.Confirmed,
            SapDraftEntry = DraftEntry,
            SapDocEntry = InvoiceEntry,
            SapDocNum = InvoiceEntry,
            TaxDocumentNumber = number,
            TaxDocumentSeries = series,
            NfeStatus = nfeStatus,
            NfeStatusReason = nfeStatus == NfeStatus.Processing ? SapSalesInvoiceIssueService.SentReason : null,
            ChaveNFe = chave,
        };
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        return invoice;
    }

    /// <summary>
    /// Documento Confirmado com esboço ainda não efetivado, e o pedido que criou o esboço. <paramref name="withItem"/>:
    /// uma linha de total 100,00 (o mesmo da nota de <see cref="SapInvoiceResult"/>).
    /// </summary>
    private async Task<SalesInvoice> SeedDraftOnlyAsync(bool withItem = false)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            BranchCode = "3",
            InvoiceNumber = "DS000002",
            InvoiceStatus = InvoiceStatus.Confirmed,
            SapDraftEntry = DraftEntry,
        };
        if (withItem)
            invoice.AddItem(new SalesInvoiceItem
            {
                Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 10m,
            });
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();

        var request = await _requests.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, Reference, "tester");
        await _requests.CloseAsync(request, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        return invoice;
    }

    private async Task AddSapInvoiceAsync(string canceled = "N", int? serial = 198233, string? seriesStr = "1")
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = InvoiceEntry, DocNum = InvoiceEntry, BPLId = 3, Canceled = canceled, Serial = serial,
            SeriesStr = seriesStr,
        });
        await _sap.SaveChangesAsync();
    }

    private static SapDocumentResult SapInvoiceResult() => new(InvoiceEntry, InvoiceEntry, 100m, 198233, "1", []);

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SapDocumentRequests.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    /// <summary>A recusa dos dependentes (GAC-1226 §8) da NF 000198233 com a devolução de <see cref="AddBlockingReturnAsync"/>.</summary>
    private const string ReturnRefusal =
        "A NF 000198233 tem documentos dependentes. Cancele antes: devolução RET000001 (Pendente).";

    private async Task AddBlockingReturnAsync(Guid originKey)
    {
        _context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "RET000001",
            InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Pending, SalesInvoiceOriginKey = originKey,
        });
        await _context.SaveChangesAsync();
    }

    // ---------- autorizada / rejeitada ----------

    [Fact]
    public async Task Authorized_in_invone_fills_key_protocol_and_date()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var authorizedAt = new DateTime(2026, 11, 27, 8, 41, 12);
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol,
            AuthorizedAt: authorizedAt));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(AccessKey(), saved.ChaveNFe);
        Assert.Equal(Protocol, saved.NfeProtocol);
        Assert.Equal(authorizedAt, saved.NfeAuthorizedAt);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Authorized_without_a_date_from_the_addon_takes_the_sync_time()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(_clock.GetLocalNow().DateTime, saved.NfeAuthorizedAt);
    }

    [Fact]
    public async Task Authorized_completes_number_and_series_when_missing()
    {
        var invoice = await SeedIssuedAsync(number: null, series: null);
        await AddSapInvoiceAsync(serial: 198233, seriesStr: "1");
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
    }

    [Fact]
    public async Task Rejected_in_invone_marks_rejected_with_the_reason()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        const string reason = "Rejeição 539: Duplicidade de NF-e, com diferença na Chave de Acesso";
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, false, null,
            Rejected: true, StatusReason: reason));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal(reason, saved.NfeStatusReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Without_a_status_from_the_addon_the_document_stays_processing()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Null(saved.ChaveNFe);
    }

    // ---------- InvOne compartilhado: a chave tem de ser desta nota ----------

    [Theory]
    [InlineData("001", "000198234")] // outro número
    [InlineData("002", "000198233")] // outra série
    public async Task Access_key_of_another_invoice_number_is_ignored(string series, string number)
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(series, number), true, false, Protocol));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.NfeProtocol);
    }

    [Fact]
    public async Task Cancellation_from_invone_with_the_key_of_another_invoice_is_ignored()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddSapInvoiceAsync(canceled: "N");
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(number: "000000077"), false, true, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.False(saved.SapCancelPending);
    }

    // ---------- cancelada no SAP ----------

    [Fact]
    public async Task Cancelled_in_sap_cancels_the_document_through_the_nfe_path()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddSapInvoiceAsync(canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.CanceledBy);
        Assert.False(saved.SapCancelPending);
        // O último retorno não pode continuar "Autorizado o uso da NF-e." num documento cancelado.
        Assert.Equal(SapInvoiceSyncService.CancelledInSapReason, saved.NfeStatusReason);
    }

    // M7 (revisão final): texto neutro, também com a fonte TaxPlus.
    private const string InvOneOnlyCancelled =
        "O add-on fiscal indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.";

    [Fact]
    public async Task Cancelled_only_in_invone_marks_the_pendency_and_does_not_cancel()
    {
        // R15: o DBInvOne é compartilhado com a empresa de teste (cópia: mesma chave). Sem OINV cancelada, não cancela.
        var scenario = await SalesInvoiceDivergenceTestSeed.SeedAsync(_context, sapDocEntry: InvoiceEntry);
        var stored = await _context.SalesInvoices.SingleAsync(x => x.Key == scenario.InvoiceKey);
        stored.SapDraftEntry = DraftEntry;
        stored.NfeStatus = NfeStatus.Authorized;
        stored.TaxDocumentNumber = "000198233";
        stored.TaxDocumentSeries = "001";
        stored.ChaveNFe = AccessKey();
        // Saldo do contrato: o documento consome 29.800 kg do contrato pelo ledger.
        var contract = SiagroB1.Application.Tests.SalesContracts.SalesContractsAllocationTestSupport.NewContract(100_000m);
        contract.AllocatedVolume = SalesInvoiceDivergenceTestSeed.InvoiceQuantity;
        _context.SalesContracts.Add(contract);
        var line = await _context.SalesInvoicesItems.SingleAsync(i => i.SalesInvoiceKey == scenario.InvoiceKey);
        _context.SalesContractsAllocations.Add(SiagroB1.Application.Tests.SalesContracts.SalesContractsAllocationTestSupport
            .NewAllocation(contract.Key, line.Key!.Value, SalesInvoiceDivergenceTestSeed.InvoiceQuantity));
        await _context.SaveChangesAsync();
        var loadBefore = await LoadQuantitiesAsync(scenario.LoadKey);
        await AddSapInvoiceAsync(canceled: "N");
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, true, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Null(saved.CanceledAt);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(InvOneOnlyCancelled, saved.SapCancelPendingReason);
        Assert.Equal(loadBefore, await LoadQuantitiesAsync(scenario.LoadKey));
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        Assert.Equal(SalesInvoiceDivergenceTestSeed.InvoiceQuantity,
            (await fresh.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == contract.Key)).AllocatedVolume);
        Assert.Equal(1, await fresh.SalesContractsAllocations.CountAsync(a => a.SalesContractKey == contract.Key));
    }

    private async Task<(decimal Available, ShipmentLoadStatus Status)> LoadQuantitiesAsync(Guid loadKey)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        var load = await fresh.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == loadKey);
        return (load.AvailableQuantity, load.Status);
    }

    [Fact]
    public async Task Invone_only_pendency_is_cleared_when_the_condition_disappears()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddSapInvoiceAsync(canceled: "N");
        await Service(new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, true, null)))
            .ExecuteAsync(CancellationToken.None, force: true);
        Assert.True((await ReloadAsync(invoice.Key)).SapCancelPending);

        await Service(new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol)))
            .ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapCancelDetectedAt);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Invone_only_pendency_gives_way_to_the_cancellation_once_oinv_is_cancelled()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddSapInvoiceAsync(canceled: "N");
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, true, null));
        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);
        Assert.True((await ReloadAsync(invoice.Key)).SapCancelPending);

        (await _sap.SapInvoices.SingleAsync(i => i.DocEntry == InvoiceEntry)).Canceled = "Y";
        await _sap.SaveChangesAsync();
        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal("Cancelada no SAP", saved.NfeCancellationReason);
        Assert.False(saved.SapCancelPending);
    }

    // ---------- InvOne compartilhado: todas as linhas do DocEntry (R16) ----------

    [Fact]
    public async Task Authorized_row_of_another_company_does_not_hide_this_documents_row()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var otherCompany = AccessKey(number: "000198777");
        var fiscal = new FakeFiscal(
            new SapFiscalDocumentInfo(InvoiceEntry, otherCompany, true, false, "135269999999999"),
            new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(AccessKey(), saved.ChaveNFe);
        Assert.Equal(Protocol, saved.NfeProtocol);
    }

    [Fact]
    public async Task Only_the_row_of_another_company_keeps_the_document_processing()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var fiscal = new FakeFiscal(
            new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(number: "000198777"), true, false, "135269999999999"),
            new SapFiscalDocumentInfo(InvoiceEntry, null, true, false, "135260000000001"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.NfeProtocol);
    }

    [Fact]
    public async Task Cancellation_refused_by_a_business_rule_marks_the_pendency()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddBlockingReturnAsync(invoice.Key);
        await AddSapInvoiceAsync(canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(ReturnRefusal, saved.SapCancelPendingReason);
        Assert.Equal(_clock.GetLocalNow().DateTime, saved.SapCancelDetectedAt);
    }

    // ---------- esboço ainda não efetivado ----------

    [Fact]
    public async Task Closed_draft_whose_invoice_exists_is_adopted()
    {
        var invoice = await SeedDraftOnlyAsync();
        // Transmitir com resultado incerto: o pedido de efetivação ficou Unknown.
        var conversion = await _requests.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, Reference, "tester");
        await _requests.CloseAsync(conversion, SapRequestStatus.Unknown, DraftEntry, error: "timeout");
        _serviceLayer.InvoiceByReference = SapInvoiceResult();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(InvoiceEntry, saved.SapDocNum);
        Assert.Equal(DraftEntry, saved.SapDraftEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(SapSalesInvoiceIssueService.SentReason, saved.NfeStatusReason);
        Assert.Empty(_serviceLayer.ConvertedDrafts);

        var closed = (await RequestsAsync()).Single(r => r.Key == conversion);
        Assert.Equal(SapRequestStatus.Succeeded, closed.Status);
        Assert.Equal(InvoiceEntry, closed.SapDocEntry);
    }

    [Fact]
    public async Task Vanished_draft_without_invoice_marks_the_pendency()
    {
        var invoice = await SeedDraftOnlyAsync();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(VanishedDraft, saved.SapCancelPendingReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(DraftEntry, saved.SapDraftEntry);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task Open_draft_is_left_alone()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.DraftByReference = new SapDocumentResult(DraftEntry, null, 100m, null, null, []);

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Empty(_serviceLayer.DeletedDrafts);
    }

    [Fact]
    public async Task Unreachable_service_layer_skips_the_draft_without_pendency()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.FailFindInvoiceWith = new HttpRequestException("SAP fora do ar");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task After_the_first_service_layer_failure_the_other_drafts_wait_for_the_next_round()
    {
        var first = await SeedDraftOnlyAsync();
        var second = await SeedDraftOnlyAsync();
        _serviceLayer.FailFindInvoiceWith = new HttpRequestException("SAP fora do ar");

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(1, _serviceLayer.InvoiceLookups);
        Assert.False((await ReloadAsync(first.Key)).SapCancelPending);
        Assert.False((await ReloadAsync(second.Key)).SapCancelPending);
    }

    [Fact]
    public async Task A_refusal_tied_to_one_draft_does_not_stop_the_others()
    {
        // Recusa definitiva do SAP só para o filtro de um documento: os demais esboços seguem na mesma rodada.
        var first = await SeedDraftOnlyAsync();
        var second = await SeedDraftOnlyAsync();
        var sap = new FailFirstLookup(_serviceLayer, new DefaultException("O SAP recusou: Invalid filter"));

        await Service(serviceLayer: sap).ExecuteAsync(CancellationToken.None);

        Assert.Equal(2, sap.Lookups);
        var pending = new[] { await ReloadAsync(first.Key), await ReloadAsync(second.Key) }.Count(x => x.SapCancelPending);
        Assert.Equal(1, pending);
    }

    [Fact]
    public async Task A_no_response_refusal_stops_the_draft_round()
    {
        await SeedDraftOnlyAsync();
        await SeedDraftOnlyAsync();
        _serviceLayer.FailFindInvoiceWith =
            new DefaultException(SiagroB1.Infra.Sap.SapServiceLayerError.NoResponseMessage);

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(1, _serviceLayer.InvoiceLookups);
    }

    // ---------- F2 (R19): esboço lido pelo DocEntry ----------

    [Fact]
    public async Task Draft_closed_in_sap_without_an_invoice_found_marks_its_own_pendency()
    {
        // Comments editado no SAP e o esboço adicionado lá: a referência não acha nada, o DocEntry diz fechado.
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Closed;

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal("O esboço deste documento foi fechado no SAP fora do Siagro: localize a nota no SAP.",
            saved.SapCancelPendingReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Empty(_serviceLayer.DeletedDrafts);
    }

    [Fact]
    public async Task Draft_still_open_by_doc_entry_but_not_by_reference_is_left_alone_and_clears_the_draft_pendency()
    {
        var invoice = await SeedDraftOnlyAsync();
        var tracked = await _context.SalesInvoices.SingleAsync(x => x.Key == invoice.Key);
        tracked.SapCancelPending = true;
        tracked.SapCancelPendingReason = VanishedDraft;
        await _context.SaveChangesAsync();
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Open;

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(1, _serviceLayer.DraftStateLookups);
    }

    [Fact]
    public async Task Closed_draft_pendency_is_cleared_when_the_invoice_is_adopted()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        var tracked = await _context.SalesInvoices.SingleAsync(x => x.Key == invoice.Key);
        tracked.SapCancelPending = true;
        tracked.SapCancelPendingReason = SapInvoiceSyncService.DraftClosedOutsideMessage;
        await _context.SaveChangesAsync();
        _serviceLayer.InvoiceByReference = SapInvoiceResult();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
    }

    // ---------- F4: total da nota adotada ----------

    [Fact]
    public async Task Adopted_invoice_whose_total_differs_keeps_a_pendency_that_the_next_round_does_not_clear()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        _serviceLayer.InvoiceByReference = SapInvoiceResult() with { DocTotal = 112.34m };
        await AddSapInvoiceAsync();

        await Service().ExecuteAsync(CancellationToken.None, force: true);

        var expected = $"O total da nota no SAP ({112.34m:C2}) difere do total do documento ({100m:C2}): confira a nota no SAP.";
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(expected, saved.SapCancelPendingReason);

        // Rodada seguinte: o documento já tem a nota (ramo do emitido); nenhuma limpeza automática tira esta pendência.
        await Service().ExecuteAsync(CancellationToken.None, force: true);

        saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(expected, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Adopted_invoice_with_the_same_total_sets_no_pendency()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        _serviceLayer.InvoiceByReference = SapInvoiceResult();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
    }

    // ---------- F7 / F9: guarda de ambiente e login recusado ----------

    [Fact]
    public async Task Blocked_environment_guard_skips_drafts_and_orphan_cleaner()
    {
        // CompanyDB diferente do banco lido por SQL: a Service Layer responderia pela outra empresa.
        var invoice = await SeedDraftOnlyAsync();
        var otherCompany = new SapServiceLayerOptions("https://sap:50000/b1s/v1/", "SBO_PROD", "manager", "secret", false,
            "SBO_TEST");

        await Service(options: otherCompany).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(0, _serviceLayer.InvoiceLookups);
        Assert.Equal(0, _serviceLayer.DraftStateLookups);
        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Blocked_environment_guard_refuses_refresh_of_a_draft_only_document()
    {
        var invoice = await SeedDraftOnlyAsync();
        var otherCompany = new SapServiceLayerOptions("https://sap:50000/b1s/v1/", "SBO_PROD", "manager", "secret", false,
            "SBO_TEST");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(options: otherCompany).RefreshOneAsync(invoice.Key));

        Assert.Equal(SapInvoiceSyncService.SapUnavailableMessage, e.Message);
        Assert.Equal(0, _serviceLayer.InvoiceLookups);
    }

    [Fact]
    public async Task Writable_environment_guard_still_checks_drafts()
    {
        var invoice = await SeedDraftOnlyAsync();

        await Service(options: WritableServiceLayer).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(VanishedDraft, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Refused_login_stops_the_draft_round_and_skips_the_orphan_cleaner()
    {
        await SeedDraftOnlyAsync();
        await SeedDraftOnlyAsync();
        _serviceLayer.FailFindInvoiceWith = SapServiceLayerError.LoginRefused("Invalid login credential");
        // Órfão que a limpeza apagaria se rodasse.
        var orphan = await _requests.OpenAsync(Guid.NewGuid(), SapRequestOperation.CreateDraft, "0FF0FF0FF0FF", "tester");
        await _requests.CloseAsync(orphan, SapRequestStatus.Succeeded, draftEntry: 131999);
        var row = await _context.SapDocumentRequests.SingleAsync(r => r.Key == orphan);
        row.CreatedAt = _clock.GetLocalNow().DateTime.AddMinutes(-20);
        await _context.SaveChangesAsync();
        _serviceLayer.DraftByReference = new SapDocumentResult(131999, null, 100m, null, null, []);

        await Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(1, _serviceLayer.InvoiceLookups);
        Assert.Empty(_serviceLayer.DeletedDrafts);
    }

    /// <summary>Service Layer que falha só na primeira busca de nota; o resto vai para a de mentira.</summary>
    private sealed class FailFirstLookup(FakeSapServiceLayerClient inner, Exception failure) : ISapServiceLayerClient
    {
        public int Lookups { get; private set; }

        public Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default) =>
            inner.CreateDraftAsync(draft, ct);

        public Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default) => inner.DeleteDraftAsync(draftEntry, ct);

        public Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default) => inner.ConvertDraftAsync(draftEntry, ct);

        public Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default) => inner.CancelInvoiceAsync(docEntry, ct);

        public Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
            inner.FindDraftByReferenceAsync(reference, cardCode, ct);

        public Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
            ++Lookups == 1 ? throw failure : inner.FindInvoiceByReferenceAsync(reference, cardCode, ct);

        public Task<SapDraftState> GetDraftStateAsync(int draftEntry, CancellationToken ct = default) =>
            inner.GetDraftStateAsync(draftEntry, ct);

        public Task<SapDocumentResult?> FindDraftByReferenceAsync(
            string reference, string? cardCode, SapMarketingDocument document, CancellationToken ct = default) =>
            document == SapMarketingDocument.Invoice
                ? FindDraftByReferenceAsync(reference, cardCode, ct)
                : inner.FindDraftByReferenceAsync(reference, cardCode, document, ct);

        public Task<SapDocumentResult?> FindDocumentByReferenceAsync(
            SapMarketingDocument document, string reference, string? cardCode, CancellationToken ct = default) =>
            document == SapMarketingDocument.Invoice
                ? FindInvoiceByReferenceAsync(reference, cardCode, ct)
                : inner.FindDocumentByReferenceAsync(document, reference, cardCode, ct);

        public Task CancelDocumentAsync(SapMarketingDocument document, int docEntry, CancellationToken ct = default) =>
            document == SapMarketingDocument.Invoice
                ? CancelInvoiceAsync(docEntry, ct)
                : inner.CancelDocumentAsync(document, docEntry, ct);
    }

    [Fact]
    public async Task Cancelled_original_adopted_in_the_round_is_cancelled_in_the_same_round()
    {
        // A busca pela referência devolve a original cancelada quando é a única; OINV cancelada → pode cancelar.
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.InvoiceByReference = SapInvoiceResult();
        await AddSapInvoiceAsync(canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Refresh_while_the_nfe_is_being_transmitted_says_so()
    {
        var invoice = await SeedDraftOnlyAsync();
        _emission.EmissionBusy = true;
        _serviceLayer.InvoiceByReference = SapInvoiceResult();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().RefreshOneAsync(invoice.Key));

        Assert.Equal(SapSalesInvoiceDraftService.TransmittingMessage, e.Message);
        Assert.Equal(0, _serviceLayer.InvoiceLookups);
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Without_the_service_layer_drafts_are_not_checked()
    {
        var invoice = await SeedDraftOnlyAsync();

        await Service(withServiceLayer: false).ExecuteAsync(CancellationToken.None);

        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
        Assert.Equal(0, _serviceLayer.InvoiceLookups);
    }

    // ---------- Atualizar situação ----------

    [Fact]
    public async Task Refresh_of_one_document_ignores_interval_and_switch()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var lastRun = _clock.GetLocalNow().DateTime.AddMinutes(-1);
        _context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            InvoiceSyncEnabled = false, InvoiceSyncIntervalMinutes = 60, InvoiceSyncLastRunAt = lastRun,
        });
        await _context.SaveChangesAsync();
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), true, false, Protocol));

        var outcome = await Service(fiscal).RefreshOneAsync(invoice.Key);

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, outcome.InvoiceStatus);
        Assert.Equal(AccessKey(), outcome.AccessKey);
        Assert.Equal(NfeStatus.Authorized, (await ReloadAsync(invoice.Key)).NfeStatus);
        // Só o documento: a última execução da sincronização não muda.
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        Assert.Equal(lastRun, (await fresh.SapIntegrationSettings.AsNoTracking().SingleAsync()).InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Refresh_adopts_the_invoice_of_a_draft_converted_in_sap()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.InvoiceByReference = SapInvoiceResult();

        var outcome = await Service().RefreshOneAsync(invoice.Key);

        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(SapSalesInvoiceIssueService.SentReason, outcome.Reason);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Refresh_of_a_document_not_issued_by_siagro_is_refused()
    {
        var linked = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS000009",
            InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = InvoiceEntry,
        };
        _context.SalesInvoices.Add(linked);
        await _context.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().RefreshOneAsync(linked.Key));

        Assert.Equal(SapInvoiceSyncService.NotIssuedBySiagroMessage, e.Message);
    }

    [Fact]
    public async Task Refresh_with_the_service_layer_unreachable_says_so()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.FailFindInvoiceWith = new HttpRequestException("SAP fora do ar");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().RefreshOneAsync(invoice.Key));

        Assert.Equal(SapInvoiceSyncService.SapUnavailableMessage, e.Message);
        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Refresh_controller_refuses_in_standalone()
    {
        var controller = new SalesInvoicesRefreshSapStatusController(sync: null);

        var result = await controller.PostAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() });

        Assert.Equal(SalesInvoicesRefreshSapStatusController.SapOnlyMessage,
            Assert.IsType<BadRequestODataResult>(result).Error.Message);
    }

    [Fact]
    public async Task Refresh_controller_returns_400_when_the_document_is_not_issued_by_siagro()
    {
        var linked = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS000010",
            InvoiceStatus = InvoiceStatus.Confirmed,
        };
        _context.SalesInvoices.Add(linked);
        await _context.SaveChangesAsync();
        var controller = new SalesInvoicesRefreshSapStatusController(Service());

        var result = await controller.PostAsync(new ODataActionParameters { ["Key"] = linked.Key });

        Assert.Equal(SapInvoiceSyncService.NotIssuedBySiagroMessage,
            Assert.IsType<BadRequestODataResult>(result).Error.Message);
    }

    // ---------- fim da rodada: limpeza de órfãos ----------

    [Fact]
    public async Task The_sync_round_ends_with_the_orphan_cleaner()
    {
        // Faturamento desfeito cuja compensação falhou: pedido Succeeded com esboço, documento inexistente.
        var orphan = await _requests.OpenAsync(Guid.NewGuid(), SapRequestOperation.CreateDraft, "0FF0FF0FF0FF", "tester");
        await _requests.CloseAsync(orphan, SapRequestStatus.Succeeded, draftEntry: 131999);
        // O registro grava CreatedAt com DateTime.Now; aqui ele vai para 20 minutos antes do relógio do teste.
        var row = await _context.SapDocumentRequests.SingleAsync(r => r.Key == orphan);
        row.CreatedAt = _clock.GetLocalNow().DateTime.AddMinutes(-20);
        await _context.SaveChangesAsync();
        _serviceLayer.DraftByReference = new SapDocumentResult(131999, null, 100m, null, null, []);

        await Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([131999], _serviceLayer.DeletedDrafts);
    }

    // ---------- R23: fonte REAL do InvOne (em memória), fatos conferidos no banco real em 27/11/2026 ----------

    /// <summary>
    /// DBInvOne compartilhado: a base de teste (SBO_TEST, a do <see cref="WritableServiceLayer"/>) é a empresa 93 do
    /// InvOne para a filial 3; a produção (SBO_PROD) tem a empresa 3 — mesmo número da filial — com o MESMO DocEntry e a
    /// mesma chave, já autorizada.
    /// </summary>
    private static InvOneDbContext InvOneWithSharedCompanies()
    {
        var db = new InvOneDbContext(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseInMemoryDatabase($"invone-{Guid.NewGuid()}").Options);
        db.SettingCompanies.AddRange(
            new InvOneSettingCompany { Id = 1, CompanyId = 3, CompanyDb = "SBO_PROD" },
            new InvOneSettingCompany { Id = 2, CompanyId = 93, CompanyDb = "SBO_TEST" });
        db.Processes.Add(new InvOneProcess
        {
            BatchId = 900, CompanyId = 3, DocType = 13, DocEntry = InvoiceEntry, KeyNfe = AccessKey(), StatusId = 4,
            ProtocolNumber = "135999999999999", DataDeAutorizacao = new DateTime(2026, 11, 20, 10, 0, 0),
        });
        return db;
    }

    private static void AddInvOneRow(InvOneDbContext db, long batch, int status, DateTime? authorizedAt = null,
        string? protocol = null, string? hist = null)
    {
        db.Processes.Add(new InvOneProcess
        {
            BatchId = batch, CompanyId = 93, DocType = 13, DocEntry = InvoiceEntry, KeyNfe = AccessKey(), StatusId = status,
            ProtocolNumber = protocol, DataDeAutorizacao = authorizedAt,
        });
        if (hist is not null)
            db.ProcessHists.AddRange(
                new InvOneProcessHist { Id = (int)batch * 10, BatchId = batch, StatusId = 1, Hist = "Em processamento" },
                new InvOneProcessHist { Id = (int)batch * 10 + 1, BatchId = batch, StatusId = status, Hist = hist });
    }

    private InvOneFiscalDocumentSource RealInvOne(InvOneDbContext db) =>
        new(db, NullLogger<InvOneFiscalDocumentSource>.Instance, WritableServiceLayer);

    [Fact]
    public async Task Real_invone_rejection_marks_the_document_rejected_with_the_history_text()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        using var invOne = InvOneWithSharedCompanies();
        AddInvOneRow(invOne, batch: 1, status: 5, hist: "Rejeição 539: Duplicidade de NF-e");
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None);

        // A linha autorizada da produção (empresa 3, mesmo DocEntry e chave) não é desta empresa: não autoriza nada.
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal("Rejeição 539: Duplicidade de NF-e", saved.NfeStatusReason);
        Assert.Null(saved.ChaveNFe);
    }

    [Fact]
    public async Task Real_invone_internal_error_with_expired_certificate_is_a_rejection()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        using var invOne = InvOneWithSharedCompanies();
        AddInvOneRow(invOne, batch: 2, status: 12, hist: "[O Certificado está vencido!]");
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal("[O Certificado está vencido!]", saved.NfeStatusReason);
    }

    [Fact]
    public async Task Real_invone_authorization_stores_the_addon_authorization_date()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        var authorizedAt = new DateTime(2026, 11, 28, 9, 14, 51);
        using var invOne = InvOneWithSharedCompanies();
        AddInvOneRow(invOne, batch: 3, status: 4, authorizedAt: authorizedAt, protocol: Protocol);
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(authorizedAt, saved.NfeAuthorizedAt);
        Assert.NotEqual(_clock.GetLocalNow().DateTime, saved.NfeAuthorizedAt);
        Assert.Equal(Protocol, saved.NfeProtocol);
    }

    [Fact]
    public async Task Real_invone_rejected_document_later_authorized_becomes_authorized()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        using var invOne = InvOneWithSharedCompanies();
        AddInvOneRow(invOne, batch: 4, status: 5, hist: "Rejeição 225: Falha no Schema XML");
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None, force: true);
        Assert.Equal(NfeStatus.Rejected, (await ReloadAsync(invoice.Key)).NfeStatus);

        // O Fiscal corrige no SAP e o add-on reenvia: nova linha, autorizada.
        var authorizedAt = new DateTime(2026, 11, 28, 11, 0, 0);
        AddInvOneRow(invOne, batch: 5, status: 4, authorizedAt: authorizedAt, protocol: Protocol);
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(authorizedAt, saved.NfeAuthorizedAt);
    }

    // ---------- R24: nota do esboço pelo OINV.draftKey (conferido no banco real em 27/11/2026) ----------

    private async Task AddInvoiceByDraftKeyAsync(decimal total = 100m, string canceled = "N")
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = InvoiceEntry, DocNum = InvoiceEntry, BPLId = 3, Canceled = canceled, Serial = 198233, SeriesStr = "1",
            DraftKey = DraftEntry, DocTotal = total,
        });
        await _sap.SaveChangesAsync();
    }

    private SapInvoiceSyncService ServiceWithDraftKey(SapInvoiceDraftKeyLookup? lookup = null) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, new FakeFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock, _serviceLayer, _requests, null, lookup ?? new SapInvoiceDraftKeyLookup(_sap));

    [Fact]
    public async Task Draft_whose_invoice_comments_were_edited_is_adopted_by_draft_key()
    {
        // Comments editado no SAP: a referência não acha a nota e o esboço lê fechado — antes virava pendência.
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        var conversion = await _requests.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, Reference, "tester");
        await _requests.CloseAsync(conversion, SapRequestStatus.Unknown, DraftEntry, error: "timeout");
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Closed;
        await AddInvoiceByDraftKeyAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Empty(_serviceLayer.ConvertedDrafts);
        Assert.Equal(0, _serviceLayer.DraftStateLookups);
        Assert.Equal(SapRequestStatus.Succeeded, (await RequestsAsync()).Single(r => r.Key == conversion).Status);
    }

    [Fact]
    public async Task Adoption_by_draft_key_clears_the_closed_outside_pendency()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        var tracked = await _context.SalesInvoices.SingleAsync(x => x.Key == invoice.Key);
        tracked.SapCancelPending = true;
        tracked.SapCancelPendingReason = SapInvoiceSyncService.DraftClosedOutsideMessage;
        await _context.SaveChangesAsync();
        await AddInvoiceByDraftKeyAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Closed_draft_without_invoice_by_reference_nor_draft_key_keeps_the_closed_outside_pendency()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Closed;

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapInvoiceSyncService.DraftClosedOutsideMessage, saved.SapCancelPendingReason);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task Draft_without_its_creation_request_is_adopted_by_draft_key()
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS000003",
            InvoiceStatus = InvoiceStatus.Confirmed, SapDraftEntry = DraftEntry,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 10m,
        });
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        await AddInvoiceByDraftKeyAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(0, _serviceLayer.InvoiceLookups);
    }

    [Fact]
    public async Task Without_the_draft_key_lookup_the_closed_draft_still_becomes_a_pendency()
    {
        // Dependência ausente: comportamento de antes, mesmo com a nota no banco do SAP.
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Closed;
        await AddInvoiceByDraftKeyAsync();

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(SapInvoiceSyncService.DraftClosedOutsideMessage, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Draft_key_lookup_failure_skips_the_draft_without_pendency()
    {
        var invoice = await SeedDraftOnlyAsync();
        _serviceLayer.DraftStates[DraftEntry] = SapDraftState.Closed;
        var failing = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        await ServiceWithDraftKey(failing).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(1, failing.Calls);
    }

    [Fact]
    public async Task Draft_key_lookup_failure_on_refresh_says_the_sap_is_unavailable()
    {
        var invoice = await SeedDraftOnlyAsync();
        var failing = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        var e = await Assert.ThrowsAsync<DefaultException>(() => ServiceWithDraftKey(failing).RefreshOneAsync(invoice.Key));

        Assert.Equal(SapInvoiceSyncService.SapUnavailableMessage, e.Message);
    }

    [Fact]
    public void Draft_key_lookup_translates_to_sql_reading_only_the_adoption_columns()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=SBO_TEST;User Id=x;Password=x;TrustServerCertificate=True;").Options);

        var sql = sap.SapInvoices.Where(i => i.DraftKey == DraftEntry && (i.Canceled == null || i.Canceled != "C"))
            .Select(i => new { i.DocEntry, i.DocNum, i.DocTotal, i.Serial, i.SeriesStr }).ToQueryString();

        Assert.Contains("[draftKey]", sql);
        Assert.Contains("[DocTotal]", sql);
        Assert.Contains("[OINV]", sql);
    }

    // ---------- fix round: duplicidade pelo draftKey, rejeição sem chave pela empresa do InvOne ----------

    private const string DuplicateReason =
        "Há mais de uma nota no SAP para o esboço 131416: o Siagro ficou com a NF 000198233; cancele no SAP a(s) outra(s): NF 000198234.";

    private const string DuplicateReasonKeepingTheNewest =
        "Há mais de uma nota no SAP para o esboço 131416: o Siagro ficou com a NF 000198234; cancele no SAP a(s) outra(s): NF 000198233.";

    private async Task AddSecondInvoiceOfTheDraftAsync(decimal total = 100m)
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = InvoiceEntry + 1, DocNum = InvoiceEntry + 1, BPLId = 3, Canceled = "N", Serial = 198234,
            SeriesStr = "1", DraftKey = DraftEntry, DocTotal = total,
        });
        await _sap.SaveChangesAsync();
    }

    [Fact]
    public async Task Adoption_with_two_live_invoices_of_the_draft_marks_the_duplicate_pendency()
    {
        // Base de teste real: notas 310026 e 310027 com o mesmo draftKey 131416.
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        _serviceLayer.InvoiceByReference = SapInvoiceResult();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(DuplicateReason, saved.SapCancelPendingReason);

        // A rodada seguinte (ramo do emitido, limpezas por texto exato) não tira a pendência.
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        Assert.Equal(DuplicateReason, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Duplicate_pendency_wins_over_the_total_mismatch()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync(total: 999m);

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry + 1, saved.SapDocEntry);
        Assert.Equal(DuplicateReasonKeepingTheNewest, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Refresh_of_an_adopted_document_marks_the_duplicate_pendency()
    {
        var invoice = await SeedIssuedAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().RefreshOneAsync(invoice.Key);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(DuplicateReason, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Periodic_round_does_not_look_for_duplicates_of_an_adopted_document()
    {
        var invoice = await SeedIssuedAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Keyless_rejection_chosen_by_the_invone_company_reaches_the_document()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        using var invOne = InvOneWithSharedCompanies();
        invOne.Processes.Add(new InvOneProcess
        {
            BatchId = 7, CompanyId = 93, DocType = 13, DocEntry = InvoiceEntry, KeyNfe = null, StatusId = 12,
        });
        invOne.ProcessHists.Add(new InvOneProcessHist { Id = 70, BatchId = 7, StatusId = 12, Hist = "[O Certificado está vencido!]" });
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal("[O Certificado está vencido!]", saved.NfeStatusReason);
    }

    [Fact]
    public async Task Keyless_rejection_under_the_branch_fallback_is_ignored()
    {
        var invoice = await SeedIssuedAsync();
        await AddSapInvoiceAsync();
        // SettingCompany vazia: regra antiga da filial (CompanyId = BPLId 3); a linha sem chave não prova nada.
        using var invOne = new InvOneDbContext(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseInMemoryDatabase($"invone-{Guid.NewGuid()}").Options);
        invOne.Processes.Add(new InvOneProcess
        {
            BatchId = 8, CompanyId = 3, DocType = 13, DocEntry = InvoiceEntry, KeyNfe = null, StatusId = 5,
        });
        invOne.ProcessHists.Add(new InvOneProcessHist { Id = 80, BatchId = 8, StatusId = 5, Hist = "Rejeição 539" });
        await invOne.SaveChangesAsync();

        await Service(RealInvOne(invOne)).ExecuteAsync(CancellationToken.None);

        Assert.Equal(NfeStatus.Processing, (await ReloadAsync(invoice.Key)).NfeStatus);
    }

    // ---------- rodada final: qual NF ficou, cancelamento da adotada com outra viva, limpeza e prioridade ----------

    private async Task CancelSecondInvoiceOfTheDraftAsync()
    {
        var second = await _sap.SapInvoices.SingleAsync(i => i.DocEntry == InvoiceEntry + 1);
        second.Canceled = "Y";
        await _sap.SaveChangesAsync();
    }

    private async Task SetPendencyAsync(Guid key, string reason)
    {
        var tracked = await _context.SalesInvoices.SingleAsync(x => x.Key == key);
        tracked.SapCancelPending = true;
        tracked.SapCancelPendingReason = reason;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>Documento adotado (nota 310026, NF 198233) com uma linha de total 100,00.</summary>
    private async Task<SalesInvoice> SeedIssuedWithItemAsync()
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS000004",
            InvoiceStatus = InvoiceStatus.Confirmed, SapDraftEntry = DraftEntry, SapDocEntry = InvoiceEntry,
            SapDocNum = InvoiceEntry, TaxDocumentNumber = "000198233", TaxDocumentSeries = "001",
            NfeStatus = NfeStatus.Processing, NfeStatusReason = SapSalesInvoiceIssueService.SentReason,
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 10m,
        });
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return invoice;
    }

    [Fact]
    public async Task Adopted_invoice_cancelled_in_sap_with_another_live_invoice_does_not_cancel_the_document()
    {
        // O usuário cancelou a adotada (a mais nova) achando que era a duplicada: a outra segue viva no SAP.
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddInvoiceByDraftKeyAsync(canceled: "Y");
        await AddSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(
            "A nota adotada (NF 000198233) foi cancelada no SAP, mas existe outra nota viva do mesmo esboço (NF 000198234): confira no SAP qual vale antes de cancelar o documento.",
            saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Guarded_document_is_cancelled_once_the_sibling_is_cancelled_too()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddInvoiceByDraftKeyAsync(canceled: "Y");
        await AddSecondInvoiceOfTheDraftAsync();
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        Assert.True((await ReloadAsync(invoice.Key)).SapCancelPending);

        await CancelSecondInvoiceOfTheDraftAsync();
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Guarded_document_shows_the_real_refusal_once_the_sibling_is_cancelled_and_rounds_do_not_flip()
    {
        // A pendência "existe outra nota viva" ficou velha: a recusa de regra de negócio é que precisa aparecer.
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddBlockingReturnAsync(invoice.Key);
        await AddInvoiceByDraftKeyAsync(canceled: "Y");
        await AddSecondInvoiceOfTheDraftAsync();
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        Assert.StartsWith("A nota adotada (", (await ReloadAsync(invoice.Key)).SapCancelPendingReason);

        await CancelSecondInvoiceOfTheDraftAsync();
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(ReturnRefusal, saved.SapCancelPendingReason);

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        Assert.Equal(ReturnRefusal, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Stale_duplicate_pendency_gives_way_to_the_refusal_when_the_adopted_invoice_is_cancelled()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddBlockingReturnAsync(invoice.Key);
        await AddInvoiceByDraftKeyAsync(canceled: "Y");
        await AddSecondInvoiceOfTheDraftAsync();
        await CancelSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(ReturnRefusal, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Adopted_invoice_cancelled_in_sap_without_a_live_sibling_cancels_the_document()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddInvoiceByDraftKeyAsync(canceled: "Y");

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Sibling_lookup_failure_keeps_the_cancelled_adopted_document_for_the_next_round()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Authorized, chave: AccessKey());
        await AddInvoiceByDraftKeyAsync(canceled: "Y");
        var failing = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        await ServiceWithDraftKey(failing).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
    }

    [Fact]
    public async Task Periodic_round_clears_the_resolved_duplicate_and_runs_the_skipped_total_check()
    {
        var invoice = await SeedIssuedWithItemAsync();
        await AddInvoiceByDraftKeyAsync(total: 112m);
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);
        await CancelSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal($"O total da nota no SAP ({112m:C2}) difere do total do documento ({100m:C2}): confira a nota no SAP.",
            saved.SapCancelPendingReason);
    }

    /// <summary>Rodada 3 (P1): a conferência do total pulada na duplicidade usa a tolerância da quantidade (80.000 kg = R$ 0,09).</summary>
    [Fact]
    public async Task Periodic_round_accepts_the_sap_price_rounding_of_a_large_note_after_the_duplicate()
    {
        var invoice = await SeedIssuedWithItemAsync();
        var item = await _context.SalesInvoicesItems.SingleAsync(i => i.SalesInvoiceKey == invoice.Key);
        item.Quantity = 80_000m;
        item.UnitPrice = 1.98333333m;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await AddInvoiceByDraftKeyAsync(total: 158_666.64m);
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);
        await CancelSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None);

        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Refresh_clears_the_resolved_duplicate_when_the_totals_match()
    {
        var invoice = await SeedIssuedWithItemAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);
        await CancelSecondInvoiceOfTheDraftAsync();

        await ServiceWithDraftKey().RefreshOneAsync(invoice.Key);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Duplicate_still_present_keeps_its_pendency_in_the_periodic_round()
    {
        var invoice = await SeedIssuedWithItemAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(DuplicateReason, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Refresh_replaces_a_cancellation_refusal_with_the_duplicate_and_rounds_do_not_flip()
    {
        var invoice = await SeedIssuedAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, "Existe devolução pendente para este documento.");

        await ServiceWithDraftKey().RefreshOneAsync(invoice.Key);
        Assert.Equal(DuplicateReason, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);

        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        await ServiceWithDraftKey().ExecuteAsync(CancellationToken.None, force: true);
        Assert.Equal(DuplicateReason, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Invone_only_cancellation_does_not_replace_the_duplicate_across_rounds()
    {
        var invoice = await SeedIssuedAsync();
        await AddInvoiceByDraftKeyAsync();
        await AddSecondInvoiceOfTheDraftAsync();
        await SetPendencyAsync(invoice.Key, DuplicateReason);
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, true, null));
        SapInvoiceSyncService WithFiscal() => new(new AppDbContext(TestDb.Options(_dbName)), _sap, fiscal,
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock, _serviceLayer, _requests, null, new SapInvoiceDraftKeyLookup(_sap));

        await WithFiscal().ExecuteAsync(CancellationToken.None, force: true);
        await WithFiscal().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(DuplicateReason, (await ReloadAsync(invoice.Key)).SapCancelPendingReason);
    }

    [Fact]
    public async Task Reference_found_invoice_is_adopted_even_when_the_draft_key_lookup_fails()
    {
        var invoice = await SeedDraftOnlyAsync(withItem: true);
        _serviceLayer.InvoiceByReference = SapInvoiceResult();
        var failing = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        await ServiceWithDraftKey(failing).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
    }
}
