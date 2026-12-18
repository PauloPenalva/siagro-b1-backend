using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OData.Edm;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 §8 e §5.3 ("Nota cancelada no SAP, mas o Siagro recusa"): a sincronização com a cobertura ligada. A nota
/// cancelada no SAP estorna os vínculos pelos dois desfechos — documento cancelado (a carga reabre) ou recusa de regra de
/// negócio (a pendência de hoje mais <c>SapNoteCancelledAt</c>) — e a carga recebe o aviso em <c>FiscalAlert</c> na mesma
/// gravação. Enquanto o documento da nota morta estiver vivo, a carga não emite outra NF. SAP e add-on fiscal de mentira.
/// </summary>
public class SapInvoiceSyncCoverageTests
{
    private const int DraftEntry = 131416;
    private const int InvoiceEntry = 310026;
    private const int CreditMemoDraftEntry = 131417;
    private const int CreditMemoEntry = 52001;
    private const string Number = "198300";
    private const string AccessKey = "35" + "2612" + "12345678000199" + "55" + "001" + "000198300" + "1" + "00000001" + "5";
    private const string TaxId = "12345678000199";

    private const string Reopened =
        "A NF 198300 foi cancelada no SAP. Os vínculos foram estornados e a carga foi reaberta.";
    private const string SettledRefusal =
        "O documento 000000001 possui baixa financeira (título FN000001). Cancelamento não permitido.";
    private const string PendingAlert =
        "A NF 198300 foi cancelada no SAP. Os vínculos foram estornados, mas o documento 000000001 ainda não pôde ser " +
        "cancelado: " + SettledRefusal;
    private const string BillingRefusal =
        "A NF 198300 foi cancelada no SAP, mas o documento 000000001 ainda não pôde ser cancelado: O documento 000000001 " +
        "possui baixa financeira (título FN000001). Cancelamento não permitido. Resolva antes de emitir outra.";

    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private FiscalCoverageSeed _seed = null!;
    private ServiceProvider _provider = null!;

    /// <summary>Add-on de mentira: as linhas do DocEntry, todas (documento emitido) ou a primeira (vínculo antigo).</summary>
    private sealed class FakeFiscal(params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public bool IsAvailable => true;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(infos
                .Where(i => invoices.Any(r => r.DocEntry == i.DocEntry)).GroupBy(i => i.DocEntry)
                .ToDictionary(g => g.Key, g => g.First()));

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(infos
                .Where(i => invoices.Any(r => r.DocEntry == i.DocEntry)).GroupBy(i => i.DocEntry)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<SapFiscalDocumentInfo>)g.ToList()));
    }

    /// <param name="scopeInterceptor">Interceptor a mais nos contextos dos escopos (antes do da cobertura).</param>
    private async Task StartAsync(bool coverageEnabled = true, Action<IServiceCollection>? extra = null,
        IInterceptor? scopeInterceptor = null)
    {
        _seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var services = new ServiceCollection();
        services.AddLogging();
        // Cada escopo com o próprio contexto, com o interceptor da cobertura, como no container.
        services.AddScoped(_ => scopeInterceptor is null
            ? _seed.NewDb().Context
            : new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(_seed.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .AddInterceptors(scopeInterceptor, new FiscalCoverageSyncInterceptor(false))
                .Options));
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
        services.AddSingleton<NfeNumberReservationService>(new FakeNfeNumberReservationService());
        extra?.Invoke(services);
        _provider = services.BuildServiceProvider();

        var db = _seed.NewDb();
        db.Context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = TaxId });
        await db.SaveChangesAsync();
    }

    private Task RoundAsync(params SapFiscalDocumentInfo[] infos) =>
        new SapInvoiceSyncService(_seed.NewDb().Context, _sap, new FakeFiscal(infos),
                _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
                new FakeCompanyContext(), new InMemorySapInvoiceSyncLock())
            .ExecuteAsync(CancellationToken.None, force: true);

    private DateTime Now => _clock.GetLocalNow().DateTime;

    // ---------- semeadura ----------

    /// <summary>Documento emitido pelo Siagro (esboço efetivado na nota 310026), NF-e 198300 autorizada: vínculo Active.</summary>
    private Task<SalesInvoice> IssuedAsync(bool legacy = false, DateTime? invoiceDate = null) =>
        _seed.InvoiceAsync(1_000m, _seed.Contract45, legacy ? NfeStatus.None : NfeStatus.Authorized, (i, _) =>
        {
            i.InvoiceDate = invoiceDate ?? i.InvoiceDate;
            i.BranchCode = "3";
            i.SapDraftEntry = legacy ? null : DraftEntry;
            i.SapDocEntry = InvoiceEntry;
            i.SapDocNum = InvoiceEntry;
            i.TaxDocumentNumber = Number;
            i.TaxDocumentSeries = "001";
            i.ChaveNFe = AccessKey;
            i.NfeAuthorizedAt = legacy ? null : Now.AddHours(-2);
            // O vínculo antigo não tem situação de NF-e: a chave conferida ativa o vínculo.
            i.FiscalKeyVerifiedAt = legacy ? Now.AddHours(-2) : null;
        });

    private async Task SapInvoiceAsync(string canceled)
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = InvoiceEntry, DocNum = InvoiceEntry, CardCode = FiscalCoverageSeed.Customer, BPLId = 3,
            Canceled = canceled, Serial = 198300, SeriesStr = "1",
        });
        await _sap.SaveChangesAsync();
    }

    /// <summary>Título com baixa: a recusa de regra de negócio do cancelamento.</summary>
    private async Task SettleAsync(Guid invoiceKey, decimal settled = 100m)
    {
        var db = _seed.NewDb();
        var title = await db.Context.FinancialDocuments.FirstOrDefaultAsync(f => f.SalesInvoiceKey == invoiceKey);
        if (title is null)
        {
            title = new FinancialDocument
            {
                Key = Guid.NewGuid(), Code = "FN000001", CardCode = FiscalCoverageSeed.Customer,
                Direction = FinancialDirection.Receivable, DueDate = new DateTime(2027, 1, 10), NetAmount = 2_000m,
                Currency = CurrencyType.Brl, SalesInvoiceKey = invoiceKey,
            };
            db.Context.FinancialDocuments.Add(title);
        }

        title.SettledAmount = settled;
        title.Status = settled == 0m ? FinancialDocumentStatus.Open : FinancialDocumentStatus.PartiallySettled;
        await db.SaveChangesAsync();
    }

    private async Task<SalesInvoice> InvoiceAsync(Guid key)
    {
        await using var c = new AppDbContext(TestDb.Options(_seed.DatabaseName));
        return await c.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    private async Task<ShipmentLoad> LoadAsync()
    {
        await using var c = new AppDbContext(TestDb.Options(_seed.DatabaseName));
        return await c.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == _seed.Load.Key);
    }

    private async Task<List<FiscalCoverageLink>> LinksOfAsync(Guid invoiceKey)
    {
        await using var c = new AppDbContext(TestDb.Options(_seed.DatabaseName));
        return await c.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.SalesInvoiceItem!.SalesInvoiceKey == invoiceKey).ToListAsync();
    }

    private Task<bool> BillAsync(string erp = "SAPB1") =>
        new ShipmentLoadsBillingGuardService(_seed.NewDb().Context, TestConfiguration.Erp(erp))
            .EnsureCanBillAsync(_seed.Load.Key, 1m, FiscalCoverageSeed.Carrier);

    private async Task ChangeLoadAsync(Action<ShipmentLoad> change)
    {
        var db = _seed.NewDb();
        change(await db.Context.ShipmentLoads.SingleAsync(l => l.Key == _seed.Load.Key));
        await db.SaveChangesAsync();
    }

    private async Task ChangeInvoiceAsync(Guid key, Action<SalesInvoice> change)
    {
        var db = _seed.NewDb();
        change(await db.Context.SalesInvoices.SingleAsync(i => i.Key == key));
        await db.SaveChangesAsync();
    }

    private ShipmentLoadsDismissFiscalAlertService Dismiss(UnitOfWork db) =>
        new(db, new ShipmentLoadsChangeLogService(db.Context));

    // ---------- desfecho 1: o documento é cancelado ----------

    [Fact]
    public async Task Note_cancelled_in_sap_reverses_links_and_reopens_the_load()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SapInvoiceAsync("Y");
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await LinksOfAsync(invoice.Key)).Status);

        await RoundAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        var link = Assert.Single(await LinksOfAsync(invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal("NF cancelada", link.ReversalReason);
        var load = await LoadAsync();
        Assert.Equal(Reopened, load.FiscalAlert);
        Assert.NotNull(load.FiscalAlertAt);
        Assert.True(await BillAsync() is false);
    }

    [Fact]
    public async Task Legacy_linked_note_cancelled_in_sap_reopens_the_load_too()
    {
        await StartAsync();
        var invoice = await IssuedAsync(legacy: true);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await LinksOfAsync(invoice.Key)).Status);
        Assert.Equal(Reopened, (await LoadAsync()).FiscalAlert);
    }

    // ---------- desfecho 2: o Siagro recusa cancelar o documento ----------

    [Fact]
    public async Task Note_cancelled_in_sap_with_settled_title()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SettledRefusal, saved.SapCancelPendingReason);
        Assert.Equal(Now, saved.SapNoteCancelledAt);
        Assert.All(await LinksOfAsync(invoice.Key), l =>
        {
            Assert.Equal(FiscalCoverageStatus.Reversed, l.Status);
            Assert.Equal("NF cancelada", l.ReversalReason);
        });
        Assert.Equal(PendingAlert, (await LoadAsync()).FiscalAlert);

        var refusal = await Assert.ThrowsAsync<ApplicationException>(() => BillAsync());
        Assert.Equal(BillingRefusal, refusal.Message);
    }

    [Fact]
    public async Task Legacy_linked_note_cancelled_in_sap_with_settled_title_is_marked_too()
    {
        await StartAsync();
        var invoice = await IssuedAsync(legacy: true);
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SettledRefusal, saved.SapCancelPendingReason);
        Assert.NotNull(saved.SapNoteCancelledAt);
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await LinksOfAsync(invoice.Key)).Status);
        Assert.Equal(PendingAlert, (await LoadAsync()).FiscalAlert);
    }

    [Fact]
    public async Task The_next_rounds_keep_the_first_detection_and_do_not_bring_a_dismissed_alert_back()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        await RoundAsync();
        var firstDetection = (await InvoiceAsync(invoice.Key)).SapNoteCancelledAt;
        await Dismiss(_seed.NewDb()).ExecuteAsync(_seed.Load.Key, "maria");

        _clock.Advance(TimeSpan.FromMinutes(10));
        await RoundAsync();

        Assert.Equal(firstDetection, (await InvoiceAsync(invoice.Key)).SapNoteCancelledAt);
        Assert.Null((await LoadAsync()).FiscalAlert);
        // Dispensar o aviso não libera a carga: a nota morta continua pendente.
        await Assert.ThrowsAsync<ApplicationException>(() => BillAsync());
    }

    [Fact]
    public async Task Resolving_the_pendency_later_cancels_and_releases_the_load()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        await RoundAsync();

        await SettleAsync(invoice.Key, settled: 0m);
        await RoundAsync();

        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(Reopened, (await LoadAsync()).FiscalAlert);
        Assert.False(await BillAsync());
    }

    // ---------- o usuário resolve a pendência da nota morta ----------

    /// <remarks>Escolha: resolver a pendência sempre grava o aviso de carga reaberta, mesmo com o anterior dispensado —
    /// o mesmo que a rodada faz quando o cancelamento passa (<see cref="Resolving_the_pendency_later_cancels_and_releases_the_load"/>).</remarks>
    [Fact]
    public async Task User_cancelling_a_legacy_dead_note_document_reopens_the_load()
    {
        await StartAsync();
        var invoice = await IssuedAsync(legacy: true);
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        await RoundAsync();
        await Dismiss(_seed.NewDb()).ExecuteAsync(_seed.Load.Key, "maria");
        await SettleAsync(invoice.Key, settled: 0m);
        _clock.Advance(TimeSpan.FromMinutes(10));

        using (var scope = _provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SalesInvoicesCancelService>().ExecuteAsync(invoice.Key, "maria");

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        var load = await LoadAsync();
        Assert.Equal(Reopened, load.FiscalAlert);
        Assert.Equal(Now, load.FiscalAlertAt);
        Assert.False(await BillAsync());
    }

    [Fact]
    public async Task User_cancelling_a_siagro_issued_dead_note_document_reopens_the_load()
    {
        var api = TaxPlus();
        var serviceLayer = new FakeSapServiceLayerClient();
        await StartAsync(extra: SiagroCancellation(api, serviceLayer));
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        await RoundAsync();
        Assert.Equal(PendingAlert, (await LoadAsync()).FiscalAlert);
        await SettleAsync(invoice.Key, settled: 0m);
        _clock.Advance(TimeSpan.FromMinutes(10));

        await CancelBySiagroAsync(api, invoice.Key);

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        var load = await LoadAsync();
        Assert.Equal(Reopened, load.FiscalAlert);
        Assert.Equal(Now, load.FiscalAlertAt);
    }

    [Fact]
    public async Task Sync_cancellation_stamps_the_alert_with_the_sync_clock()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SapInvoiceAsync("Y");

        await RoundAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal(Now, (await LoadAsync()).FiscalAlertAt);
    }

    // ---------- revisão: exclusão recusada, motivo único, concorrência, data anterior à cobertura ----------

    /// <summary>
    /// Documento Pendente do vínculo antigo que já teve vínculo: a exclusão é recusada pela guarda da cobertura (o vínculo
    /// nunca é apagado) e a rodada cancela o documento no lugar dela, em vez de repetir a pendência a cada rodada.
    /// </summary>
    [Fact]
    public async Task Legacy_linked_pending_document_whose_delete_is_refused_is_cancelled_instead()
    {
        await StartAsync();
        var invoice = await IssuedAsync(legacy: true);
        await ChangeInvoiceAsync(invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Pending);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await LinksOfAsync(invoice.Key)).Status);
        Assert.False(await BillAsync());

        // A rodada seguinte não tem mais o que fazer com ele.
        await RoundAsync();
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
    }

    /// <summary>Documento Pendente sem vínculo nenhum: continua saindo pela exclusão, como antes.</summary>
    [Fact]
    public async Task Legacy_linked_pending_document_without_links_is_still_deleted()
    {
        await StartAsync(coverageEnabled: false);
        var invoice = await IssuedAsync(legacy: true);
        await ChangeInvoiceAsync(invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Pending);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        await using var c = new AppDbContext(TestDb.Options(_seed.DatabaseName));
        Assert.False(await c.SalesInvoices.AnyAsync(i => i.Key == invoice.Key));
    }

    /// <summary>B1: a varredura de cada rodada cria o vínculo que faltou ao documento confirmado antes da cobertura.</summary>
    [Fact]
    public async Task Round_creates_the_missing_links_of_documents_older_than_the_switch()
    {
        await StartAsync(coverageEnabled: false);
        var invoice = await _seed.InvoiceAsync(1_000m, _seed.Contract45, NfeStatus.Authorized);
        Assert.Empty(await LinksOfAsync(invoice.Key));
        {
            var db = _seed.NewDb();
            (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = true;
            await db.SaveChangesAsync();
        }

        await RoundAsync();

        var link = Assert.Single(await LinksOfAsync(invoice.Key));
        Assert.Equal((FiscalCoverageStatus.Active, 1_000m), (link.Status, link.Quantity));
    }

    /// <summary>A pendência mais importante fica no documento: o aviso e a recusa de faturamento citam a mesma.</summary>
    [Fact]
    public async Task Alert_and_billing_refusal_quote_the_stored_pendency()
    {
        const string duplicate = SapInvoicePendencies.DuplicateInvoicesPrefix + " 131416: o Siagro ficou com a nota 310026; " +
                                 "cancele no SAP a(s) outra(s): nota 310027.";
        await StartAsync();
        var invoice = await IssuedAsync(legacy: true);
        await SettleAsync(invoice.Key);
        await ChangeInvoiceAsync(invoice.Key, i =>
        {
            i.SapCancelPending = true;
            i.SapCancelPendingReason = duplicate;
            i.SapCancelDetectedAt = Now;
        });
        await SapInvoiceAsync("Y");

        await RoundAsync();

        Assert.Equal(duplicate, (await InvoiceAsync(invoice.Key)).SapCancelPendingReason);
        Assert.Equal(
            "A NF 198300 foi cancelada no SAP. Os vínculos foram estornados, mas o documento 000000001 ainda não pôde ser " +
            "cancelado: " + duplicate, (await LoadAsync()).FiscalAlert);
        var refusal = await Assert.ThrowsAsync<ApplicationException>(() => BillAsync());
        Assert.Contains(duplicate.TrimEnd('.'), refusal.Message);
    }

    /// <summary>Concorrência na carga durante o "Atualizar situação": a gravação da pendência perde a marca desta vez
    /// (a próxima rodada refaz) e o usuário recebe uma mensagem clara, não o erro do EF.</summary>
    [Fact]
    public async Task Refresh_with_a_concurrent_load_edit_answers_with_a_clear_message()
    {
        var conflict = new LoadAlertConflict();
        await StartAsync(scopeInterceptor: conflict);
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        conflict.Armed = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            new SapInvoiceSyncService(_seed.NewDb().Context, _sap, new FakeFiscal(),
                    _provider.GetRequiredService<IServiceScopeFactory>(), _clock,
                    NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext(), new InMemorySapInvoiceSyncLock())
                .RefreshOneAsync(invoice.Key));

        Assert.Equal(SapInvoiceSyncService.ConcurrentChangeMessage, e.Message);
        Assert.Null((await InvoiceAsync(invoice.Key)).SapNoteCancelledAt);

        // A rodada seguinte refaz a marca.
        conflict.Armed = false;
        await RoundAsync();
        Assert.NotNull((await InvoiceAsync(invoice.Key)).SapNoteCancelledAt);
        Assert.Equal(PendingAlert, (await LoadAsync()).FiscalAlert);
    }

    /// <summary>Recusa a gravação que escreve o aviso na carga, como faria a RowVersion de outra edição.</summary>
    private sealed class LoadAlertConflict : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<ShipmentLoad>()
                    .Any(e => e.State == EntityState.Modified && e.Property(l => l.FiscalAlert).IsModified))
                throw new DbUpdateConcurrencyException("Carga alterada por outra edição (simulado).");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Note_dated_before_the_coverage_start_reopens_without_mentioning_links()
    {
        await StartAsync();
        var invoice = await IssuedAsync(invoiceDate: FiscalCoverageSeed.StartDate.AddDays(-5));
        Assert.Empty(await LinksOfAsync(invoice.Key));
        await SapInvoiceAsync("Y");

        await RoundAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice.Key)).InvoiceStatus);
        Assert.Equal("A NF 198300 foi cancelada no SAP e a carga foi reaberta.", (await LoadAsync()).FiscalAlert);
    }

    [Fact]
    public async Task Note_dated_before_the_coverage_start_pending_without_mentioning_links()
    {
        await StartAsync();
        var invoice = await IssuedAsync(invoiceDate: FiscalCoverageSeed.StartDate.AddDays(-5));
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        Assert.Equal(
            "A NF 198300 foi cancelada no SAP, mas o documento 000000001 ainda não pôde ser cancelado: " + SettledRefusal,
            (await LoadAsync()).FiscalAlert);
    }

    [Fact]
    public async Task Credit_memo_cancelled_in_sap_marks_the_return_and_alerts_the_origin_load()
    {
        await StartAsync();
        var sale = await _seed.InvoiceAsync(1_000m, _seed.Contract45, NfeStatus.Authorized,
            (i, _) => i.TaxDocumentNumber = "198299");
        var ret = await _seed.ReturnAsync(sale, 100m, (i, _) =>
        {
            i.BranchCode = "3";
            i.SapDraftEntry = CreditMemoDraftEntry;
            i.SapDocEntry = CreditMemoEntry;
            i.SapDocNum = CreditMemoEntry;
            i.NfeStatus = NfeStatus.Authorized;
            i.NfeAuthorizedAt = Now.AddHours(-1);
            i.TaxDocumentNumber = "000555";
            i.TaxDocumentSeries = "001";
        });
        await SettleAsync(ret.Key);
        _sap.SapCreditMemos.Add(new SapCreditMemo
        {
            DocEntry = CreditMemoEntry, DocNum = CreditMemoEntry, CardCode = FiscalCoverageSeed.Customer, BPLId = 3,
            Canceled = "Y", Serial = 555, SeriesStr = "1",
        });
        await _sap.SaveChangesAsync();

        await RoundAsync();

        var saved = await InvoiceAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.NotNull(saved.SapNoteCancelledAt);
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await LinksOfAsync(ret.Key)).Status);
        // A nota de venda está viva: o vínculo dela fica.
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await LinksOfAsync(sale.Key)).Status);
        Assert.Equal(
            "A NF 000555 foi cancelada no SAP. Os vínculos foram estornados, mas o documento 000000002 ainda não pôde ser " +
            "cancelado: O documento 000000002 possui baixa financeira (título FN000001). Cancelamento não permitido.",
            (await LoadAsync()).FiscalAlert);
        var refusal = await Assert.ThrowsAsync<ApplicationException>(() => BillAsync());
        Assert.StartsWith("A NF 000555 foi cancelada no SAP, mas o documento 000000002", refusal.Message);
    }

    // ---------- o que não muda ----------

    [Fact]
    public async Task Only_the_nfe_cancelled_in_the_addon_stays_a_pendency()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SapInvoiceAsync("N");

        await RoundAsync(new SapFiscalDocumentInfo(InvoiceEntry, AccessKey, true, true, "135260000123456"));

        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapInvoiceSyncService.InvOneOnlyCancelledMessage, saved.SapCancelPendingReason);
        Assert.Null(saved.SapNoteCancelledAt);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await LinksOfAsync(invoice.Key)).Status);
        Assert.Null((await LoadAsync()).FiscalAlert);
        Assert.False(await BillAsync());
    }

    [Fact]
    public async Task With_the_coverage_off_nothing_is_marked_nor_alerted()
    {
        await StartAsync(coverageEnabled: false);
        var refused = await IssuedAsync();
        await SettleAsync(refused.Key);
        await SapInvoiceAsync("Y");

        await RoundAsync();

        var saved = await InvoiceAsync(refused.Key);
        Assert.Equal(SettledRefusal, saved.SapCancelPendingReason);
        Assert.Null(saved.SapNoteCancelledAt);
        Assert.Null((await LoadAsync()).FiscalAlert);
        Assert.False(await BillAsync());

        await SettleAsync(refused.Key, settled: 0m);
        await RoundAsync();

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(refused.Key)).InvoiceStatus);
        Assert.Null((await LoadAsync()).FiscalAlert);
    }

    [Fact]
    public async Task Standalone_billing_ignores_a_dead_note_mark()
    {
        await StartAsync();
        var invoice = await IssuedAsync();
        await SettleAsync(invoice.Key);
        await SapInvoiceAsync("Y");
        await RoundAsync();

        Assert.False(await BillAsync("STANDALONE"));
    }

    // ---------- cancelamento pelo Siagro ----------

    [Fact]
    public async Task Cancelling_by_Siagro_reverses_links()
    {
        var api = TaxPlus();
        var serviceLayer = new FakeSapServiceLayerClient();
        await StartAsync(extra: SiagroCancellation(api, serviceLayer));
        var invoice = await IssuedAsync();
        await SapInvoiceAsync("N");

        await CancelBySiagroAsync(api, invoice.Key);

        Assert.Equal([InvoiceEntry], serviceLayer.CancelledInvoices);
        var saved = await InvoiceAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Null(saved.SapNoteCancelledAt);
        var link = Assert.Single(await LinksOfAsync(invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal("NF cancelada", link.ReversalReason);
    }

    /// <summary>O cancelamento pelo Siagro (TaxPlus → SAP → documento), com TaxPlus e Service Layer de mentira.</summary>
    private Action<IServiceCollection> SiagroCancellation(FakeTaxPlusApiClient api, FakeSapServiceLayerClient serviceLayer) =>
        services =>
        {
            services.AddSingleton(_sap);
            services.AddSingleton<ITaxPlusApiClient>(api);
            services.AddSingleton<TaxPlusBatchResolver>();
            services.AddScoped<TaxPlusInvoiceProbeBuilder>();
            services.AddScoped<TaxPlusSalesInvoiceLocator>();
            services.AddTransient(_ => new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager",
                "senha", false, "SBO_TESTE"));
            services.AddSingleton<ISapServiceLayerClient>(serviceLayer);
            services.AddScoped(sp => new SapDocumentRequestLog(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapSalesInvoiceCancelService>(sp,
                new Func<TimeSpan, CancellationToken, Task>((_, _) => Task.CompletedTask)));
        };

    private static FakeTaxPlusApiClient TaxPlus() =>
        new("93", TaxId, "9313" + InvoiceEntry, InvoiceEntry, AccessKey, Number, FiscalCoverageSeed.Customer);

    private async Task CancelBySiagroAsync(FakeTaxPlusApiClient api, Guid key)
    {
        api.Answer(() => api.Document(TaxPlusStatus.CancellationRequested),
            () => api.Document(10, new TaxPlusHistoryEntry(10, "2", Now, Now, "135260000999999",
                "Cód. 135 - Evento registrado e vinculado a NF-e")));

        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>()
            .CancelAsync(key, "Pedido cancelado pelo cliente antes da saída", "tester");
    }

    // ---------- Dispensar ----------

    [Fact]
    public async Task Dismissing_clears_the_alert_and_logs()
    {
        await StartAsync();
        await ChangeLoadAsync(l => { l.FiscalAlert = Reopened; l.FiscalAlertAt = Now; });

        await Dismiss(_seed.NewDb()).ExecuteAsync(_seed.Load.Key, "maria");

        var load = await LoadAsync();
        Assert.Null(load.FiscalAlert);
        Assert.Null(load.FiscalAlertAt);
        await using var c = new AppDbContext(TestDb.Options(_seed.DatabaseName));
        var log = Assert.Single(await c.ShipmentLoadsChangeLogs.AsNoTracking()
            .Where(x => x.ShipmentLoadKey == _seed.Load.Key).ToListAsync());
        Assert.Equal(ShipmentLoadChangeLogFields.FiscalAlert, log.Field);
        Assert.Equal(Reopened, log.OldValue);
        Assert.Null(log.NewValue);
        Assert.Equal("maria", log.ChangedBy);

        // Sem aviso, nada a fazer: nenhuma linha nova no log.
        await Dismiss(_seed.NewDb()).ExecuteAsync(_seed.Load.Key, "maria");
        Assert.Single(await c.ShipmentLoadsChangeLogs.AsNoTracking()
            .Where(x => x.ShipmentLoadKey == _seed.Load.Key).ToListAsync());
    }

    [Fact]
    public void A_long_reason_is_cut_to_the_column_without_splitting_a_character()
    {
        // O par substituto cai bem no corte (posições 498 e 499).
        var prefix = Services.FiscalCoverage.SapNoteCancellation.PendingAlert(Number, "000000001", "").Length - 1;
        var reason = new string('x', 498 - prefix) + "😀" + new string('y', 100);

        var alert = Services.FiscalCoverage.SapNoteCancellation.PendingAlert(Number, "000000001", reason);

        Assert.Equal(499, alert.Length);
        Assert.EndsWith("…", alert);
        Assert.False(char.IsHighSurrogate(alert[^2]));
    }

    [Fact]
    public void Warning_function_and_dismiss_action_are_in_the_edm()
    {
        var builder = new Microsoft.OData.ModelBuilder.ODataConventionModelBuilder();
        SiagroB1.Web.ODataConfig.ODataConfigurations.ConfigureODataEntities(builder);
        var model = builder.GetEdmModel();

        var warning = model.SchemaElements.OfType<IEdmFunction>()
            .Single(o => o.Name == "SalesInvoicesGetCancellationWarning");
        Assert.NotNull(warning.FindParameter("Key"));
        Assert.Equal("SiagroB1.Domain.Dtos.NfeCancellationWarningDto", warning.GetReturn().Type.FullName());

        var dismiss = model.SchemaElements.OfType<IEdmAction>()
            .Single(o => o.Name == "ShipmentLoadsDismissFiscalAlert");
        Assert.NotNull(dismiss.FindParameter("Key"));
    }

    [Fact]
    public async Task Dismissing_an_unknown_load_is_not_found()
    {
        await StartAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Dismiss(_seed.NewDb()).ExecuteAsync(Guid.NewGuid(), "maria"));
    }
}
