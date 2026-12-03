using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using SiagroB1.Web.Actions.Nfe;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 4 (Task 14, spec §6.6): "Cancelar NF-e" da contra-nota emitida pelo SAP — pede o cancelamento à API do
/// TaxPlus (lote 18), acompanha a SEFAZ, cancela a nota de entrada no SAP (<c>PurchaseInvoices(n)/Cancel</c>) e só então
/// cancela o documento no Siagro pelo caminho pós-NF-e. Nada aqui fala com o SAP nem com o TaxPlus.
/// </summary>
public class SapPurchaseInvoiceCancelServiceTests
{
    private const int DocEntry = 139138;
    private const string AccessKey = "35261212345678000199550010001982471000000015";
    private const string Justification = "Contra-nota emitida com o peso errado";
    private const string CancellationProtocol = "135260000888888";
    private const string Supplier = "F-SP";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = SapLookupTestContext.Create();
    private readonly ServiceProvider _provider;
    private readonly FakeTaxPlusApiClient _api =
        new("93", "12345678000199", "93" + "18" + DocEntry, DocEntry, AccessKey, "198247", Supplier);
    private readonly FakeSapServiceLayerClient _serviceLayer = new();
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly List<TimeSpan> _delays = [];

    /// <summary>Relógio na hora real: os pedidos são gravados com <c>DateTime.Now</c>.</summary>
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.Now);

    private SapServiceLayerOptions _serviceLayerOptions = new("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager",
        "senha", false, "SBO_TESTE");

    public SapPurchaseInvoiceCancelServiceTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<UnitOfWork>();
            return new PurchaseInvoicesCancelService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()));
        });
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        // "Atualizar situação" da contra-nota: a trava pela porta do ERP e o retorno da NF-e (sem nada a fazer aqui).
        services.AddScoped<IPurchaseInvoiceErpDocument, NullPurchaseInvoiceErpDocument>();
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<UnitOfWork>();
            return new SapCounterNoteStatusApplier(db, new SapPurchaseInvoiceReader(_sap), new FakeSapFiscalDocumentSource(),
                sp.GetRequiredService<SapDocumentRequestLog>(),
                new PurchaseInvoiceNfeResultHandler(db, TaxTestServices.PurchaseConfirm(db, "SAPB1"),
                    NullLogger<PurchaseInvoiceNfeResultHandler>.Instance),
                sp.GetRequiredService<PurchaseInvoicesCancelService>(), _clock, NullLogger<SapCounterNoteStatusApplier>.Instance);
        });
        services.AddSingleton<TimeProvider>(_clock);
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
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapPurchaseInvoiceCancelService>(sp,
            new Func<TimeSpan, CancellationToken, Task>((wait, _) =>
            {
                _delays.Add(wait);
                return Task.CompletedTask;
            })));
        _provider = services.BuildServiceProvider();
    }

    private TaxPlusDocument Cancelled() => _api.Document(10,
        new TaxPlusHistoryEntry(10, "2", DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(1), CancellationProtocol,
            "Cód. 135 - Evento registrado e vinculado a NF-e"));

    private TaxPlusDocument Requested() => _api.Document(TaxPlusStatus.CancellationRequested);

    // ---------- semeadura ----------

    /// <summary>
    /// Contra-nota do produtor emitida pelo SAP, Confirmada, com a NF-e autorizada e a OPCH 139138 viva (filial 3, com o CNPJ
    /// da entidade emissora do TaxPlus).
    /// </summary>
    private async Task<Guid> SeedAsync(Action<PurchaseInvoice>? adjust = null)
    {
        await using var context = new AppDbContext(TestDb.Options(_dbName));
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "3", CardCode = Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000124", IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, ProducerInvoiceKey = Guid.NewGuid(), InvoiceStatus = InvoiceStatus.Confirmed,
            NfeStatus = NfeStatus.Authorized, NfeStatusReason = SapInvoiceSyncService.AuthorizedReason,
            NfeProtocol = "135260000123456", NfeAuthorizedAt = new DateTime(2026, 12, 2, 9, 0, 0), ChaveNFe = AccessKey,
            TaxDocumentNumber = "000198247", TaxDocumentSeries = "001", SapDraftEntry = 131500, SapDocEntry = DocEntry,
            SapDocNum = 7001, IssueDate = new DateTime(2026, 12, 2), PostingDate = new DateTime(2026, 12, 2),
        };
        adjust?.Invoke(invoice);
        context.PurchaseInvoices.Add(invoice);
        context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = "12345678000199" });
        await context.SaveChangesAsync();

        _sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice
        {
            DocEntry = DocEntry, DocNum = 7001, CardCode = Supplier, Serial = 198247, SeriesStr = "1", BPLId = 3,
            Canceled = "N", DocDate = new DateTime(2026, 12, 2),
        });
        await _sap.SaveChangesAsync();
        return invoice.Key;
    }

    private async Task<T> InScopeAsync<T>(Func<SapPurchaseInvoiceCancelService, Task<T>> work)
    {
        using var scope = _provider.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<SapPurchaseInvoiceCancelService>());
    }

    private Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification = Justification) =>
        InScopeAsync(s => s.CancelAsync(key, justification, "tester"));

    private async Task<PurchaseInvoice> ReloadAsync(Guid key)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.PurchaseInvoices.AsNoTracking().SingleAsync(x => x.Key == key);
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync(SapRequestOperation operation)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_dbName));
        return await fresh.SapDocumentRequests.AsNoTracking().Where(r => r.Operation == operation)
            .OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task MarkOpchCancelledAsync()
    {
        var note = await _sap.SapPurchaseInvoices.SingleAsync(n => n.DocEntry == DocEntry);
        note.Canceled = "Y";
        await _sap.SaveChangesAsync();
    }

    // ---------- caminho feliz ----------

    [Fact]
    public async Task Authorized_counter_note_is_cancelled_at_taxplus_then_in_sap_then_in_siagro()
    {
        var key = await SeedAsync();
        _api.Answer(Requested, Cancelled);
        _emission.NonReentrant = true;

        var outcome = await CancelAsync(key);

        Assert.Equal([(_api.BatchId, Justification)], _api.CancellationRequests);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (outcome.NfeStatus, outcome.InvoiceStatus));
        var saved = await ReloadAsync(key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(CancellationProtocol, saved.NfeCancellationProtocol);
        Assert.Equal(SapSalesInvoiceCancelService.CancelledReason, saved.NfeStatusReason);
        Assert.Equal("tester", saved.CanceledBy);
        Assert.Equal(0, _emission.ReentrantRefusals);
        // Pedidos do tipo da contra-nota (OPCH), como os do lançamento.
        var cancelNfe = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal((SapRequestStatus.Succeeded, SapRequestDocumentType.PurchaseInvoice), (cancelNfe.Status, cancelNfe.DocumentType));
        var cancelInvoice = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal((SapRequestStatus.Succeeded, SapRequestDocumentType.PurchaseInvoice),
            (cancelInvoice.Status, cancelInvoice.DocumentType));
    }

    // ---------- recusas antes do TaxPlus ----------

    [Theory]
    [InlineData(14)]
    [InlineData(256)]
    public async Task Justification_outside_15_to_255_characters_is_refused_without_calling_the_api(int length)
    {
        var key = await SeedAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key, new string('x', length)));

        Assert.Equal(SapSalesInvoiceCancelService.JustificationLengthMessage, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    public static TheoryData<string, Action<PurchaseInvoice>> NotCounterNotes => new()
    {
        { "sem nota no SAP", i => i.SapDocEntry = null },
        { "terceiro", i => i.IssuerType = DocumentIssuerType.ThirdParty },
        { "sem nota do produtor", i => i.ProducerInvoiceKey = null },
        { "devolução", i => i.InvoiceType = PurchaseInvoiceType.Return },
    };

    [Theory]
    [MemberData(nameof(NotCounterNotes))]
    public async Task Document_that_is_not_a_counter_note_in_sap_is_refused(string _, Action<PurchaseInvoice> adjust)
    {
        var key = await SeedAsync(adjust);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(SapPurchaseInvoiceCancelService.NotCounterNoteMessage, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
    }

    [Fact]
    public async Task Counter_note_without_an_authorized_nfe_is_refused()
    {
        var key = await SeedAsync(i => i.NfeStatus = NfeStatus.Rejected);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(SapSalesInvoiceCancelService.OnlyAuthorizedMessage, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
    }

    [Fact]
    public async Task Missing_document_is_not_found_with_the_purchase_text()
    {
        var ex = await Assert.ThrowsAsync<NotFoundException>(() => CancelAsync(Guid.NewGuid()));

        Assert.Equal("Documento de entrada não encontrado.", ex.Message);
    }

    [Fact]
    public async Task Blocked_service_layer_write_refuses_before_the_taxplus()
    {
        var key = await SeedAsync();
        _serviceLayerOptions = new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_OUTRO", "manager", "senha",
            false, "SBO_TESTE");
        var blocked = _serviceLayerOptions.WriteBlockReason;
        Assert.NotNull(blocked);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(blocked, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
    }

    // ---------- TaxPlus rejeita ----------

    [Fact]
    public async Task Rejected_cancellation_event_keeps_the_document_intact()
    {
        var key = await SeedAsync();
        _api.Answer(() => _api.Document(TaxPlusStatus.Authorized,
            new TaxPlusHistoryEntry(4, "2", DateTime.Now.AddMinutes(5), null, null, "Rejeição: prazo de cancelamento superado")));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(SapSalesInvoiceCancelService.RejectedPrefix + "Rejeição: prazo de cancelamento superado", ex.Message);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Null(saved.NfeCancellationReason);
        Assert.Equal(DocEntry, saved.SapDocEntry);
        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    // ---------- SAP recusa a nota: a rodada tenta de novo ----------

    [Fact]
    public async Task Sap_refusing_the_note_leaves_the_nfe_cancelled_with_a_warning_and_the_round_retries()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseInvoiceWith = new DefaultException("Período contábil fechado");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "Período contábil fechado", ex.Message);
        var refused = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (refused.InvoiceStatus, refused.NfeStatus));
        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "Período contábil fechado", refused.SapPendingReason);
        Assert.Equal(_clock.GetLocalNow().DateTime, refused.SapPendingAt);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, refused.NfeStatusReason);
        Assert.Equal([key], await InScopeAsync(s => s.FindOpenRequestsAsync()));

        _serviceLayer.FailCancelPurchaseInvoiceWith = null;
        var round = await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: true));

        Assert.Equal(new SiagroCancellationContinuation(true, false), round);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseInvoices);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Null(saved.SapPendingReason);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.CanceledBy);
        Assert.Empty(await InScopeAsync(s => s.FindOpenRequestsAsync()));
        // O pedido da NF-e não foi repetido.
        Assert.Single(_api.CancellationRequests);
    }

    [Fact]
    public async Task Round_without_the_service_layer_only_follows_the_taxplus_step()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        await CancelAsync(key);
        _api.Answer(Cancelled);

        var round = await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: false));

        Assert.Equal(new SiagroCancellationContinuation(true, false), round);
        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, saved.NfeStatusReason);
    }

    // ---------- OPCH cancelada no SAP com o pedido em aberto (saída da espera) ----------

    [Fact]
    public async Task Waiting_request_with_the_opch_cancelled_in_sap_cancels_the_document_without_the_service_layer()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        var waiting = await CancelAsync(key);
        Assert.Equal(NfeStatus.Processing, waiting.NfeStatus);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, waiting.Reason);
        await MarkOpchCancelledAsync();

        var round = await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: true));

        Assert.True(round.HadOpenRequest);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    [Fact]
    public async Task Opch_of_another_branch_cancelled_in_sap_is_not_taken_as_the_counter_note()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        await CancelAsync(key);
        var note = await _sap.SapPurchaseInvoices.SingleAsync(n => n.DocEntry == DocEntry);
        note.Canceled = "Y";
        note.BPLId = 4;
        await _sap.SaveChangesAsync();

        await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: true));

        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(key)).InvoiceStatus);
    }

    // ---------- rodada da sincronização ----------

    /// <summary>A rodada da empresa (sem o cancelamento da venda: a continuação da compra não depende dele).</summary>
    private SapInvoiceSyncService Sync(bool withServiceLayer = true) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, new FakeSapFiscalDocumentSource(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), new InMemorySapInvoiceSyncLock(),
            serviceLayer: withServiceLayer ? _serviceLayer : null,
            requests: withServiceLayer
                ? new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext())
                : null,
            serviceLayerOptions: withServiceLayer ? _serviceLayerOptions : null);

    [Fact]
    public async Task Sync_round_retries_the_sap_note_refused_before()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseInvoiceWith = new DefaultException("Período contábil fechado");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));
        _serviceLayer.FailCancelPurchaseInvoiceWith = null;

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Sync_round_without_the_service_layer_leaves_the_sap_note_for_later()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseInvoiceWith = new DefaultException("Período contábil fechado");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));
        _serviceLayer.FailCancelPurchaseInvoiceWith = null;

        await Sync(withServiceLayer: false).ExecuteAsync(CancellationToken.None, force: true);

        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReloadAsync(key)).InvoiceStatus);
    }

    // ---------- "Atualizar situação" da contra-nota ----------

    private Task<Domain.Dtos.Sap.PurchaseInvoiceSapStatusDto> RefreshAsync(Guid key) =>
        new SapPurchaseInvoiceSyncService(new AppDbContext(TestDb.Options(_dbName)), new SapPurchaseInvoiceReader(_sap),
                _provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext(), new InMemorySapInvoiceSyncLock(),
                _clock, NullLogger<SapPurchaseInvoiceSyncService>.Instance,
                new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext()),
                _serviceLayer, _serviceLayerOptions)
            .RefreshOneAsync(key);

    [Fact]
    public async Task Refresh_continues_the_open_cancellation_and_cancels_the_sap_note()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseInvoiceWith = new DefaultException("Período contábil fechado");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));
        _serviceLayer.FailCancelPurchaseInvoiceWith = null;

        var status = await RefreshAsync(key);

        Assert.Equal(nameof(InvoiceStatus.Cancelled), status.InvoiceStatus);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled),
            ((await ReloadAsync(key)).InvoiceStatus, (await ReloadAsync(key)).NfeStatus));
    }

    [Fact]
    public async Task Refresh_with_the_cancellation_still_waiting_keeps_the_document_authorized()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        await CancelAsync(key);
        var queries = _api.DocumentQueries;

        await RefreshAsync(key);

        Assert.True(_api.DocumentQueries > queries); // o passo do TaxPlus foi consultado de novo
        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
    }

    // ---------- registro (porta do "Cancelar NF-e") ----------

    private sealed class RecordingCanceller : IPurchaseInvoiceNfeCanceller
    {
        public List<(Guid Key, string? Justification, string User)> Calls { get; } = [];

        public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName)
        {
            Calls.Add((key, justification, userName));
            return Task.FromResult(new NfeIssueOutcomeDto { NfeStatus = NfeStatus.Cancelled });
        }
    }

    [Fact]
    public async Task Controller_delegates_to_the_canceller_of_the_mode()
    {
        var canceller = new RecordingCanceller();
        var controller = new PurchaseInvoicesCancelNfeController(canceller)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var key = Guid.NewGuid();

        var result = await controller.PostAsync(new ODataActionParameters
        {
            ["Key"] = key, ["Justification"] = "Contra-nota emitida errada",
        });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal([(key, (string?)"Contra-nota emitida errada", "Unknown")], canceller.Calls);
    }

    [Fact]
    public async Task Unavailable_canceller_explains_how_to_cancel()
    {
        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            new UnavailablePurchaseInvoiceNfeCanceller().CancelAsync(Guid.NewGuid(), Justification, "tester"));

        Assert.Equal(UnavailableSalesInvoiceNfeCanceller.Message, ex.Message);
    }

    // ---------- Task 12: o caminho da SEFAZ não cancela a contra-nota que está no SAP ----------

    [Fact]
    public async Task Sefaz_path_refuses_the_counter_note_in_sap_and_the_opch_stays_live()
    {
        var key = await SeedAsync();
        await using var context = new AppDbContext(TestDb.Options(_dbName));
        var db = new UnitOfWork(context);
        var sefaz = new FakeNfeSefazClient();
        sefaz.CancelResponses.Enqueue(r => FakeNfeSefazClient.CancellationRegistered(r.AccessKey));

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            new SefazPurchaseInvoiceNfeCanceller(NfeCancelTestServices.PurchaseCancel(db, sefaz))
                .CancelAsync(key, Justification, "tester"));

        Assert.Equal(PurchaseInvoiceSapLock.CounterNoteInSapMessage, ex.Message);
        Assert.Empty(sefaz.CancelRequests);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal("N", (await _sap.SapPurchaseInvoices.AsNoTracking().SingleAsync(n => n.DocEntry == DocEntry)).Canceled);
    }
}
