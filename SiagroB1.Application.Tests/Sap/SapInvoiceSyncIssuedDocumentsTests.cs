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

    private sealed class FakeFiscal(params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public bool IsAvailable => true;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).ToDictionary(i => i.DocEntry));
        }
    }

    private SapInvoiceSyncService Service(ISapFiscalDocumentSource? fiscal = null, bool withServiceLayer = true) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, fiscal ?? new FakeFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock,
            withServiceLayer ? _serviceLayer : null, withServiceLayer ? _requests : null);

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

    /// <summary>Documento Confirmado com esboço ainda não efetivado, e o pedido que criou o esboço.</summary>
    private async Task<SalesInvoice> SeedDraftOnlyAsync()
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
    }

    [Fact]
    public async Task Cancelled_in_invone_with_this_invoice_key_cancels_the_document()
    {
        var invoice = await SeedIssuedAsync(NfeStatus.Processing);
        await AddSapInvoiceAsync(canceled: "N");
        var fiscal = new FakeFiscal(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey(), false, true, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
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
        Assert.Equal("Documento de saída possui retorno.", saved.SapCancelPendingReason);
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
}
