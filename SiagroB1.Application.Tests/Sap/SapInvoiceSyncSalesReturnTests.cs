using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Sincronização da devolução de venda com a nota de crédito do SAP (GAC-1226 fatia 2, Task 13, spec §7.4): a rodada e o
/// "Atualizar situação" procuram a devolução em CreditNotes/ORIN, adotam a nota de crédito da NF-e própria, nunca tratam a
/// nota do cliente como NF-e própria. Cenário real: venda emitida pelo Siagro no SAP, recusa de carga em SAPB1 com o esboço
/// baseado 131500 (Task 10). Nada fala com SAP, Service Layer ou TaxPlus reais.
/// </summary>
public sealed class SapInvoiceSyncSalesReturnTests : IDisposable
{
    private const int BasedDraftEntry = 131500;
    private const int ExternalDraftEntry = 131600;
    private const int SaleDocEntry = 500;
    private const int CreditMemoEntry = 18785;
    private const int CustomerCreditMemoEntry = 18784;
    private const decimal Price = 2m; // preço da venda do NfeTestSeed
    private const decimal Returned = 10_000m;
    private const string ExternalReference = "XABCDEF12345";

    private NfeLoadRefusalScenario _s = null!;
    private readonly FakeSapServiceLayerClient _sap = new();
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly InMemorySapInvoiceSyncLock _lock = new();
    private readonly TimeProvider _clock = new FixedClock();
    private ServiceProvider _provider = null!;
    private SapDocumentRequestLog _log = null!;
    private SapErpDbContext _sapErp = null!;
    private int _nextEntry = BasedDraftEntry;

    private static readonly SapServiceLayerOptions Writable =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    public void Dispose()
    {
        _provider?.Dispose();
        _sapErp?.Dispose();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 5, 15, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>Add-on de mentira que registra toda pergunta, por tipo de documento.</summary>
    private sealed class CountingFiscal(bool perDocument = false) : ISapFiscalDocumentSource
    {
        public Dictionary<int, SapFiscalDocumentInfo> CreditMemos { get; } = [];
        public Dictionary<int, SapFiscalDocumentInfo> Invoices { get; } = [];
        public List<int> AskedInvoices { get; } = [];
        public List<int> AskedCreditMemos { get; } = [];
        public int Calls => AskedInvoices.Count + AskedCreditMemos.Count;

        public bool IsAvailable => true;
        public bool QueriesPerDocument => perDocument;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            AskedInvoices.AddRange(invoices.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                Invoices.Where(i => invoices.Any(r => r.DocEntry == i.Key)).ToDictionary(i => i.Key, i => i.Value));
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            AskedInvoices.AddRange(invoices.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                Invoices.Where(i => invoices.Any(r => r.DocEntry == i.Key))
                    .ToDictionary(i => i.Key, i => (IReadOnlyList<SapFiscalDocumentInfo>)[i.Value]));
        }

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
            IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default)
        {
            AskedCreditMemos.AddRange(creditMemos.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
                CreditMemos.Where(i => creditMemos.Any(r => r.DocEntry == i.Key)).ToDictionary(i => i.Key, i => i.Value));
        }
    }

    /// <summary>Saldo da carga e da recusa num instante: comparado inteiro, nunca campo a campo.</summary>
    private sealed record Snapshot(ShipmentLoadStatus LoadStatus, decimal Invoiced, decimal ReturnedToWarehouse,
        decimal Transshipped, decimal Available, int LiveReturns, ShipmentLoadRefusalStatus? Refusal);

    private async Task<Snapshot> SnapshotAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var load = await db.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == _s.Load.Key);
        var live = await db.SalesInvoices.AsNoTracking().CountAsync(i =>
            i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus != InvoiceStatus.Cancelled);
        var refusal = await db.ShipmentLoadRefusals.AsNoTracking().OrderBy(r => r.CreatedAt).Select(r => (ShipmentLoadRefusalStatus?)r.Status)
            .FirstOrDefaultAsync();
        return new Snapshot(load.Status, load.InvoicedQuantity, load.ReturnedToWarehouseQuantity, load.TransshippedQuantity,
            load.AvailableQuantity, live, refusal);
    }

    /// <summary>Saldo da carga logo depois da venda, antes da recusa.</summary>
    private Snapshot _afterSale = null!;

    /// <summary>Venda emitida pelo Siagro no SAP, recusada em parte: devolução Confirmada com o esboço baseado 131500.</summary>
    private async Task<SalesInvoice> RefusedReturnAsync(RefusalDestination destination = RefusalDestination.Rebilling)
    {
        _s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(_s, _s.SaleKeys.ToArray());
        _afterSale = await SnapshotAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_s.DatabaseName)));
        services.AddScoped(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddSingleton(_clock);
        services.AddSingleton<NfeNumberReservationService>(_emission);
        // O cancelamento do container de SAPB1: reabertura da recusa, reavaliação e esboço da substituta.
        services.AddScoped(sp =>
        {
            var uow = sp.GetRequiredService<UnitOfWork>();
            var draft = DraftService(uow);
            return NfeLoadRefusalTestSeed.CancelService(uow, NfeLoadRefusalTestSeed.Complete(uow),
                NfeLoadRefusalTestSeed.Reopen(uow, "SAPB1", erpDraft: draft), erpDraft: draft);
        });
        _provider = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());

        _sapErp = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = SaleDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = 30_000m, Price = Price,
        });
        await _sapErp.SaveChangesAsync();

        _sap.DraftFactory = d => new SapDocumentResult(_nextEntry++, null, d.DocumentLines.Sum(l => l.Quantity) * Price,
            null, null, d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());

        var request = new RefusalRequest(_s.Load.Key, _s.SaleKeys.Select(k => new RefusalLine(k, Returned)).ToList(),
            destination, destination == RefusalDestination.Rebilling ? null : NfeLoadRefusalTestSeed.DestinationWarehouse,
            "Recusado por umidade");
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService(_s.Db)).ExecuteAsync(request, "tester");

        var returned = await ReturnAsync();
        Assert.Equal(BasedDraftEntry, returned.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Null(returned.SapDocEntry);
        return returned;
    }

    private SapSalesInvoiceDraftService DraftService(IUnitOfWork db) =>
        new(db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _sap, _log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, draftKeyLookup: new SapInvoiceDraftKeyLookup(_sapErp),
            sapErp: _sapErp);

    private SapInvoiceSyncService Sync(ISapFiscalDocumentSource? fiscal = null) =>
        new(new AppDbContext(TestDb.Options(_s.DatabaseName)), _sapErp, fiscal ?? new CountingFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock, _sap, _log, Writable, new SapInvoiceDraftKeyLookup(_sapErp));

    private async Task<SalesInvoice> ReturnAsync(Guid? key = null)
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await db.SalesInvoices.AsNoTracking()
            .OrderBy(i => i.InvoiceNumber)
            .FirstAsync(i => i.InvoiceType == SalesInvoiceType.Return && (key == null || i.Key == key));
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await db.SapDocumentRequests.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private static SapDocumentResult OwnCreditMemo() => new(CreditMemoEntry, 7002, Returned * Price, 198240, "1", []);

    private static SapDocumentResult CustomerCreditMemo() =>
        new(CustomerCreditMemoEntry, 7001, Returned * Price, 175245, "7", []);

    /// <summary>
    /// "Informar Nota Fiscal" interrompido depois de trocar o esboço: o baseado saiu, o externo (referência "X") é o atual.
    /// </summary>
    private async Task SwapToExternalDraftAsync(Guid key)
    {
        _sap.DeletedDrafts.Add(BasedDraftEntry);
        var created = await _log.OpenAsync(key, SapRequestOperation.CreateDraft, ExternalReference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(created, SapRequestStatus.Succeeded, draftEntry: ExternalDraftEntry);
        await UpdateReturnAsync(key, r => r.SapDraftEntry = ExternalDraftEntry);
    }

    private async Task UpdateReturnAsync(Guid key, Action<SalesInvoice> change)
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var tracked = await db.SalesInvoices.SingleAsync(i => i.Key == key);
        change(tracked);
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- 2b: NF-e própria transmitida (adoção)

    [Fact]
    public async Task Transmitted_own_return_adopts_the_credit_memo_found_in_credit_notes_and_moves_nothing()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.Closed;
        _sap.CreditMemoByReference = OwnCreditMemo();
        // Uma nota de SAÍDA com a mesma referência nunca é a da devolução.
        _sap.InvoiceByReference = new SapDocumentResult(310099, 310099, 1m, 999, "9", []);

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(7002, saved.SapDocNum);
        Assert.Equal("000198240", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(0, _sap.InvoiceLookups);
        Assert.True(_sap.CreditMemoLookups > 0);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Credit_memo_found_only_by_the_orin_draft_key_is_adopted_and_an_oinv_with_that_draft_key_is_ignored()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.Closed;
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CreditMemoEntry, BasedDraftEntry, 1, Returned * Price,
            serial: 198240);
        _sapErp.SapInvoices.Add(new SapInvoice
        {
            DocEntry = 310099, DocNum = 310099, DraftKey = BasedDraftEntry, BPLId = 1, DocTotal = 1m, Canceled = "N",
        });
        await _sapErp.SaveChangesAsync();

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal("000198240", saved.TaxDocumentNumber);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(0, _sap.InvoiceLookups);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Reversal_credit_memo_is_never_adopted_as_the_return_note()
    {
        var ret = await RefusedReturnAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.Closed;
        // Só o estorno (CANCELED 'C') aponta para o esboço: não é a nota da devolução.
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, 18787, BasedDraftEntry, 1, Returned * Price,
            canceled: "C");

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(SapInvoiceSyncService.DraftClosedOutsideMessage, saved.SapCancelPendingReason);
    }

    // ---------------------------------------------------------------- 2a: NF-e própria ainda não transmitida

    [Fact]
    public async Task Untransmitted_return_with_its_draft_open_is_left_alone()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();
        var requests = (await RequestsAsync()).Count;

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(0, _sap.InvoiceLookups);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(requests, (await RequestsAsync()).Count);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Vanished_draft_of_a_return_flags_the_return_text_never_the_reverse_one()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.NotFound;

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapInvoiceSyncService.ReturnVanishedDraftMessage, saved.SapCancelPendingReason);
        Assert.DoesNotContain("estorne", saved.SapCancelPendingReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Return_draft_without_its_creation_request_is_not_checked_at_all()
    {
        var ret = await RefusedReturnAsync();
        await UpdateReturnAsync(ret.Key, r => r.SapDraftEntry = 131999); // nenhum pedido CreateDraft deste esboço
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CreditMemoEntry, 131999, 1, Returned * Price);

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
    }

    // ---------------------------------------------------------------- 2c: nota do cliente

    [Fact]
    public async Task Customer_note_booked_in_sap_but_not_saved_flags_inform_again_and_does_nothing_else()
    {
        var ret = await RefusedReturnAsync();
        await SwapToExternalDraftAsync(ret.Key);
        _sap.DraftStates[ExternalDraftEntry] = SapDraftState.Closed;
        _sap.CreditMemoByReference = CustomerCreditMemo();
        var before = await SnapshotAsync();
        var requests = (await RequestsAsync()).Count;
        var fiscal = new CountingFiscal(perDocument: true);

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(SapInvoiceSyncService.IncompleteCustomerNoteMessage, saved.SapCancelPendingReason);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Equal(0, fiscal.Calls);
        Assert.Equal(0, _sap.DraftStateLookups);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(requests, (await RequestsAsync()).Count);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Customer_note_draft_still_open_is_left_alone_without_draft_pendencies()
    {
        var ret = await RefusedReturnAsync();
        await SwapToExternalDraftAsync(ret.Key);
        _sap.DraftStates[ExternalDraftEntry] = SapDraftState.Closed; // nem "fechado fora" vale para o externo

        await Sync().ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(0, _sap.DraftStateLookups);
    }

    /// <summary>Nota do cliente já gravada (Task 12): a nota de crédito é a sequência externa, sem NF-e nossa.</summary>
    private async Task LinkCustomerNoteAsync(Guid key, bool informed, string? pending = null)
    {
        await SwapToExternalDraftAsync(key);
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CustomerCreditMemoEntry, ExternalDraftEntry, 1,
            Returned * Price, serial: 175245, seriesStr: "7");
        await UpdateReturnAsync(key, r =>
        {
            // BPLId do SAP é o Branch.Code em texto: o cenário usa "01", a nota de crédito "1".
            r.BranchCode = "1";
            r.SapDocEntry = CustomerCreditMemoEntry;
            r.SapDocNum = 7001;
            if (informed)
            {
                r.TaxDocumentNumber = "175245";
                r.TaxDocumentSeries = "007";
                r.ChaveNFe = "29261011222333000181550070001752451123456780";
                r.TaxDocumentIssueDate = new DateTime(2026, 10, 2);
                r.TaxDocumentIssuedByThirdParty = true;
            }

            r.SapCancelPending = pending is not null;
            r.SapCancelPendingReason = pending;
        });
    }

    [Fact]
    public async Task Informed_customer_note_never_queries_the_fiscal_source_and_clears_the_inform_again_pendency()
    {
        var ret = await RefusedReturnAsync();
        await LinkCustomerNoteAsync(ret.Key, informed: true, SapInvoiceSyncService.IncompleteCustomerNoteMessage);
        var before = await SnapshotAsync();
        var fiscal = new CountingFiscal();

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(0, fiscal.Calls);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Customer_note_credit_memo_stored_without_the_note_flags_inform_again()
    {
        var ret = await RefusedReturnAsync();
        await LinkCustomerNoteAsync(ret.Key, informed: false);
        var fiscal = new CountingFiscal();

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(0, fiscal.Calls);
        Assert.Equal(SapInvoiceSyncService.IncompleteCustomerNoteMessage, saved.SapCancelPendingReason);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
    }

    // ---------------------------------------------------------------- 2b: situação da NF-e da nota de crédito própria

    private const string CreditMemoKey = "35261111735975000265550010001982401540468919"; // NF 198240 série 1
    private const string Protocol = "135260000123456";

    /// <summary>Devolução já com a nota de crédito própria adotada (Transmitir): NF 198240 série 1, aguardando o add-on.</summary>
    private async Task LinkOwnCreditMemoAsync(Guid key, NfeStatus nfeStatus = NfeStatus.Processing,
        DateTime? authorizedAt = null, string? pending = null)
    {
        _sap.ConvertedDrafts.Add(BasedDraftEntry);
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CreditMemoEntry, BasedDraftEntry, 1, Returned * Price,
            serial: 198240);
        await UpdateReturnAsync(key, r =>
        {
            // BPLId do SAP é o Branch.Code em texto: o cenário usa "01", a nota de crédito "1".
            r.BranchCode = "1";
            r.SapDocEntry = CreditMemoEntry;
            r.SapDocNum = 7002;
            r.TaxDocumentNumber = "000198240";
            r.TaxDocumentSeries = "001";
            r.NfeStatus = nfeStatus;
            if (nfeStatus == NfeStatus.Authorized)
            {
                r.ChaveNFe = CreditMemoKey;
                r.NfeAuthorizedAt = authorizedAt;
            }

            r.SapCancelPending = pending is not null;
            r.SapCancelPendingReason = pending;
        });
    }

    [Fact]
    public async Task Authorized_credit_memo_stores_the_nfe_without_confirming_again_or_moving_balances()
    {
        var ret = await RefusedReturnAsync();
        await LinkOwnCreditMemoAsync(ret.Key);
        var before = await SnapshotAsync();
        var authorizedAt = new DateTime(2026, 10, 5, 9, 30, 0);
        var fiscal = new CountingFiscal();
        fiscal.CreditMemos[CreditMemoEntry] = new SapFiscalDocumentInfo(CreditMemoEntry, CreditMemoKey, true, false, Protocol,
            AuthorizedAt: authorizedAt, CompanyScoped: true);
        // Uma nota de SAÍDA com o mesmo DocEntry, autorizada, nunca vale para a devolução.
        fiscal.Invoices[CreditMemoEntry] = new SapFiscalDocumentInfo(CreditMemoEntry, "1".PadLeft(44, '9'), true, false, "999");

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(CreditMemoKey, saved.ChaveNFe);
        Assert.Equal(Protocol, saved.NfeProtocol);
        Assert.Equal(authorizedAt, saved.NfeAuthorizedAt);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal([CreditMemoEntry], fiscal.AskedCreditMemos);
        Assert.Empty(fiscal.AskedInvoices);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Rejected_credit_memo_keeps_the_return_confirmed_with_the_note_pending_and_the_reason()
    {
        var ret = await RefusedReturnAsync();
        await LinkOwnCreditMemoAsync(ret.Key);
        var before = await SnapshotAsync();
        const string reason = "Cód. 267 - Rejeição: Chave de Acesso referenciada inexistente [nRef: 1]";
        var fiscal = new CountingFiscal();
        fiscal.CreditMemos[CreditMemoEntry] = new SapFiscalDocumentInfo(CreditMemoEntry, CreditMemoKey, false, false, null,
            Rejected: true, StatusReason: reason, CompanyScoped: true);

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal(reason, saved.NfeStatusReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(SalesReturnTaxDocument.IsPending(saved));
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Credit_memo_cancelled_only_in_the_addon_flags_the_pendency_and_cancels_nothing()
    {
        var ret = await RefusedReturnAsync();
        await LinkOwnCreditMemoAsync(ret.Key, NfeStatus.Authorized, new DateTime(2026, 10, 4));
        var before = await SnapshotAsync();
        var fiscal = new CountingFiscal();
        fiscal.CreditMemos[CreditMemoEntry] = new SapFiscalDocumentInfo(CreditMemoEntry, CreditMemoKey, false, true, Protocol,
            CompanyScoped: true);

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(SapInvoiceSyncService.InvOneOnlyCancelledMessage, saved.SapCancelPendingReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Per_document_source_skips_a_credit_memo_authorized_beyond_the_window_and_keeps_its_pendency()
    {
        var ret = await RefusedReturnAsync();
        // Autorizada há 10 dias (janela de 7), com a pendência "cancelada só no add-on" de antes.
        await LinkOwnCreditMemoAsync(ret.Key, NfeStatus.Authorized, new DateTime(2026, 9, 25),
            SapInvoiceSyncService.InvOneOnlyCancelledMessage);
        var fiscal = new CountingFiscal(perDocument: true);
        fiscal.CreditMemos[CreditMemoEntry] = new SapFiscalDocumentInfo(CreditMemoEntry, CreditMemoKey, true, false, Protocol,
            CompanyScoped: true);

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        Assert.Equal(0, fiscal.Calls);
        // Não perguntada ≠ "o add-on deixou de indicar cancelada": a pendência fica.
        Assert.Equal(SapInvoiceSyncService.InvOneOnlyCancelledMessage, (await ReturnAsync(ret.Key)).SapCancelPendingReason);

        // O "Atualizar situação" pergunta sem a janela; respondida sem cancelamento, a pendência sai.
        await Sync(fiscal).RefreshOneAsync(ret.Key);

        Assert.Equal([CreditMemoEntry], fiscal.AskedCreditMemos);
        Assert.False((await ReturnAsync(ret.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Per_document_source_asks_a_credit_memo_still_waiting_for_the_addon()
    {
        var ret = await RefusedReturnAsync();
        await LinkOwnCreditMemoAsync(ret.Key);
        var fiscal = new CountingFiscal(perDocument: true);

        await Sync(fiscal).ExecuteAsync(CancellationToken.None);

        Assert.Equal([CreditMemoEntry], fiscal.AskedCreditMemos);
        Assert.Empty(fiscal.AskedInvoices);
    }

    // ---------------------------------------------------------------- "Atualizar situação"

    [Fact]
    public async Task Refresh_on_a_transmitted_return_adopts_its_credit_memo_like_the_round()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.Closed;
        _sap.CreditMemoByReference = OwnCreditMemo();

        var outcome = await Sync().RefreshOneAsync(ret.Key);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(0, _sap.InvoiceLookups);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Refresh_on_an_informed_customer_note_never_queries_the_fiscal_source()
    {
        var ret = await RefusedReturnAsync();
        await LinkCustomerNoteAsync(ret.Key, informed: true);
        var fiscal = new CountingFiscal();

        await Sync(fiscal).RefreshOneAsync(ret.Key);

        Assert.Equal(0, fiscal.Calls);
        var saved = await ReturnAsync(ret.Key);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
    }
}
