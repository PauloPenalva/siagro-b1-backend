using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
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
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226: cancelamento do documento de saída pelo Siagro em SAPB1 — pede o cancelamento da NF-e à API do TaxPlus,
/// acompanha a SEFAZ pela consulta do lote e só então cancela a nota no SAP pela Service Layer; a nota cancelada leva
/// o documento pelo caminho pós-NF-e (saldo da carga devolvido). Nada aqui fala com o SAP nem com o TaxPlus.
/// </summary>
public class SapSalesInvoiceCancelServiceTests
{
    private const int DraftEntry = 131416;
    private const int InvoiceEntry = 310027;
    private const string AccessKey = "35261112345678000199550010001982361000000015";
    private const string BatchId = "93" + "13" + "310027";
    private const string Justification = "Pedido cancelado pelo cliente antes da saída";
    private const string CancellationProtocol = "135260000999999";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = SapLookupTestContext.Create();
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly FakeTaxPlusApi _api = new();
    private readonly FakeSapServiceLayerClient _serviceLayer = new();
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly SapDocumentRequestLog _requests;
    private readonly List<TimeSpan> _delays = [];

    /// <summary>Chamado a cada espera, com o número dela (1, 2...): simula o que acontece no banco durante a espera.</summary>
    private Func<int, Task>? _onDelay;
    private readonly InMemorySapInvoiceSyncLock _syncLock = new();
    private readonly TimeProvider _clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    /// <summary>
    /// Relógio do serviço de cancelamento (I1c, revisão final): começa no "agora" real, a mesma base do <c>CreatedAt</c>
    /// dos pedidos (gravado com <c>DateTime.Now</c>); o teste o adianta para vencer o prazo do pedido em aberto. O
    /// relógio fixo acima continua sendo o da rodada (janela da fonte por nota).
    /// </summary>
    private readonly ManualTimeProvider _cancelClock = new(DateTimeOffset.Now);

    /// <summary>Configuração da Service Layer (I2): válida e do mesmo banco; o teste troca para fechar a guarda.</summary>
    private SapServiceLayerOptions _serviceLayerOptions = new("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager",
        "senha", false, "SBO_TESTE");

    public SapSalesInvoiceCancelServiceTests()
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
        services.AddSingleton<TimeProvider>(_cancelClock);
        services.AddSingleton<SapErpDbContext>(_sap);
        services.AddSingleton<ITaxPlusApiClient>(_api);
        services.AddSingleton<TaxPlusBatchResolver>();
        services.AddScoped<TaxPlusInvoiceProbeBuilder>();
        services.AddScoped<TaxPlusSalesInvoiceLocator>();
        services.AddTransient(_ => _serviceLayerOptions);
        services.AddSingleton<ISapServiceLayerClient>(_serviceLayer);
        services.AddSingleton<NfeNumberReservationService>(_emission);
        services.AddScoped(sp => new SapDocumentRequestLog(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
        // Intervalo da espera pela SEFAZ: registrado, nunca esperado.
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapSalesInvoiceCancelService>(sp,
            new Func<TimeSpan, CancellationToken, Task>((wait, _) =>
            {
                _delays.Add(wait);
                return _onDelay?.Invoke(_delays.Count) ?? Task.CompletedTask;
            })));
        _provider = services.BuildServiceProvider();
        _context = new AppDbContext(TestDb.Options(_dbName));
        _requests = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    /// <summary>
    /// TaxPlus de mentira: as consultas devolvem, em ordem, as situações programadas (a última se repete). Uma entidade
    /// emissora só (CNPJ da filial), lote "93" + 13 + DocEntry.
    /// </summary>
    private sealed class FakeTaxPlusApi : ITaxPlusApiClient
    {
        private readonly Queue<Func<TaxPlusDocument>> _answers = new();
        private Func<TaxPlusDocument> _last = () => Document(4);

        public List<(string BatchId, string Reason)> CancellationRequests { get; } = [];
        public Exception? FailCancellationWith { get; set; }
        public int DocumentQueries { get; private set; }

        public void Answer(params Func<TaxPlusDocument>[] answers)
        {
            foreach (var answer in answers) _answers.Enqueue(answer);
        }

        public static TaxPlusDocument Document(int statusId, params TaxPlusHistoryEntry[] history) =>
            new(BatchId, statusId, InvoiceEntry, AccessKey, "198236", "1", "C0001", history);

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", "12345678000199", "Filial")]);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            DocumentQueries++;
            if (batchId != BatchId) return Task.FromResult<TaxPlusDocument?>(null);
            // Antes do pedido de cancelamento a NF-e está autorizada; as respostas programadas valem depois dele.
            if (CancellationRequests.Count == 0) return Task.FromResult<TaxPlusDocument?>(Document(4));
            if (_answers.Count > 0) _last = _answers.Dequeue();
            return Task.FromResult<TaxPlusDocument?>(_last());
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default)
        {
            if (FailCancellationWith is not null) throw FailCancellationWith;
            CancellationRequests.Add((batchId, reason));
            return Task.CompletedTask;
        }
    }

    private static TaxPlusHistoryEntry CancelledEntry() =>
        new(10, "2", new DateTime(2026, 11, 30, 9, 0, 1), new DateTime(2026, 11, 30, 9, 0, 3), CancellationProtocol,
            "Cód. 135 - Evento registrado e vinculado a NF-e");

    private static TaxPlusDocument Cancelled() => FakeTaxPlusApi.Document(10, CancelledEntry());

    private static TaxPlusDocument Requested() => FakeTaxPlusApi.Document(8);

    // ---------- semeadura ----------

    /// <summary>
    /// Documento emitido pelo Siagro com NF-e autorizada e nota 310027 no SAP, numa carga de 30.000 kg que ele fatura
    /// (carga Faturada, saldo zero). Filial 3 com o CNPJ da entidade emissora do TaxPlus.
    /// </summary>
    private async Task<SalesInvoiceDivergenceScenario> SeedAuthorizedAsync(Action<SalesInvoice>? adjust = null,
        bool withSapRow = true)
    {
        var scenario = await SalesInvoiceDivergenceTestSeed.SeedAsync(_context, sapDocEntry: InvoiceEntry);
        var invoice = await _context.SalesInvoices.SingleAsync(x => x.Key == scenario.InvoiceKey);
        invoice.SapDraftEntry = DraftEntry;
        invoice.NfeStatus = NfeStatus.Authorized;
        invoice.NfeStatusReason = SapInvoiceSyncService.AuthorizedReason;
        invoice.NfeProtocol = "135260000123456";
        invoice.NfeAuthorizedAt = new DateTime(2026, 11, 30, 8, 0, 0);
        invoice.ChaveNFe = AccessKey;
        invoice.TaxDocumentNumber = "000198236";
        invoice.TaxDocumentSeries = "001";
        adjust?.Invoke(invoice);
        _context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = "12345678000199" });
        await _context.SaveChangesAsync();

        if (withSapRow)
        {
            _sap.SapInvoices.Add(new SapInvoice
            {
                DocEntry = InvoiceEntry, DocNum = InvoiceEntry, CardCode = "C0001", Serial = 198236, SeriesStr = "1",
                BPLId = 3, Canceled = "N",
            });
            await _sap.SaveChangesAsync();
        }

        return scenario;
    }

    private async Task<T> InScopeAsync<T>(Func<SapSalesInvoiceCancelService, Task<T>> work)
    {
        using var scope = _provider.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>());
    }

    private Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification = Justification) =>
        InScopeAsync(s => s.CancelAsync(key, justification, "tester"));

    private Task<bool> ContinueAsync(Guid key) => InScopeAsync(s => s.ContinueAsync(key));

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync(SapRequestOperation operation)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SapDocumentRequests.AsNoTracking().Where(r => r.Operation == operation)
            .OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<(decimal Available, ShipmentLoadStatus Status)> LoadAsync(Guid loadKey)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        var load = await fresh.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == loadKey);
        return (load.AvailableQuantity, load.Status);
    }

    // ---------- "pedido em aberto": uma regra só ----------

    [Theory]
    [InlineData(null, InvoiceStatus.Confirmed, false)]
    [InlineData(SapRequestStatus.Pending, InvoiceStatus.Confirmed, true)]
    // NF-e cancelada, nota do SAP ainda devida: nova tentativa.
    [InlineData(SapRequestStatus.Succeeded, InvoiceStatus.Confirmed, true)]
    [InlineData(SapRequestStatus.Succeeded, InvoiceStatus.Cancelled, false)]
    [InlineData(SapRequestStatus.Failed, InvoiceStatus.Confirmed, false)]
    [InlineData(SapRequestStatus.Unknown, InvoiceStatus.Confirmed, false)]
    [InlineData(SapRequestStatus.Pending, InvoiceStatus.Cancelled, true)]
    public void Open_request_is_the_pending_cancellation_or_the_succeeded_one_with_the_document_alive(
        SapRequestStatus? last, InvoiceStatus status, bool open)
    {
        Assert.Equal(open, SapSalesInvoiceCancelService.IsRequestOpen(last, status));
    }

    // ---------- validação ----------

    [Fact]
    public async Task Justification_shorter_than_15_characters_is_refused_without_calling_the_api()
    {
        var scenario = await SeedAuthorizedAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey, "  14 caracteres!  "));

        Assert.Equal("A justificativa deve ter entre 15 e 255 caracteres.", ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    [Fact]
    public async Task Document_without_invoice_in_sap_is_refused()
    {
        var scenario = await SeedAuthorizedAsync(i => i.SapDocEntry = null);

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Empty(_api.CancellationRequests);
    }

    [Fact]
    public async Task Document_not_issued_by_siagro_is_refused()
    {
        var scenario = await SeedAuthorizedAsync(i => i.SapDraftEntry = null);

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Empty(_api.CancellationRequests);
    }

    [Fact]
    public async Task Nfe_that_is_not_authorized_is_refused()
    {
        var scenario = await SeedAuthorizedAsync(i => i.NfeStatus = NfeStatus.Processing);

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Empty(_api.CancellationRequests);
    }

    [Fact]
    public async Task Emission_lock_held_by_another_request_refuses_before_reading_anything()
    {
        var scenario = await SeedAuthorizedAsync();
        _emission.EmissionBusy = true;

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    // ---------- caminho feliz ----------

    [Fact]
    public async Task Happy_path_cancels_the_nfe_then_the_sap_invoice_then_the_document()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested, Cancelled);

        var outcome = await CancelAsync(scenario.InvoiceKey);

        Assert.Equal([(BatchId, Justification)], _api.CancellationRequests);
        Assert.Equal([InvoiceEntry], _serviceLayer.CancelledInvoices);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal("Cancelada", saved.NfeStatusReason);
        Assert.Equal(CancellationProtocol, saved.NfeCancellationProtocol);
        Assert.Equal(new DateTime(2026, 11, 30, 9, 0, 3), saved.NfeCancelledAt);
        Assert.Equal("tester", saved.CanceledBy);
        Assert.False(saved.SapCancelPending);
        // Saldo da carga devolvido, como no cancelamento pelo SAP.
        Assert.Equal((30_000m, ShipmentLoadStatus.Open), await LoadAsync(scenario.LoadKey));

        Assert.Equal(NfeStatus.Cancelled, outcome.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, outcome.InvoiceStatus);

        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        var invoiceRequest = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestStatus.Succeeded, invoiceRequest.Status);
        Assert.Equal(InvoiceEntry, invoiceRequest.SapDocEntry);
        // Duas consultas: a primeira ainda em 8, 2 s depois do pedido e entre uma e outra.
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], _delays);
    }

    [Fact]
    public async Task Invoice_already_cancelled_in_sap_still_cancels_the_document()
    {
        // O cliente da Service Layer devolve normalmente quando o SAP responde -5002 e a nota está cancelada (o add-on
        // de produção cancela a nota sozinho depois de homologar).
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Cancelled);

        await CancelAsync(scenario.InvoiceKey);

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
    }

    // ---------- espera pela SEFAZ ----------

    [Fact]
    public async Task Still_requested_after_five_queries_returns_the_waiting_state()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);

        var outcome = await CancelAsync(scenario.InvoiceKey);

        // Uma consulta da resolução do lote antes do pedido + cinco de acompanhamento.
        Assert.Equal(6, _api.DocumentQueries);
        Assert.Equal(5, _delays.Count);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Empty(_serviceLayer.CancelledInvoices);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    [Fact]
    public async Task Second_cancel_while_the_request_is_open_does_not_request_the_nfe_again()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);

        await CancelAsync(scenario.InvoiceKey);
        await CancelAsync(scenario.InvoiceKey);

        Assert.Single(_api.CancellationRequests);
        Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    [Fact]
    public async Task Transient_query_failure_keeps_the_request_open_and_changes_nothing()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        var before = await ReloadAsync(scenario.InvoiceKey);
        _api.Answer(() => throw new TaxPlusApiException("TaxPlus indisponível, tente novamente.", true));

        Assert.True(await ContinueAsync(scenario.InvoiceKey));

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(before.NfeStatus, saved.NfeStatus);
        Assert.Equal(before.NfeStatusReason, saved.NfeStatusReason);
        Assert.Equal(before.NfeCancellationReason, saved.NfeCancellationReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.Empty(_serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task Continue_without_an_open_request_does_nothing()
    {
        var scenario = await SeedAuthorizedAsync();

        Assert.False(await ContinueAsync(scenario.InvoiceKey));

        Assert.Equal(0, _api.DocumentQueries);
    }

    // ---------- recusas ----------

    [Fact]
    public async Task Taxplus_refusing_the_request_restores_the_document_and_fails_the_request()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.FailCancellationWith = new TaxPlusApiException("Prazo de cancelamento expirado.", false);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal("Prazo de cancelamento expirado.", ex.Message);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(SapInvoiceSyncService.AuthorizedReason, saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal("Prazo de cancelamento expirado.", request.LastError);
        Assert.Empty(_serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task Sap_refusing_the_invoice_cancel_leaves_the_pendency_and_the_retry_only_cancels_the_invoice()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelWith = new DefaultException("O SAP recusou: período fechado");

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.StartsWith(SapSalesInvoiceCancelService.SapRefusedPrefix, saved.SapCancelPendingReason);
        Assert.EndsWith("O SAP recusou: período fechado", saved.SapCancelPendingReason);
        // F3 (rodada 1): a NF-e já está cancelada; o retorno diz que falta a nota do SAP (e continua travando).
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, saved.NfeStatusReason);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice)).Status);

        // Período reaberto: a nova tentativa não pede a NF-e de novo nem consulta o TaxPlus; só a nota.
        _serviceLayer.FailCancelWith = null;
        var queries = _api.DocumentQueries;
        await CancelAsync(scenario.InvoiceKey);

        Assert.Single(_api.CancellationRequests);
        Assert.Equal(queries, _api.DocumentQueries);
        Assert.Equal([InvoiceEntry], _serviceLayer.CancelledInvoices);
        var retried = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Cancelled, retried.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, retried.NfeStatus);
        Assert.Equal(Justification, retried.NfeCancellationReason);
        Assert.False(retried.SapCancelPending);
        Assert.Equal(2, (await RequestsAsync(SapRequestOperation.CancelInvoice)).Count);
    }

    [Fact]
    public async Task Unknown_sap_result_closes_the_invoice_request_as_unknown_and_keeps_the_document()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelWith = new SapResultUnknownException("Sem resposta do SAP.");

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapRequestStatus.Unknown, Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice)).Status);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    [Fact]
    public async Task Rejected_cancellation_event_shows_the_reason_and_does_not_touch_sap()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested, () => FakeTaxPlusApi.Document(4,
            // F2 (rodada 1): rejeição só com histórico posterior ao pedido (gravado com DateTime.Now).
            new TaxPlusHistoryEntry(31, "2", DateTime.Now.AddMinutes(6), null, null, "Arquivo XML salvo"),
            new TaxPlusHistoryEntry(12, "2", DateTime.Now.AddMinutes(5), null, null,
                "Rejeição: Prazo de cancelamento superior ao previsto na legislação"),
            new TaxPlusHistoryEntry(4, "2", new DateTime(2026, 11, 30, 8, 0, 0), new DateTime(2026, 11, 30, 8, 0, 1),
                "135260000123456", "Cód. 100 - Autorizado o uso da NF-e")));

        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal("Rejeição: Prazo de cancelamento superior ao previsto na legislação", saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal("Rejeição: Prazo de cancelamento superior ao previsto na legislação", request.LastError);
        Assert.Empty(_serviceLayer.CancelledInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
    }

    // ---------- rotina ----------

    /// <summary>
    /// Rodada como a da produção em SAPB1: com a Service Layer, o registro de pedidos e a configuração (I2, revisão final:
    /// sem a Service Layer a rodada não chama o SAP). <paramref name="withServiceLayer"/> = false monta a rodada sem ela.
    /// </summary>
    private SapInvoiceSyncService Sync(Microsoft.Extensions.Logging.ILogger<SapInvoiceSyncService>? logger = null,
        SapSalesInvoiceCancelService? siagroCancel = null, bool withServiceLayer = true) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap,
            new TaxPlusApiFiscalDocumentSource(_api, _provider.GetRequiredService<TaxPlusBatchResolver>(),
                new TaxPlusInvoiceProbeBuilder(_sap, new AppDbContext(TestDb.Options(_dbName))),
                NullLogger<TaxPlusApiFiscalDocumentSource>.Instance),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, logger ?? NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _syncLock,
            serviceLayer: withServiceLayer ? _serviceLayer : null,
            requests: withServiceLayer ? _requests : null,
            serviceLayerOptions: withServiceLayer ? _serviceLayerOptions : null,
            siagroCancel: siagroCancel
                          ?? _provider.CreateScope().ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>());

    [Fact]
    public async Task Routine_cancels_a_document_whose_open_request_is_now_cancelled_even_outside_the_window()
    {
        // Autorizada há 30 dias: fora da janela de 7 dias da fonte por nota, mas com pedido do Siagro em aberto.
        var scenario = await SeedAuthorizedAsync(i => i.NfeAuthorizedAt = new DateTime(2026, 10, 31, 8, 0, 0));
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _api.Answer(Cancelled);

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.CanceledBy);
        Assert.Equal([InvoiceEntry], _serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task Routine_does_not_mark_the_invone_pendency_over_the_siagro_request()
    {
        // NF-e cancelada no TaxPlus e o SAP recusa a nota: a pendência é a da recusa do SAP, nunca a de "cancelada só
        // no add-on" (a rodada normal não briga com o pedido do Siagro).
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelWith = new DefaultException("O SAP recusou: período fechado");

        await Sync().ExecuteAsync(CancellationToken.None, force: true);
        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.StartsWith(SapSalesInvoiceCancelService.SapRefusedPrefix, saved.SapCancelPendingReason);
        // A segunda rodada tentou só a nota de novo, reaproveitando a linha recusada (F3, rodada 1: antes abria outra).
        var invoiceRequest = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestStatus.Failed, invoiceRequest.Status);
        Assert.NotNull(invoiceRequest.UpdatedAt);
        Assert.Single(_api.CancellationRequests);
    }

    [Fact]
    public async Task Refresh_status_continues_the_open_request()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _api.Answer(Cancelled);

        var outcome = await Sync().RefreshOneAsync(scenario.InvoiceKey);

        Assert.Equal(NfeStatus.Cancelled, outcome.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
    }

    [Fact]
    public async Task Routine_without_the_cancel_service_registered_follows_as_before()
    {
        // Sem a API do TaxPlus (InvOne) o serviço não existe: a rodada não muda nada.
        var scenario = await SeedAuthorizedAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        await using var bare = services.BuildServiceProvider();
        var sync = new SapInvoiceSyncService(new AppDbContext(TestDb.Options(_dbName)), _sap, new NullSapFiscalDocumentSource(),
            bare.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _syncLock);

        await sync.ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
    }

    // ---------- rodada de correção 1 ----------

    private async Task CancelInDatabaseAsync(Guid key)
    {
        await using var other = new AppDbContext(TestDb.Options(_dbName));
        var stored = await other.SalesInvoices.SingleAsync(x => x.Key == key);
        stored.InvoiceStatus = InvoiceStatus.Cancelled;
        stored.NfeStatus = NfeStatus.Cancelled;
        stored.NfeStatusReason = SapInvoiceSyncService.CancelledInSapReason;
        await other.SaveChangesAsync();
    }

    private async Task MarkSapInvoiceCancelledAsync()
    {
        (await _sap.SapInvoices.SingleAsync(i => i.DocEntry == InvoiceEntry)).Canceled = "Y";
        await _sap.SaveChangesAsync();
    }

    [Fact]
    public async Task F1_routine_does_not_follow_a_sap_cancellation_while_the_document_lock_is_held()
    {
        var scenario = await SeedAuthorizedAsync();
        await MarkSapInvoiceCancelledAsync();
        _emission.EmissionBusy = true;

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var held = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, held.InvoiceStatus);
        Assert.False(held.SapCancelPending);

        _emission.EmissionBusy = false;
        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
    }

    [Fact]
    public async Task F1_document_cancelled_by_another_path_during_the_wait_is_left_alone()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested, Cancelled);
        _onDelay = n => n == 2 ? CancelInDatabaseAsync(scenario.InvoiceKey) : Task.CompletedTask;

        var outcome = await CancelAsync(scenario.InvoiceKey);

        Assert.Empty(_serviceLayer.CancelledInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(InvoiceStatus.Cancelled, outcome.InvoiceStatus);
    }

    [Fact]
    public async Task F2_authorized_without_newer_history_means_the_request_did_not_reach_taxplus()
    {
        var scenario = await SeedAuthorizedAsync();
        // Sem resposta ao POST: o pedido fica em aberto e a consulta mostra a nota ainda autorizada, sem histórico novo.
        _api.FailCancellationWith = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", true);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal(SapSalesInvoiceCancelService.NotReceivedMessage, ex.Message);
        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal(SapSalesInvoiceCancelService.NotReceivedMessage, request.LastError);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(SapInvoiceSyncService.AuthorizedReason, saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        Assert.Empty(_serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task F3_invoice_already_cancelled_in_sap_is_not_cancelled_again_when_the_document_is_retried()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        // Devolução lançada depois do pedido: o documento passa a ser recusado por regra de negócio.
        var returnKey = Guid.NewGuid();
        _context.SalesInvoices.Add(new SalesInvoice
        {
            Key = returnKey, CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS999999",
            InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Confirmed,
            SalesInvoiceOriginKey = scenario.InvoiceKey,
        });
        await _context.SaveChangesAsync();
        _api.Answer(Cancelled);

        await Sync().ExecuteAsync(CancellationToken.None, force: true);
        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var refused = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Confirmed, refused.InvoiceStatus);
        Assert.True(refused.SapCancelPending);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, refused.NfeStatusReason);
        Assert.Equal([InvoiceEntry], _serviceLayer.CancelledInvoices);
        Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));

        await using (var other = new AppDbContext(TestDb.Options(_dbName)))
        {
            (await other.SalesInvoices.SingleAsync(x => x.Key == returnKey)).InvoiceStatus = InvoiceStatus.Cancelled;
            await other.SaveChangesAsync();
        }

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
        Assert.Equal([InvoiceEntry], _serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task F4_refresh_without_open_request_ignores_a_busy_document_lock()
    {
        var scenario = await SeedAuthorizedAsync();
        _emission.EmissionBusy = true;

        var outcome = await Sync().RefreshOneAsync(scenario.InvoiceKey);

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal(0, _emission.LockAttempts);
    }

    [Fact]
    public async Task F4_busy_document_in_the_routine_is_skipped_without_an_error_log()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _emission.EmissionBusy = true;
        var logger = new TestLogger<SapInvoiceSyncService>();

        await Sync(logger).ExecuteAsync(CancellationToken.None, force: true);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Contains(logger.Entries, e => e.Message.Contains(scenario.InvoiceKey.ToString()));
        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
    }

    [Fact]
    public async Task F4_busy_document_message_does_not_talk_about_emission()
    {
        var scenario = await SeedAuthorizedAsync();
        _emission.EmissionBusy = true;

        var cancel = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));
        var continued = await Assert.ThrowsAsync<DefaultException>(() => ContinueAsync(scenario.InvoiceKey));

        const string busy = "Já existe uma operação em andamento para este documento. Tente novamente em instantes.";
        Assert.Equal(busy, cancel.Message);
        Assert.Equal(busy, continued.Message);
    }

    private sealed class FakeDbException() : System.Data.Common.DbException("banco fora do ar");

    private sealed class FailingOpenRequestsService(
        IUnitOfWork db, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator, ISapServiceLayerClient sap,
        SapServiceLayerOptions serviceLayerOptions, SapErpDbContext sapDb, SapDocumentRequestLog log,
        SalesInvoicesCancelService cancel, NfeNumberReservationService emissionLock, TimeProvider clock)
        : SapSalesInvoiceCancelService(db, api, locator, sap, serviceLayerOptions, sapDb, log, cancel, emissionLock, clock,
            NullLogger<SapSalesInvoiceCancelService>.Instance)
    {
        public override Task<IReadOnlyList<Guid>> FindOpenRequestsAsync(CancellationToken ct = default) =>
            throw new FakeDbException();
    }

    [Fact]
    public async Task F5_database_failure_finding_open_requests_postpones_the_round_without_stamping_it()
    {
        await SeedAuthorizedAsync();
        using var scope = _provider.CreateScope();
        var failing = ActivatorUtilities.CreateInstance<FailingOpenRequestsService>(scope.ServiceProvider);

        await Sync(siagroCancel: failing).ExecuteAsync(CancellationToken.None, force: true);

        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        Assert.False(await fresh.SapIntegrationSettings.AnyAsync(s => s.InvoiceSyncLastRunAt != null));
    }

    [Fact]
    public async Task F6_continuing_an_open_request_does_not_require_the_justification()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);

        var outcome = await CancelAsync(scenario.InvoiceKey, justification: null);

        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Single(_api.CancellationRequests);
        Assert.Equal(Justification, (await ReloadAsync(scenario.InvoiceKey)).NfeCancellationReason);
    }

    // ---------- revisão final (I1, I2, I3, M2, M3) ----------

    private static TaxPlusHistoryEntry NewerEntry(int statusId, string text) =>
        new(statusId, "2", DateTime.Now.AddMinutes(5), null, null, text);

    private async Task<Guid> OpenCancelNfeAsync(Guid key, SapRequestStatus? closeAs = null)
    {
        var request = await _requests.OpenAsync(key, SapRequestOperation.CancelNfe, SapDocumentRequestLog.NewReference(),
            "tester");
        if (closeAs is { } status)
            await _requests.CloseAsync(request, status);
        return request;
    }

    [Fact]
    public async Task I1_waiting_request_with_the_sap_invoice_cancelled_cancels_the_document()
    {
        // Nota cancelada direto no SAP com o pedido parado em 8: OINV.CANCELED = 'Y' libera.
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        await MarkSapInvoiceCancelledAsync();

        Assert.True(await ContinueAsync(scenario.InvoiceKey));

        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.False(saved.SapCancelPending);
        Assert.Equal((30_000m, ShipmentLoadStatus.Open), await LoadAsync(scenario.LoadKey));
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        // A nota já está cancelada no SAP: a Service Layer não é chamada.
        Assert.Empty(_serviceLayer.CancelledInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
    }

    [Fact]
    public async Task I1_api_failure_with_the_sap_invoice_cancelled_still_cancels_the_document()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        await MarkSapInvoiceCancelledAsync();
        _api.Answer(() => throw new TaxPlusApiException("TaxPlus indisponível, tente novamente.", true));

        await ContinueAsync(scenario.InvoiceKey);

        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(scenario.InvoiceKey)).InvoiceStatus);
    }

    [Fact]
    public async Task I1_rejected_status_with_newer_history_is_a_rejected_cancellation_event()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested, () => FakeTaxPlusApi.Document(12,
            new TaxPlusHistoryEntry(31, "2", DateTime.Now.AddMinutes(6), null, null, "Arquivo XML salvo"),
            NewerEntry(12, "Rejeição: Duplicidade de evento")));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal(SapSalesInvoiceCancelService.RejectedPrefix + "Rejeição: Duplicidade de evento", ex.Message);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal("Rejeição: Duplicidade de evento", saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal("Rejeição: Duplicidade de evento", request.LastError);
        Assert.Empty(_serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task I1_rejected_status_without_newer_history_keeps_waiting()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(() => FakeTaxPlusApi.Document(12,
            new TaxPlusHistoryEntry(12, "2", new DateTime(2026, 11, 29, 8, 0, 0), null, null, "Rejeição antiga")));

        var outcome = await CancelAsync(scenario.InvoiceKey);

        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    [Fact]
    public async Task I1_request_pending_for_more_than_an_hour_times_out_and_unlocks_the_document()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _cancelClock.Advance(TimeSpan.FromMinutes(61));

        Assert.True(await ContinueAsync(scenario.InvoiceKey));

        Assert.Equal(60, SapSalesInvoiceCancelService.PendingRequestTimeoutMinutes);
        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal("O TaxPlus não concluiu o cancelamento da NF-e. Confira a nota no SAP e tente novamente.",
            request.LastError);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapInvoiceSyncService.AuthorizedReason, saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        Assert.False(SalesInvoiceNfeLock.IsSiagroCancellationRequested(saved));
        Assert.Empty(_serviceLayer.CancelledInvoices);
    }

    [Fact]
    public async Task I1_request_pending_for_less_than_an_hour_keeps_waiting()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _cancelClock.Advance(TimeSpan.FromMinutes(59));

        await ContinueAsync(scenario.InvoiceKey);

        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, (await ReloadAsync(scenario.InvoiceKey)).NfeStatusReason);
    }

    [Fact]
    public async Task I1_cancel_after_the_timeout_shows_the_timeout_message()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _cancelClock.Advance(TimeSpan.FromMinutes(61));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal(SapSalesInvoiceCancelService.TimeoutMessage, ex.Message);
        Assert.Single(_api.CancellationRequests);
    }

    /// <summary>
    /// Documento com a pendência antiga de "cancelada só no add-on" e um pedido do Siagro que vence o prazo nesta
    /// rodada: o tratamento normal, na mesma rodada, vê a NF-e autorizada no TaxPlus e tira a pendência.
    /// </summary>
    private async Task<SalesInvoiceDivergenceScenario> SeedTimedOutRequestWithAddonPendencyAsync()
    {
        var scenario = await SeedAuthorizedAsync(i =>
        {
            i.NfeStatusReason = SapSalesInvoiceCancelService.RequestedReason;
            i.NfeCancellationReason = Justification;
            i.SapCancelPending = true;
            i.SapCancelPendingReason = SapInvoiceSyncService.LegacyInvOneOnlyCancelledMessage;
        });
        await OpenCancelNfeAsync(scenario.InvoiceKey);
        _cancelClock.Advance(TimeSpan.FromMinutes(61));
        return scenario;
    }

    [Fact]
    public async Task I1_request_closed_in_the_round_goes_back_to_the_normal_treatment_in_the_same_round()
    {
        var scenario = await SeedTimedOutRequestWithAddonPendencyAsync();

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.False((await ReloadAsync(scenario.InvoiceKey)).SapCancelPending);
    }

    [Fact]
    public async Task I1_request_closed_by_refresh_goes_back_to_the_normal_treatment()
    {
        var scenario = await SeedTimedOutRequestWithAddonPendencyAsync();

        await Sync().RefreshOneAsync(scenario.InvoiceKey);

        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.False((await ReloadAsync(scenario.InvoiceKey)).SapCancelPending);
    }

    [Fact]
    public async Task M2_authorized_without_newer_history_after_an_accepted_post_keeps_waiting()
    {
        // O POST foi aceito: situação 4 sem histórico novo não é "não chegou" (o prazo do I1 dá a saída).
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(() => FakeTaxPlusApi.Document(4));

        var outcome = await CancelAsync(scenario.InvoiceKey);

        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.Equal(Justification, (await ReloadAsync(scenario.InvoiceKey)).NfeCancellationReason);
    }

    [Fact]
    public async Task M3_transient_api_failure_during_the_wait_ends_the_wait_at_once()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(() => throw new TaxPlusApiException("TaxPlus indisponível, tente novamente.", true));

        var outcome = await CancelAsync(scenario.InvoiceKey);

        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Single(_delays);
        // Uma consulta da resolução antes do pedido + a que falhou.
        Assert.Equal(2, _api.DocumentQueries);
    }

    [Fact]
    public async Task I2_blocked_service_layer_refuses_before_asking_taxplus()
    {
        var scenario = await SeedAuthorizedAsync();
        _serviceLayerOptions = _serviceLayerOptions with { SapDatabase = "SBO_PRODUCAO" };

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal(_serviceLayerOptions.WriteBlockReason, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    [Fact]
    public async Task I2_routine_without_service_layer_follows_the_nfe_but_does_not_call_sap()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Requested);
        await CancelAsync(scenario.InvoiceKey);
        _api.Answer(Cancelled);

        await Sync(withServiceLayer: false).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        var saved = await ReloadAsync(scenario.InvoiceKey);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, saved.NfeStatusReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Empty(_serviceLayer.CancelledInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
    }

    [Fact]
    public async Task I2_login_refused_in_the_routine_stops_the_other_cancellations_and_marks_no_refusal()
    {
        // Dois documentos com a NF-e já cancelada e a nota do SAP devida.
        var first = await SeedAuthorizedAsync(i => i.NfeStatusReason = SapSalesInvoiceCancelService.SapPendingReason);
        var second = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS310099",
            InvoiceStatus = InvoiceStatus.Confirmed, InvoiceType = SalesInvoiceType.Normal, SapDocEntry = 310099,
            SapDraftEntry = 131499, NfeStatus = NfeStatus.Authorized,
            ChaveNFe = "35261112345678000199550010001982371000000016",
            NfeStatusReason = SapSalesInvoiceCancelService.SapPendingReason,
        };
        _context.SalesInvoices.Add(second);
        await _context.SaveChangesAsync();
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = 310099, DocNum = 310099, CardCode = "C0001", Serial = 198237, SeriesStr = "1", BPLId = 3, Canceled = "N",
        });
        await _sap.SaveChangesAsync();
        await OpenCancelNfeAsync(first.InvoiceKey, SapRequestStatus.Succeeded);
        await OpenCancelNfeAsync(second.Key, SapRequestStatus.Succeeded);
        _serviceLayer.FailCancelWith = SapServiceLayerError.LoginRefused(null);

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        // Uma tentativa só (a linha abre logo antes da chamada); nenhuma pendência de "o SAP recusou".
        var attempt = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestStatus.Failed, attempt.Status);
        Assert.False((await ReloadAsync(first.InvoiceKey)).SapCancelPending);
        Assert.False((await ReloadAsync(second.Key)).SapCancelPending);
    }

    [Fact]
    public async Task I2_unknown_invoice_cancel_line_is_reused_by_the_routine()
    {
        var scenario = await SeedAuthorizedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelWith = new SapResultUnknownException("Sem resposta do SAP.");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        await Sync().ExecuteAsync(CancellationToken.None, force: true);
        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var line = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestStatus.Unknown, line.Status);
        Assert.NotNull(line.UpdatedAt);
    }

    [Fact]
    public async Task I3_document_without_access_key_is_not_located_for_cancellation()
    {
        var scenario = await SeedAuthorizedAsync(i => i.ChaveNFe = null);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(scenario.InvoiceKey));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
    }
}
