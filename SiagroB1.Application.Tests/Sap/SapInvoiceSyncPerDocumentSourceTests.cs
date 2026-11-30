using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 (API do TaxPlus): com a fonte fiscal "por nota" cada nota custa uma chamada HTTP, e a rodada só pergunta
/// pelas notas que podem mudar — aguardando retorno e autorizadas há no máximo
/// <see cref="SapInvoiceSyncService.PerDocumentAuthorizedWindowDays"/> dias. O OINV continua lido para todas.
/// </summary>
public class SapInvoiceSyncPerDocumentSourceTests
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    // 30/11/2026 09:00 no fuso local de teste (-03:00).
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly InMemorySapInvoiceSyncLock _lock = new();

    public SapInvoiceSyncPerDocumentSourceTests()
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
        services.AddSingleton<TimeProvider>(_clock);
        _provider = services.BuildServiceProvider();
        _context = new AppDbContext(TestDb.Options(_dbName));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    private DateTime LocalNow => _clock.GetLocalNow().DateTime;

    /// <summary>Fonte de mentira que registra cada DocEntry perguntado (linha única ou todas as linhas).</summary>
    private sealed class CountingFiscal(bool perDocument, params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public List<int> Asked { get; } = [];

        public bool IsAvailable => true;

        public bool QueriesPerDocument => perDocument;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            Asked.AddRange(wanted);
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry).ToDictionary(g => g.Key, g => g.First()));
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            Asked.AddRange(wanted);
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<SapFiscalDocumentInfo>)g.ToList()));
        }
    }

    private SapInvoiceSyncService Service(ISapFiscalDocumentSource fiscal) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, fiscal,
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock);

    /// <summary>Chave de acesso da NF <paramref name="number"/> série 1.</summary>
    private static string AccessKey(int number) =>
        "35" + "2611" + "12345678000199" + "55" + "001" + number.ToString("D9") + "1" + "12345678" + "9";

    // ---------- semeadura ----------

    /// <summary>Documento emitido pelo Siagro (com esboço) e nota <paramref name="docEntry"/> no SAP, NF = DocEntry.</summary>
    private async Task<SalesInvoice> SeedIssuedAsync(int docEntry, NfeStatus nfeStatus, DateTime? authorizedAt,
        string canceled = "N", string? pendingReason = null)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            BranchCode = "3",
            InvoiceNumber = $"DS{docEntry:D6}",
            InvoiceStatus = InvoiceStatus.Confirmed,
            SapDraftEntry = docEntry + 500_000,
            SapDocEntry = docEntry,
            SapDocNum = docEntry,
            TaxDocumentNumber = docEntry.ToString("D9"),
            TaxDocumentSeries = "001",
            NfeStatus = nfeStatus,
            NfeAuthorizedAt = authorizedAt,
            ChaveNFe = nfeStatus == NfeStatus.Authorized ? AccessKey(docEntry) : null,
            SapCancelPending = pendingReason is not null,
            SapCancelPendingReason = pendingReason,
        };
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        await AddSapInvoiceAsync(docEntry, canceled);
        return invoice;
    }

    /// <summary>Vínculo manual antigo (sem esboço), com a data do documento.</summary>
    private async Task<SalesInvoice> SeedManualAsync(int docEntry, DateTime invoiceDate, string? chave)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            BranchCode = "3",
            InvoiceNumber = $"DS{docEntry:D6}",
            InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceDate = invoiceDate,
            SapDocEntry = docEntry,
            SapDocNum = docEntry,
            ChaveNFe = chave,
        };
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        await AddSapInvoiceAsync(docEntry);
        return invoice;
    }

    private async Task AddSapInvoiceAsync(int docEntry, string canceled = "N")
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, BPLId = 3, Canceled = canceled, Serial = docEntry, SeriesStr = "1",
        });
        await _sap.SaveChangesAsync();
    }

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    // ---------- janela das autorizadas ----------

    [Fact]
    public void Window_is_seven_days() => Assert.Equal(7, SapInvoiceSyncService.PerDocumentAuthorizedWindowDays);

    [Fact]
    public async Task Authorized_eight_days_ago_is_not_queried_six_days_ago_is()
    {
        await SeedIssuedAsync(1001, NfeStatus.Authorized, LocalNow.AddDays(-8));
        await SeedIssuedAsync(1002, NfeStatus.Authorized, LocalNow.AddDays(-6));
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1002], fiscal.Asked);
    }

    [Fact]
    public async Task Authorized_without_authorization_date_counts_as_outside_the_window()
    {
        await SeedIssuedAsync(1003, NfeStatus.Authorized, null);
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(fiscal.Asked);
    }

    [Fact]
    public async Task Authorized_outside_the_window_is_still_cancelled_when_cancelled_in_sap()
    {
        var invoice = await SeedIssuedAsync(1004, NfeStatus.Authorized, LocalNow.AddDays(-8), canceled: "Y");
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(fiscal.Asked);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
    }

    [Fact]
    public async Task Awaiting_authorization_is_always_queried()
    {
        var invoice = await SeedIssuedAsync(1005, NfeStatus.Processing, null);
        var fiscal = new CountingFiscal(perDocument: true,
            new SapFiscalDocumentInfo(1005, AccessKey(1005), true, false, "135260000000001"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1005], fiscal.Asked);
        Assert.Equal(NfeStatus.Authorized, (await ReloadAsync(invoice.Key)).NfeStatus);
    }

    [Fact]
    public async Task Rejected_is_queried_regardless_of_age()
    {
        await SeedIssuedAsync(1006, NfeStatus.Rejected, null);
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1006], fiscal.Asked);
    }

    [Fact]
    public async Task Authorized_not_queried_keeps_its_status_and_pendency()
    {
        // Não perguntar não é "a fonte deixou de indicar cancelada": a pendência do InvOne fica.
        var invoice = await SeedIssuedAsync(1007, NfeStatus.Authorized, LocalNow.AddDays(-30),
            pendingReason: SapInvoiceSyncService.InvOneOnlyCancelledMessage);
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(fiscal.Asked);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapInvoiceSyncService.InvOneOnlyCancelledMessage, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task I4_queried_without_an_answer_keeps_the_pendency()
    {
        // Perguntada não é respondida: 503/timeout/entidade não resolvida deixa a nota fora da resposta, e a falta de
        // resposta não é "o add-on deixou de indicar cancelada".
        var invoice = await SeedIssuedAsync(1020, NfeStatus.Authorized, LocalNow.AddDays(-1),
            pendingReason: SapInvoiceSyncService.InvOneOnlyCancelledMessage);
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1020], fiscal.Asked);
        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapInvoiceSyncService.InvOneOnlyCancelledMessage, saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task I4_answered_and_not_cancelled_clears_the_pendency()
    {
        var invoice = await SeedIssuedAsync(1021, NfeStatus.Authorized, LocalNow.AddDays(-1),
            pendingReason: SapInvoiceSyncService.InvOneOnlyCancelledMessage);
        var fiscal = new CountingFiscal(perDocument: true,
            new SapFiscalDocumentInfo(1021, AccessKey(1021), true, false, "135260000000001"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task M7_pendency_with_the_old_invone_text_is_still_cleared()
    {
        // Documentos antigos guardam o texto anterior ("O InvOne indica..."): a limpeza continua reconhecendo-o.
        var invoice = await SeedIssuedAsync(1022, NfeStatus.Authorized, LocalNow.AddDays(-1),
            pendingReason: "O InvOne indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.");
        var fiscal = new CountingFiscal(perDocument: true,
            new SapFiscalDocumentInfo(1022, AccessKey(1022), true, false, "135260000000001"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Batch_source_still_receives_every_invoice()
    {
        await SeedIssuedAsync(1008, NfeStatus.Authorized, LocalNow.AddDays(-8));
        await SeedIssuedAsync(1009, NfeStatus.Authorized, null);
        await SeedManualAsync(1010, LocalNow.AddDays(-90).Date, AccessKey(1010));
        var fiscal = new CountingFiscal(perDocument: false);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1008, 1009, 1010], fiscal.Asked.Order());
    }

    // ---------- vínculo manual antigo ----------

    [Fact]
    public async Task Manual_link_follows_the_window_by_document_date()
    {
        await SeedManualAsync(1011, LocalNow.AddDays(-8).Date, AccessKey(1011));
        await SeedManualAsync(1012, LocalNow.AddDays(-6).Date, AccessKey(1012));
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1012], fiscal.Asked);
    }

    [Fact]
    public async Task Manual_link_without_access_key_is_always_queried()
    {
        var invoice = await SeedManualAsync(1013, LocalNow.AddDays(-90).Date, chave: null);
        var fiscal = new CountingFiscal(perDocument: true,
            new SapFiscalDocumentInfo(1013, AccessKey(1013), true, false, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([1013], fiscal.Asked);
        Assert.Equal(AccessKey(1013), (await ReloadAsync(invoice.Key)).ChaveNFe);
    }

    // ---------- "Atualizar situação" ----------

    [Fact]
    public async Task Refresh_queries_an_invoice_authorized_long_ago()
    {
        var invoice = await SeedIssuedAsync(1014, NfeStatus.Authorized, LocalNow.AddDays(-30));
        var fiscal = new CountingFiscal(perDocument: true);

        await Service(fiscal).RefreshOneAsync(invoice.Key);

        Assert.Equal([1014], fiscal.Asked);
    }
}
