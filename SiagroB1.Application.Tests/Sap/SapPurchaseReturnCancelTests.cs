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

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 5 (Task 11, spec §6.6): "Cancelar NF-e" da devolução de compra emitida pelo SAP — pedido ao TaxPlus no
/// lote 19, a nota de crédito no SAP (<c>PurchaseCreditNotes(n)/Cancel</c>) e só então o documento no Siagro pelo caminho
/// pós-NF-e. A mesma máquina e o mesmo serviço da contra-nota. Nada aqui fala com o SAP nem com o TaxPlus.
/// </summary>
public class SapPurchaseReturnCancelTests
{
    private const int DocEntry = 1687;
    private const int OriginDocEntry = 139151;
    private const string AccessKey = "35261212345678000199550010001982571000000019";
    private const string Justification = "Devolução emitida com o peso errado";
    private const string CancellationProtocol = "135260000999999";
    private const string Supplier = "F008055";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SapErpDbContext _sap = SapLookupTestContext.Create();
    private readonly ServiceProvider _provider;
    private readonly FakeTaxPlusApiClient _api =
        new("93", "12345678000199", "93" + "19" + DocEntry, DocEntry, AccessKey, "198257", Supplier);
    private readonly FakeSapServiceLayerClient _serviceLayer = new();
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.Now);

    private readonly SapServiceLayerOptions _serviceLayerOptions = new("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager",
        "senha", false, "SBO_TESTE");

    public SapPurchaseReturnCancelTests()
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
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapPurchaseInvoiceCancelService>(sp,
            new Func<TimeSpan, CancellationToken, Task>((_, _) => Task.CompletedTask)));
        _provider = services.BuildServiceProvider();
    }

    private TaxPlusDocument Cancelled() => _api.Document(10,
        new TaxPlusHistoryEntry(10, "2", DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(1), CancellationProtocol,
            "Cód. 135 - Evento registrado e vinculado a NF-e"));

    private TaxPlusDocument Requested() => _api.Document(TaxPlusStatus.CancellationRequested);

    /// <summary>
    /// Devolução de compra emitida pelo SAP, Confirmada, NF-e autorizada, ORPC 1687 viva (filial 3), baseada na OPCH 139151
    /// do Terceiro de origem.
    /// </summary>
    private async Task<Guid> SeedAsync(Action<PurchaseInvoice>? adjust = null)
    {
        await using var context = new AppDbContext(TestDb.Options(_dbName));
        var origin = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "3", CardCode = Supplier, CardName = "FORNECEDOR TESTE",
            InvoiceNumber = "DE000020", IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = OriginDocEntry,
            TaxDocumentNumber = "000198255", IssueDate = new DateTime(2026, 12, 2), PostingDate = new DateTime(2026, 12, 2),
        };
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "3", CardCode = Supplier, CardName = "FORNECEDOR TESTE",
            InvoiceNumber = "DE000025", IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Return,
            IsNfeReturn = true, PurchaseInvoiceOriginKey = origin.Key, TaxDocumentKind = TaxDocumentKind.Nfe,
            InvoiceStatus = InvoiceStatus.Confirmed, NfeStatus = NfeStatus.Authorized,
            NfeStatusReason = SapInvoiceSyncService.AuthorizedReason, NfeProtocol = "135260000123457",
            NfeAuthorizedAt = new DateTime(2026, 12, 3, 9, 0, 0), ChaveNFe = AccessKey, TaxDocumentNumber = "000198257",
            TaxDocumentSeries = "001", SapDraftEntry = 131600, SapDocEntry = DocEntry, SapDocNum = 1687,
            IssueDate = new DateTime(2026, 12, 3), PostingDate = new DateTime(2026, 12, 3),
        };
        adjust?.Invoke(invoice);
        context.PurchaseInvoices.AddRange(origin, invoice);
        context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = "12345678000199" });
        await context.SaveChangesAsync();

        _sap.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote
        {
            DocEntry = DocEntry, DocNum = 1687, CardCode = Supplier, Serial = 198257, SeriesStr = "1", BPLId = 3,
            Canceled = "N", DocDate = new DateTime(2026, 12, 3), BaseType = 18, BaseEntry = OriginDocEntry,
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

    // ---------- caminho feliz ----------

    [Fact]
    public async Task Authorized_return_is_cancelled_at_taxplus_then_the_orpc_in_sap_then_in_siagro()
    {
        var key = await SeedAsync();
        _api.Answer(Requested, Cancelled);
        _emission.NonReentrant = true;

        var outcome = await CancelAsync(key);

        Assert.Equal([(_api.BatchId, Justification)], _api.CancellationRequests);
        Assert.Equal("93191687", _api.BatchId);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseCreditNotes);
        Assert.Empty(_serviceLayer.CancelledPurchaseInvoices);
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (outcome.NfeStatus, outcome.InvoiceStatus));
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(CancellationProtocol, saved.NfeCancellationProtocol);
        Assert.Equal("tester", saved.CanceledBy);
        Assert.Equal(0, _emission.ReentrantRefusals);
        var cancelNfe = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal((SapRequestStatus.Succeeded, SapRequestDocumentType.PurchaseReturn), (cancelNfe.Status, cancelNfe.DocumentType));
        var cancelInvoice = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal((SapRequestStatus.Succeeded, SapRequestDocumentType.PurchaseReturn),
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

    public static TheoryData<string, Action<PurchaseInvoice>> NotSapReturns => new()
    {
        { "terceiro", i => i.IssuerType = DocumentIssuerType.ThirdParty },
        { "devolução que não é de NF-e própria", i => i.IsNfeReturn = false },
    };

    [Theory]
    [MemberData(nameof(NotSapReturns))]
    public async Task Return_that_is_not_issued_by_sap_is_refused_with_the_new_text(string _, Action<PurchaseInvoice> adjust)
    {
        var key = await SeedAsync(adjust);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal("Em SAPB1 só a NF-e da contra-nota e da devolução de compra emitidas pelo SAP é cancelada pelo Siagro.",
            ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
    }

    /// <summary>Revisão final, item 1: a devolução ainda não emitida pelo SAP é recusada com texto de devolução.</summary>
    [Fact]
    public async Task Return_not_yet_in_sap_is_refused_with_the_return_text()
    {
        var key = await SeedAsync(i => i.SapDocEntry = null);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal("A devolução ainda não foi emitida pelo SAP: não há NF-e da devolução para cancelar.", ex.Message);
        Assert.Equal(SapPurchaseInvoiceCancelService.ReturnNotInSapMessage, ex.Message);
        Assert.Equal(0, _api.DocumentQueries);
    }

    // ---------- SAP recusa a ORPC: o documento não é cancelado com a nota viva ----------

    [Fact]
    public async Task Sap_refusing_the_orpc_keeps_the_return_and_the_round_continues_it()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseCreditNoteWith = new DefaultException("Período contábil fechado");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));

        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "Período contábil fechado", ex.Message);
        var refused = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (refused.InvoiceStatus, refused.NfeStatus));
        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "Período contábil fechado", refused.SapPendingReason);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, refused.NfeStatusReason);
        Assert.Equal([key], await InScopeAsync(s => s.FindOpenRequestsAsync()));

        _serviceLayer.FailCancelPurchaseCreditNoteWith = null;
        var round = await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: true));

        Assert.Equal(new SiagroCancellationContinuation(true, false), round);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseCreditNotes);
        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Null(saved.SapPendingReason);
        Assert.Empty(await InScopeAsync(s => s.FindOpenRequestsAsync()));
        Assert.Single(_api.CancellationRequests);
    }

    [Fact]
    public async Task Waiting_request_with_the_orpc_cancelled_in_sap_cancels_the_return_without_the_service_layer()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        await CancelAsync(key);
        (await _sap.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == DocEntry)).Canceled = "Y";
        await _sap.SaveChangesAsync();

        var round = await InScopeAsync(s => s.ContinueInRoundAsync(key, callSap: true));

        Assert.True(round.HadOpenRequest);
        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(key)).InvoiceStatus);
        Assert.Empty(_serviceLayer.CancelledPurchaseCreditNotes);
    }

    // ---------- retorno da NF-e (aplicador) e "Atualizar situação" com o pedido em aberto ----------

    /// <summary>
    /// Carregado da Task 8: com "Cancelar NF-e" em aberto (pedido CancelNfe do tipo PurchaseReturn), o aplicador não segue
    /// o cancelamento visto no SAP: quem conclui é a continuação do pedido.
    /// </summary>
    [Fact]
    public async Task Applier_leaves_the_return_with_an_open_cancellation_to_the_continuation()
    {
        var key = await SeedAsync();
        _api.Answer(Requested);
        await CancelAsync(key);
        (await _sap.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == DocEntry)).Canceled = "Y";
        await _sap.SaveChangesAsync();

        using (var scope = _provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SapCounterNoteStatusApplier>()
                .ApplyAsync(await ReloadAsync(key), heldLock: true);

        var saved = await ReloadAsync(key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
    }

    /// <summary>Carregado da Task 10: "Atualizar situação" continua o cancelamento em aberto da devolução.</summary>
    [Fact]
    public async Task Refresh_continues_the_open_return_cancellation_and_cancels_the_orpc()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseCreditNoteWith = new DefaultException("Período contábil fechado");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));
        _serviceLayer.FailCancelPurchaseCreditNoteWith = null;

        var status = await new SapPurchaseInvoiceSyncService(new AppDbContext(TestDb.Options(_dbName)),
                new SapPurchaseInvoiceReader(_sap), _provider.GetRequiredService<IServiceScopeFactory>(),
                new FakeCompanyContext(), new InMemorySapInvoiceSyncLock(), _clock,
                NullLogger<SapPurchaseInvoiceSyncService>.Instance,
                new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext()),
                _serviceLayer, _serviceLayerOptions)
            .RefreshOneAsync(key);

        Assert.Equal(nameof(InvoiceStatus.Cancelled), status.InvoiceStatus);
        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseCreditNotes);
        Assert.Equal(NfeStatus.Cancelled, (await ReloadAsync(key)).NfeStatus);
    }

    /// <summary>A rodada da empresa continua a devolução cuja ORPC o SAP recusou antes.</summary>
    [Fact]
    public async Task Sync_round_retries_the_orpc_refused_before()
    {
        var key = await SeedAsync();
        _api.Answer(Cancelled);
        _serviceLayer.FailCancelPurchaseCreditNoteWith = new DefaultException("Período contábil fechado");
        await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(key));
        _serviceLayer.FailCancelPurchaseCreditNoteWith = null;

        await new SapInvoiceSyncService(new AppDbContext(TestDb.Options(_dbName)), _sap, new FakeSapFiscalDocumentSource(),
                _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
                new FakeCompanyContext(), new InMemorySapInvoiceSyncLock(), serviceLayer: _serviceLayer,
                requests: new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext()),
                serviceLayerOptions: _serviceLayerOptions)
            .ExecuteAsync(CancellationToken.None, force: true);

        Assert.Equal([DocEntry], _serviceLayer.CancelledPurchaseCreditNotes);
        Assert.Equal(InvoiceStatus.Cancelled, (await ReloadAsync(key)).InvoiceStatus);
    }
}
