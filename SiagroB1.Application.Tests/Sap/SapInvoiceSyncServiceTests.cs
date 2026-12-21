using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Sincronização do cancelamento da invoice do SAP (GAC-1226): o job roda a cada minuto e o serviço decide
/// pelo intervalo da empresa; cada documento é tratado em escopo de DI próprio (contexto novo, mesma base).
/// </summary>
public class SapInvoiceSyncServiceTests
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly InMemorySapInvoiceSyncLock _lock = new();

    public SapInvoiceSyncServiceTests()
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
        _provider = services.BuildServiceProvider();
        _context = new AppDbContext(TestDb.Options(_dbName));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        // Fuso fixo -03:00 para distinguir horário local de UTC nas asserções.
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    private sealed class FakeDbException() : DbException("SAP fora do ar");

    private sealed class FakeFiscal(
        bool available = false, Exception? failure = null, params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public bool IsAvailable => available;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            if (failure is not null) throw failure;
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).ToDictionary(i => i.DocEntry));
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            if (failure is not null) throw failure;
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<SapFiscalDocumentInfo>)g.ToList()));
        }
    }

    /// <summary>Costura de teste da leitura do SAP: simula o banco fora do ar e registra o tamanho dos lotes.</summary>
    private sealed class SpySapSyncService(
        AppDbContext context, SapErpDbContext sap, ISapFiscalDocumentSource fiscal,
        IServiceScopeFactory scopes, TimeProvider clock, ISapInvoiceSyncLock syncLock, Exception? sapFailure = null)
        : SapInvoiceSyncService(context, sap, fiscal, scopes, clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), syncLock)
    {
        public List<int> ChunkSizes { get; } = [];

        protected override Task<List<SapInvoiceStatus>> ReadSapChunkAsync(int[] docEntries, CancellationToken ct)
        {
            ChunkSizes.Add(docEntries.Length);
            return sapFailure is not null ? throw sapFailure : base.ReadSapChunkAsync(docEntries, ct);
        }
    }

    /// <summary>Falha ao abrir o primeiro escopo: um problema inesperado num documento não pode parar os demais.</summary>
    private sealed class FlakyScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _calls;

        public IServiceScope CreateScope() =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("falha inesperada") : inner.CreateScope();
    }

    private SpySapSyncService Service(
        ISapFiscalDocumentSource? fiscal = null, Exception? sapFailure = null, IServiceScopeFactory? scopes = null,
        ISapInvoiceSyncLock? syncLock = null) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, fiscal ?? new FakeFiscal(),
            scopes ?? _provider.GetRequiredService<IServiceScopeFactory>(), _clock, syncLock ?? _lock, sapFailure);

    /// <summary>Trava que estoura ao ADQUIRIR (ex.: banco da empresa fora do ar).</summary>
    private sealed class ThrowingLock(Exception failure) : ISapInvoiceSyncLock
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(string companyCode, CancellationToken ct = default) =>
            throw failure;
    }

    // ---------- semeadura ----------

    private async Task<SalesInvoice> SeedInvoiceAsync(
        int docEntry, InvoiceStatus status = InvoiceStatus.Confirmed, string? chave = null)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            BranchCode = "3",
            InvoiceNumber = $"DS{docEntry:D6}",
            InvoiceStatus = status,
            SapDocEntry = docEntry,
            SapDocNum = docEntry + 1000,
            ChaveNFe = chave,
        };
        _context.SalesInvoices.Add(invoice);
        await _context.SaveChangesAsync();
        return invoice;
    }

    private async Task AddSapInvoiceAsync(int docEntry, string canceled = "N", int branch = 3)
    {
        _sap.SapInvoices.Add(new SapInvoice { DocEntry = docEntry, DocNum = docEntry + 1000, BPLId = branch, Canceled = canceled });
        await _sap.SaveChangesAsync();
    }

    private async Task SetSettingsAsync(
        bool enabled = true, int interval = 15, DateTime? lastRunAt = null)
    {
        _context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            InvoiceSyncEnabled = enabled, InvoiceSyncIntervalMinutes = interval, InvoiceSyncLastRunAt = lastRunAt,
        });
        await _context.SaveChangesAsync();
    }

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    private async Task<SapIntegrationSettings?> SettingsRowAsync()
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SapIntegrationSettings.AsNoTracking().SingleOrDefaultAsync();
    }

    /// <summary>Uma devolução viva aponta para o documento: o cancelamento recusa ("possui retorno").</summary>
    private async Task<SalesInvoice> AddBlockingReturnAsync(Guid originKey)
    {
        var ret = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "RET000001",
            InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Pending, SalesInvoiceOriginKey = originKey,
        };
        _context.SalesInvoices.Add(ret);
        await _context.SaveChangesAsync();
        return ret;
    }

    /// <summary>A recusa dos dependentes (GAC-1226 §8): o documento sem número de NF é nomeado pelo número dele.</summary>
    private const string ReturnRefusal =
        "A NF DS000001 tem documentos dependentes. Cancele antes: devolução RET000001 (Pendente).";

    // ---------- configurações ----------

    [Fact]
    public async Task Settings_without_a_row_return_the_defaults()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(_dbName));

        var model = await service.GetAsync();

        Assert.True(model.InvoiceSyncEnabled);
        Assert.Equal(15, model.InvoiceSyncIntervalMinutes);
        Assert.Null(model.InvoiceSyncLastRunAt);
        Assert.Null(await SettingsRowAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1441)]
    public async Task Settings_refuse_an_interval_outside_1_to_1440(int interval)
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(_dbName));

        var error = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(
            new SapIntegrationSettingsModel { InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = interval }));

        Assert.Equal("Informe um intervalo entre 1 e 1440 minutos.", error.Message);
        Assert.Null(await SettingsRowAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1440)]
    public async Task Settings_accept_the_interval_limits_and_create_the_row(int interval)
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(_dbName));

        var saved = await service.SaveAsync(
            new SapIntegrationSettingsModel { InvoiceSyncEnabled = false, InvoiceSyncIntervalMinutes = interval });

        Assert.False(saved.InvoiceSyncEnabled);
        Assert.Equal(interval, saved.InvoiceSyncIntervalMinutes);
        var row = await SettingsRowAsync();
        Assert.False(row!.InvoiceSyncEnabled);
        Assert.Equal(interval, row.InvoiceSyncIntervalMinutes);
    }

    [Fact]
    public async Task Settings_never_accept_the_last_run_from_the_client()
    {
        var lastRun = new DateTime(2026, 11, 16, 11, 0, 0);
        await SetSettingsAsync(lastRunAt: lastRun);
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(_dbName));

        var saved = await service.SaveAsync(new SapIntegrationSettingsModel
        {
            InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 30, InvoiceSyncLastRunAt = new DateTime(2000, 1, 1),
        });

        Assert.Equal(lastRun, saved.InvoiceSyncLastRunAt);
        Assert.Equal(lastRun, (await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    // ---------- intervalo ----------

    [Fact]
    public async Task Disabled_sync_does_nothing()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await SetSettingsAsync(enabled: false);

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Sync_before_the_interval_elapsed_does_nothing()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        var lastRun = _clock.GetLocalNow().DateTime.AddMinutes(-5);
        await SetSettingsAsync(interval: 15, lastRunAt: lastRun);

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal(lastRun, (await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Sync_after_the_interval_runs_and_stamps_the_last_run()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await SetSettingsAsync(interval: 15, lastRunAt: _clock.GetLocalNow().DateTime.AddMinutes(-15));

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal(_clock.GetLocalNow().DateTime, (await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Force_runs_even_when_disabled_and_inside_the_interval()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await SetSettingsAsync(enabled: false, interval: 60, lastRunAt: _clock.GetLocalNow().DateTime.AddMinutes(-1));

        await Service().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal(_clock.GetLocalNow().DateTime, (await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Without_a_settings_row_it_runs_with_the_defaults_and_creates_the_row()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        var row = await SettingsRowAsync();
        Assert.True(row!.InvoiceSyncEnabled);
        Assert.Equal(15, row.InvoiceSyncIntervalMinutes);
        Assert.Equal(_clock.GetLocalNow().DateTime, row.InvoiceSyncLastRunAt);
    }

    // ---------- cancelamento ----------

    [Fact]
    public async Task Invoice_canceled_in_oinv_cancels_the_confirmed_document()
    {
        var invoice = await SeedInvoiceAsync(1, chave: new string('1', 44));
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal("sap-sync", saved.CanceledBy);
        Assert.False(saved.SapCancelPending);
    }

    [Fact]
    public async Task Invoice_cancelled_only_in_the_addon_cancels_the_document()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "N");
        var fiscal = new FakeFiscal(true, null, new SapFiscalDocumentInfo(1, null, true, true, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task The_nf_is_free_after_the_sync_cancels_the_document()
    {
        var key = new string('7', 44);
        var cancelled = await SeedInvoiceAsync(1, chave: key);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(cancelled.Key)).InvoiceStatus);
        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SalesInvoiceTaxDocumentDuplicateGuard>()
            .EnsureUniqueAsync("3", null, null, key, Guid.NewGuid());
    }

    [Fact]
    public async Task Active_invoices_and_invoices_missing_from_sap_are_left_alone()
    {
        var active = await SeedInvoiceAsync(1);
        var missing = await SeedInvoiceAsync(2);
        await AddSapInvoiceAsync(1, canceled: "N");

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(active.Key)).InvoiceStatus);
        var untouched = await ReloadAsync(missing.Key);
        Assert.Equal(InvoiceStatus.Confirmed, untouched.InvoiceStatus);
        Assert.False(untouched.SapCancelPending);
    }

    [Fact]
    public async Task Documents_that_are_not_pending_or_confirmed_are_not_read()
    {
        await SeedInvoiceAsync(1, InvoiceStatus.Cancelled);
        await SeedInvoiceAsync(2, InvoiceStatus.Returned);
        await AddSapInvoiceAsync(1, canceled: "Y");
        var service = Service();

        await service.ExecuteAsync(CancellationToken.None);

        Assert.Empty(service.ChunkSizes);
    }

    [Fact]
    public async Task A_guard_refusal_flags_the_document_and_keeps_it_intact()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddBlockingReturnAsync(invoice.Key);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(ReturnRefusal, saved.SapCancelPendingReason);
        Assert.Equal(_clock.GetLocalNow().DateTime, saved.SapCancelDetectedAt);
        Assert.Null(saved.CanceledAt);
    }

    [Fact]
    public async Task A_repeated_refusal_keeps_the_first_detection_time()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddBlockingReturnAsync(invoice.Key);
        await AddSapInvoiceAsync(1, canceled: "Y");
        var first = _clock.GetLocalNow().DateTime;

        await Service().ExecuteAsync(CancellationToken.None, force: true);
        _clock.Now = _clock.Now.AddHours(1);
        await Service().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(first, saved.SapCancelDetectedAt);
    }

    [Fact]
    public async Task The_reason_is_cut_at_500_characters()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        var longMessage = new string('x', 800);

        // Recusa com mensagem longa: a devolução viva barra e o texto vem de um Service customizado.
        var scopes = new RefusingScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), longMessage);
        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(500, saved.SapCancelPendingReason!.Length);
    }

    // ---------- concorrência: manual x agendado ----------

    [Fact]
    public async Task A_scheduled_run_skips_silently_while_another_run_of_the_company_holds_the_lock()
    {
        await SetSettingsAsync(lastRunAt: null);
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await using (await _lock.TryAcquireAsync("0001"))
            await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await _context.SapIntegrationSettings.AsNoTracking().SingleAsync()).InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Run_now_refuses_while_another_run_of_the_company_holds_the_lock()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await using (await _lock.TryAcquireAsync("0001"))
        {
            var e = await Assert.ThrowsAsync<DefaultException>(() => Service().ExecuteAsync(CancellationToken.None, force: true));
            Assert.Equal("Já existe uma sincronização em andamento. Tente novamente em instantes.", e.Message);
        }

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task The_lock_is_released_at_the_end_of_the_run()
    {
        await Service().ExecuteAsync(CancellationToken.None, force: true);

        await using var again = await _lock.TryAcquireAsync("0001");
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_refusal_does_not_flag_a_document_cancelled_meanwhile_by_another_run()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");

        // A outra execução cancela o documento e a nossa tentativa é recusada logo depois.
        var scopes = new RefusingScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), ReturnRefusal,
            beforeRefusal: () =>
            {
                using var other = new AppDbContext(TestDb.Options(_dbName));
                other.SalesInvoices.Single(x => x.Key == invoice.Key).InvoiceStatus = InvoiceStatus.Cancelled;
                other.SaveChanges();
            });
        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
    }

    /// <summary>Faz o cancelamento do documento recusar com uma mensagem longa, sem depender de uma regra real.</summary>
    private sealed class RefusingScopeFactory(IServiceScopeFactory inner, string message, Action? beforeRefusal = null)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new RefusingScope(inner.CreateScope(), message, beforeRefusal);

        private sealed class RefusingScope(IServiceScope scope, string message, Action? beforeRefusal) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new RefusingProvider(scope.ServiceProvider, message, beforeRefusal);
            public void Dispose() => scope.Dispose();
        }

        private sealed class RefusingProvider(IServiceProvider inner, string message, Action? beforeRefusal) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (serviceType != typeof(SalesInvoicesCancelService))
                    return inner.GetService(serviceType);

                beforeRefusal?.Invoke();
                throw new DefaultException(message);
            }
        }
    }

    [Fact]
    public async Task The_next_run_cancels_the_document_once_the_guard_is_gone_and_clears_the_flag()
    {
        var invoice = await SeedInvoiceAsync(1);
        var blocking = await AddBlockingReturnAsync(invoice.Key);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await Service().ExecuteAsync(CancellationToken.None, force: true);
        Assert.True((await ReloadAsync(invoice.Key)).SapCancelPending);

        var ret = await _context.SalesInvoices.SingleAsync(x => x.Key == blocking.Key);
        ret.InvoiceStatus = InvoiceStatus.Cancelled;
        await _context.SaveChangesAsync();

        await Service().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapCancelDetectedAt);
    }

    [Fact]
    public async Task A_manual_cancel_clears_the_pending_flag()
    {
        var invoice = await SeedInvoiceAsync(1);
        var stored = await _context.SalesInvoices.SingleAsync(x => x.Key == invoice.Key);
        stored.SapCancelPending = true;
        stored.SapCancelPendingReason = "Documento de saída possui retorno.";
        stored.SapCancelDetectedAt = new DateTime(2026, 11, 16, 9, 0, 0);
        await _context.SaveChangesAsync();

        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>().ExecuteAsync(invoice.Key, "tester");

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapCancelDetectedAt);
    }

    [Fact]
    public async Task A_pending_linked_document_is_deleted_and_the_nf_is_freed()
    {
        var key = new string('5', 44);
        var invoice = await SeedInvoiceAsync(1, InvoiceStatus.Pending, chave: key);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        Assert.False(await fresh.SalesInvoices.AnyAsync(x => x.Key == invoice.Key));
    }

    [Fact]
    public async Task Sap_cancellation_voids_the_divergence_and_reopens_the_load()
    {
        var scenario = await SalesInvoiceDivergenceTestSeed.SeedAsync(_context, sapDocEntry: 1);
        await AddSapInvoiceAsync(1, canceled: "Y");

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        var divergence = await fresh.SalesInvoiceDivergences.AsNoTracking().SingleAsync();
        Assert.Equal(SalesInvoiceDivergenceStatus.Voided, divergence.Status);
        Assert.Equal(SalesInvoiceDivergenceRules.CancelledReason, divergence.VoidReason);
        Assert.Equal("sap-sync", divergence.VoidedBy);
        var load = await fresh.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == scenario.LoadKey);
        Assert.Equal(0m, load.InvoiceDivergenceQuantity);
        Assert.Equal(30_000m, load.AvailableQuantity);
        Assert.Equal(ShipmentLoadStatus.Open, load.Status);
    }

    [Fact]
    public async Task An_unexpected_failure_on_one_document_does_not_stop_the_next()
    {
        var first = await SeedInvoiceAsync(1);
        var second = await SeedInvoiceAsync(2);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await AddSapInvoiceAsync(2, canceled: "Y");
        var scopes = new FlakyScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>());

        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(first.Key)).InvoiceStatus);
        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(second.Key)).InvoiceStatus);
        Assert.NotNull((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Invoices_are_read_from_sap_in_chunks_of_at_most_1000()
    {
        for (var i = 1; i <= 1001; i++)
            _context.SalesInvoices.Add(new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = $"DS{i:D6}",
                InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = i,
            });
        await _context.SaveChangesAsync();
        var service = Service();

        await service.ExecuteAsync(CancellationToken.None);

        Assert.Equal([1000, 1], service.ChunkSizes.OrderByDescending(x => x));
    }

    // ---------- chave ----------

    [Fact]
    public async Task A_linked_document_without_key_gets_the_addon_access_key()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1);
        var accessKey = new string('3', 44);
        var fiscal = new FakeFiscal(true, null, new SapFiscalDocumentInfo(1, accessKey, true, false, "135"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(accessKey, saved.ChaveNFe);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    [Fact]
    public async Task A_duplicate_access_key_is_skipped_without_failing_the_run()
    {
        var accessKey = new string('3', 44);
        await SeedInvoiceAsync(1, chave: accessKey);
        var other = await SeedInvoiceAsync(2);
        await AddSapInvoiceAsync(1);
        await AddSapInvoiceAsync(2);
        var fiscal = new FakeFiscal(true, null, new SapFiscalDocumentInfo(2, accessKey, true, false, "135"));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        Assert.Null((await ReloadAsync(other.Key)).ChaveNFe);
        Assert.NotNull((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task A_document_that_already_has_a_key_keeps_it()
    {
        var current = new string('1', 44);
        var invoice = await SeedInvoiceAsync(1, chave: current);
        await AddSapInvoiceAsync(1);
        var fiscal = new FakeFiscal(true, null, new SapFiscalDocumentInfo(1, new string('2', 44), true, false, null));

        await Service(fiscal).ExecuteAsync(CancellationToken.None);

        Assert.Equal(current, (await ReloadAsync(invoice.Key)).ChaveNFe);
    }

    // ---------- SAP fora do ar ----------

    [Fact]
    public async Task Sap_down_does_not_throw_and_does_not_stamp_the_last_run()
    {
        var invoice = await SeedInvoiceAsync(1);
        await SetSettingsAsync();

        await Service(sapFailure: new FakeDbException()).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task A_sap_timeout_does_not_throw_either()
    {
        await SeedInvoiceAsync(1);

        await Service(sapFailure: new TimeoutException()).ExecuteAsync(CancellationToken.None);

        Assert.Null(await SettingsRowAsync());
    }

    [Fact]
    public async Task Addon_down_does_not_throw_and_does_not_stamp_the_last_run()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "N");
        await SetSettingsAsync();

        await Service(new FakeFiscal(true, new FakeDbException())).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    // ---------- falha ao adquirir a trava (revisão final, item 8) ----------

    [Fact]
    public async Task Scheduled_run_skips_without_stamping_when_the_lock_cannot_be_acquired()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await SetSettingsAsync();

        await Service(syncLock: new ThrowingLock(new FakeDbException())).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.Null((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Run_now_returns_a_business_message_when_the_lock_cannot_be_acquired()
    {
        await SetSettingsAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(syncLock: new ThrowingLock(new TimeoutException())).ExecuteAsync(CancellationToken.None, force: true));

        Assert.Equal(SapInvoiceSyncService.LockUnavailableMessage, error.Message);
        Assert.Equal("Não foi possível iniciar a sincronização. Tente novamente em instantes.", error.Message);
        Assert.Null((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Cancellation_while_acquiring_the_lock_is_not_swallowed()
    {
        await SetSettingsAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service(syncLock: new ThrowingLock(new OperationCanceledException())).ExecuteAsync(CancellationToken.None));
    }

    // ---------- filial da invoice (revisão final, item 13) ----------

    [Fact]
    public async Task Sap_invoice_of_another_branch_never_cancels_the_document()
    {
        var invoice = await SeedInvoiceAsync(1);
        await AddSapInvoiceAsync(1, canceled: "Y", branch: 7);
        await SetSettingsAsync();

        await Service().ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(invoice.Key)).InvoiceStatus);
        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    // ---------- cobertura fiscal: varredura no fim da rodada (GAC-1226, Review Focus 1) ----------

    /// <summary>Cobertura ligada e um documento já cancelado com vínculo ainda vigente (gravado sem a sincronização).</summary>
    private async Task<Guid> SeedDeadDocumentWithLiveLinkAsync()
    {
        _context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15,
            FiscalCoverageEnabled = true, FiscalCoverageStartDate = new DateTime(2026, 11, 1),
        });
        var itemKey = Guid.NewGuid();
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS900001",
            InvoiceStatus = InvoiceStatus.Cancelled, InvoiceDate = new DateTime(2026, 11, 10), TaxDocumentKind = TaxDocumentKind.Nfe,
        };
        invoice.AddItem(new SalesInvoiceItem { Key = itemKey, ItemCode = "100001", UnitOfMeasureCode = "KG", Quantity = 1_000m, UnitPrice = 2m });
        _context.SalesInvoices.Add(invoice);
        var linkKey = Guid.NewGuid();
        _context.FiscalCoverageLinks.Add(new FiscalCoverageLink
        {
            Key = linkKey, SalesInvoiceItemKey = itemKey, DeliveryItemKey = itemKey, SalesContractKey = Guid.NewGuid(),
            Quantity = 1_000m, Amount = 2_000m, Kind = FiscalCoverageKind.Invoice, Origin = FiscalCoverageOrigin.System,
            Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = "Sistema",
        });
        await _context.SaveChangesAsync();
        return linkKey;
    }

    private async Task<FiscalCoverageLink> LinkAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == key);
    }

    [Fact]
    public async Task Round_sweeps_fiscal_coverage_even_after_a_document_failure()
    {
        var linkKey = await SeedDeadDocumentWithLiveLinkAsync();
        await SeedInvoiceAsync(1);
        var second = await SeedInvoiceAsync(2);
        await AddSapInvoiceAsync(1, canceled: "Y");
        await AddSapInvoiceAsync(2, canceled: "Y");
        var scopes = new FlakyScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>());

        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(second.Key)).InvoiceStatus);
        var link = await LinkAsync(linkKey);
        Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada"), (link.Status, link.ReversalReason));
        Assert.NotNull((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    [Fact]
    public async Task Sweep_failure_does_not_break_the_round()
    {
        var linkKey = await SeedDeadDocumentWithLiveLinkAsync();
        var scopes = new BrokenScopeFactory();
        // Rodada de referência com a cobertura desligada: quantos escopos ela pede sem a varredura.
        await SetCoverageAsync(enabled: false);
        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None, force: true);
        var withoutSweep = scopes.Calls;
        var firstStamp = (await SettingsRowAsync())!.InvoiceSyncLastRunAt;
        await SetCoverageAsync(enabled: true);
        _clock.Now = _clock.Now.AddMinutes(30);

        await Service(scopes: scopes).ExecuteAsync(CancellationToken.None, force: true);

        // Os escopos a mais são os do valor da nota do SAP (conferência real de 21/12/2026), da varredura e da
        // recuperação dos vínculos (GAC-1226 B1), que falharam; a rodada terminou e carimbou a hora nova.
        Assert.Equal(withoutSweep + 3, scopes.Calls - withoutSweep);
        Assert.Equal(FiscalCoverageStatus.Active, (await LinkAsync(linkKey)).Status);
        Assert.NotEqual(firstStamp, (await SettingsRowAsync())!.InvoiceSyncLastRunAt);
        Assert.NotNull((await SettingsRowAsync())!.InvoiceSyncLastRunAt);
    }

    private async Task SetCoverageAsync(bool enabled)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        (await fresh.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = enabled;
        await fresh.SaveChangesAsync();
    }

    /// <summary>Todo escopo falha: sem documento na rodada, o único pedido é o da varredura.</summary>
    private sealed class BrokenScopeFactory : IServiceScopeFactory
    {
        public int Calls { get; private set; }

        public IServiceScope CreateScope()
        {
            Calls++;
            throw new InvalidOperationException("falha inesperada");
        }
    }
}
