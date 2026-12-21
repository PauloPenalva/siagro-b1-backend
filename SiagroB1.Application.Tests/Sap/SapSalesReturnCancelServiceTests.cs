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
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Cancelar" pelo Siagro da devolução de venda com NF-e própria autorizada em SAPB1 (GAC-1226 fatia 2, Task 14, spec
/// §7.4/§7.5): a mesma máquina da venda (<see cref="SapSalesInvoiceCancelService"/>) — pedido ao TaxPlus no lote da nota
/// de crédito (tipo 14), espera pela SEFAZ, <c>CreditNotes(n)/Cancel</c> e só então o documento, pelo caminho que a
/// sincronização usa para a nota de crédito cancelada no SAP (NF-e cancelada + cancelamento pós-NF-e, que reabre a recusa).
/// Cenário real: venda emitida pelo Siagro no SAP, recusa de carga em SAPB1 com o esboço baseado 131500 e a nota de
/// crédito 18785 adotada e autorizada. Nada fala com SAP, Service Layer ou TaxPlus reais.
/// </summary>
public sealed class SapSalesReturnCancelServiceTests : IDisposable
{
    private const int BasedDraftEntry = 131500;
    private const int ExternalDraftEntry = 131600;
    private const int SaleDocEntry = 500;
    private const int CreditMemoEntry = 18785;
    private const int CustomerCreditMemoEntry = 18784;
    private const decimal Price = 2m; // preço da venda do NfeTestSeed
    private const decimal Returned = 10_000m;
    private const string ExternalReference = "XABCDEF12345";
    private const string CreditMemoKey = "35261111735975000265550010001982401540468919"; // NF 198240 série 1
    private const string BatchId = "93" + "14" + "18785";
    private const string Justification = "Devolução registrada por engano pelo faturamento";
    private const string CancellationProtocol = "135260000999999";

    private const string CustomerNoteMessage =
        "Esta devolução tem a nota emitida pelo cliente: cancele a nota de crédito no SAP e o Siagro acompanha.";

    private NfeLoadRefusalScenario _s = null!;
    private readonly FakeSapServiceLayerClient _sap = new();
    private readonly FakeNfeNumberReservationService _emission = new();
    private readonly InMemorySapInvoiceSyncLock _lock = new();
    private readonly FakeTaxPlusApi _api = new();
    private readonly List<TimeSpan> _delays = [];

    /// <summary>Relógio do cancelamento: o "agora" real, a mesma base do <c>CreatedAt</c> dos pedidos.</summary>
    private readonly ManualTimeProvider _cancelClock = new(DateTimeOffset.Now);

    /// <summary>Relógio da rodada (janela da fonte por nota).</summary>
    private readonly TimeProvider _syncClock = new FixedClock();

    private SapServiceLayerOptions _options =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    private ServiceProvider _provider = null!;
    private SapDocumentRequestLog _log = null!;
    private SapErpDbContext _sapErp = null!;
    private int _nextEntry = BasedDraftEntry;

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

    /// <summary>
    /// TaxPlus de mentira da nota de crédito: uma entidade emissora (CNPJ da chave), lote "93" + 14 + DocEntry. As
    /// consultas depois do pedido devolvem, em ordem, as situações programadas (a última se repete). Qualquer lote de
    /// tipo 13 é registrado: a devolução nunca pode ser procurada como nota de saída.
    /// </summary>
    private sealed class FakeTaxPlusApi : ITaxPlusApiClient
    {
        private readonly Queue<Func<TaxPlusDocument>> _answers = new();
        private Func<TaxPlusDocument>? _last;

        public string? CardCode { get; set; }
        public List<(string BatchId, string Reason)> CancellationRequests { get; } = [];
        public List<string> QueriedBatches { get; } = [];
        public int DocumentQueries => QueriedBatches.Count;

        public void Answer(params Func<TaxPlusDocument>[] answers)
        {
            foreach (var answer in answers) _answers.Enqueue(answer);
        }

        public TaxPlusDocument Doc(int statusId, params TaxPlusHistoryEntry[] history) =>
            new(BatchId, statusId, CreditMemoEntry, CreditMemoKey, "198240", "1", CardCode, history);

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", "11735975000265", "Filial")]);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            QueriedBatches.Add(batchId);
            if (batchId != BatchId) return Task.FromResult<TaxPlusDocument?>(null);
            if (CancellationRequests.Count == 0) return Task.FromResult<TaxPlusDocument?>(Doc(4));
            if (_answers.Count > 0) _last = _answers.Dequeue();
            return Task.FromResult<TaxPlusDocument?>(_last is null ? Doc(4) : _last());
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default)
        {
            CancellationRequests.Add((batchId, reason));
            return Task.CompletedTask;
        }
    }

    private static TaxPlusHistoryEntry CancelledEntry() =>
        new(10, "2", new DateTime(2026, 11, 30, 9, 0, 1), new DateTime(2026, 11, 30, 9, 0, 3), CancellationProtocol,
            "Cód. 135 - Evento registrado e vinculado a NF-e");

    private TaxPlusDocument Cancelled() => _api.Doc(10, CancelledEntry());

    private TaxPlusDocument Requested() => _api.Doc(8);

    // ---------------------------------------------------------------- saldos

    /// <summary>Carga, venda de origem, romaneios, recusa e devoluções vivas num instante: comparado inteiro.</summary>
    private sealed record Snapshot(ShipmentLoadStatus LoadStatus, decimal Invoiced, decimal Available,
        decimal ReturnedToWarehouse, decimal Transshipped, decimal OriginReturned, InvoiceStatus? OriginStatus,
        string StorageTransactions, ShipmentLoadRefusalStatus? Refusal, int LiveReturns, decimal LiveReturnedQuantity);

    private async Task<Snapshot> SnapshotAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var load = await db.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == _s.Load.Key);
        var origin = await db.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == _s.SaleKeys[0]);
        var originReturned = await db.SalesInvoicesItems.AsNoTracking()
            .Where(i => _s.SaleKeys.Contains(i.SalesInvoiceKey!.Value)).SumAsync(i => i.ReturnedQuantity);
        var entries = (await db.StorageTransactions.AsNoTracking().ToListAsync())
            .Select(t => $"{t.TransactionType}/{t.TransactionStatus}/{t.NetWeight:0.###}")
            .Order()
            .ToList();
        var refusal = await db.ShipmentLoadRefusals.AsNoTracking().OrderBy(r => r.CreatedAt)
            .Select(r => (ShipmentLoadRefusalStatus?)r.Status).FirstOrDefaultAsync();
        var live = await db.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .ToListAsync();
        return new Snapshot(load.Status, load.InvoicedQuantity, load.AvailableQuantity, load.ReturnedToWarehouseQuantity,
            load.TransshippedQuantity, originReturned, origin.InvoiceStatus, string.Join(" | ", entries), refusal,
            live.Count, live.SelectMany(i => i.Items).Sum(i => i.Quantity));
    }

    /// <summary>Saldos logo depois da venda, antes da recusa.</summary>
    private Snapshot _beforeRefusal = null!;

    // ---------------------------------------------------------------- cenário

    /// <summary>Venda emitida pelo Siagro no SAP, recusada em parte: devolução Confirmada com o esboço baseado 131500.</summary>
    private async Task<SalesInvoice> RefusedReturnAsync(RefusalDestination destination = RefusalDestination.Rebilling)
    {
        _s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(_s, _s.SaleKeys.ToArray());
        _beforeRefusal = await SnapshotAsync();

        _sapErp = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = SaleDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = 30_000m, Price = Price,
        });
        await _sapErp.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_s.DatabaseName)));
        services.AddScoped(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddSingleton<TimeProvider>(_cancelClock);
        services.AddSingleton<NfeNumberReservationService>(_emission);
        services.AddSingleton(_sapErp);
        services.AddSingleton<ITaxPlusApiClient>(_api);
        services.AddSingleton<TaxPlusBatchResolver>();
        services.AddScoped<TaxPlusInvoiceProbeBuilder>();
        services.AddScoped<TaxPlusSalesInvoiceLocator>();
        services.AddTransient(_ => _options);
        services.AddSingleton<ISapServiceLayerClient>(_sap);
        services.AddScoped(sp => new SapDocumentRequestLog(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
        // O cancelamento do container de SAPB1: reabertura da recusa, reavaliação e esboço da substituta.
        services.AddScoped(sp =>
        {
            var uow = sp.GetRequiredService<UnitOfWork>();
            var draft = DraftService(uow);
            return NfeLoadRefusalTestSeed.CancelService(uow, NfeLoadRefusalTestSeed.Complete(uow),
                NfeLoadRefusalTestSeed.Reopen(uow, "SAPB1", erpDraft: draft), erpDraft: draft,
                transaction: _realRollback ? new SnapshotRollbackUnitOfWork(uow, RollbackPointAsync) : null);
        });
        // Intervalo da espera pela SEFAZ: registrado, nunca esperado.
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapSalesInvoiceCancelService>(sp,
            new Func<TimeSpan, CancellationToken, Task>((wait, _) =>
            {
                _delays.Add(wait);
                return Task.CompletedTask;
            })));
        _provider = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());

        _sap.DraftFactory = d => new SapDocumentResult(_nextEntry++, null, d.DocumentLines.Sum(l => l.Quantity) * Price,
            null, null, d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());

        var request = new RefusalRequest(_s.Load.Key, _s.SaleKeys.Select(k => new RefusalLine(k, Returned)).ToList(),
            destination, destination == RefusalDestination.Rebilling ? null : NfeLoadRefusalTestSeed.DestinationWarehouse,
            "Recusado por umidade");
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService(_s.Db)).ExecuteAsync(request, "tester");

        var returned = await ReturnAsync();
        Assert.Equal(BasedDraftEntry, returned.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        _api.CardCode = returned.CardCode;
        return returned;
    }

    /// <summary>Devolução transmitida: nota de crédito 18785 (NF 198240 série 1) adotada e com a NF-e autorizada.</summary>
    private async Task<SalesInvoice> AuthorizedReturnAsync(RefusalDestination destination = RefusalDestination.Rebilling)
    {
        var ret = await RefusedReturnAsync(destination);
        _sap.ConvertedDrafts.Add(BasedDraftEntry);
        _sapErp.SapCreditMemos.Add(new SapCreditMemo
        {
            DocEntry = CreditMemoEntry, DocNum = 7002, DraftKey = BasedDraftEntry, BPLId = 1, DocTotal = Returned * Price,
            Serial = 198240, SeriesStr = "1", Canceled = "N", CardCode = ret.CardCode,
        });
        await _sapErp.SaveChangesAsync();
        await UpdateReturnAsync(ret.Key, r =>
        {
            // BPLId do SAP é o Branch.Code em texto: o cenário usa "01", a nota de crédito "1".
            r.BranchCode = "1";
            r.SapDocEntry = CreditMemoEntry;
            r.SapDocNum = 7002;
            r.TaxDocumentNumber = "000198240";
            r.TaxDocumentSeries = "001";
            r.NfeStatus = NfeStatus.Authorized;
            r.NfeStatusReason = SapInvoiceSyncService.AuthorizedReason;
            r.ChaveNFe = CreditMemoKey;
            r.NfeProtocol = "135260000123456";
            r.NfeAuthorizedAt = new DateTime(2026, 10, 4, 9, 30, 0);
        });
        return await ReturnAsync(ret.Key);
    }

    /// <summary>Nota do cliente lançada no SAP (Task 12): esboço externo "X" e a nota de crédito da sequência externa.</summary>
    private async Task LinkCustomerNoteAsync(Guid key, bool informed)
    {
        _sap.DeletedDrafts.Add(BasedDraftEntry);
        var created = await _log.OpenAsync(key, SapRequestOperation.CreateDraft, ExternalReference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(created, SapRequestStatus.Succeeded, draftEntry: ExternalDraftEntry);
        await SapDraftKeyTestSupport.AddCreditMemoAsync(_sapErp, CustomerCreditMemoEntry, ExternalDraftEntry, 1,
            Returned * Price, serial: 175245, seriesStr: "7");
        await UpdateReturnAsync(key, r =>
        {
            r.BranchCode = "1";
            r.SapDraftEntry = ExternalDraftEntry;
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
        });
    }

    private SapSalesInvoiceDraftService DraftService(IUnitOfWork db) =>
        new(db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _sap, _log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, draftKeyLookup: new SapInvoiceDraftKeyLookup(_sapErp),
            sapErp: _sapErp);

    private SapInvoiceSyncService Sync() =>
        new(new AppDbContext(TestDb.Options(_s.DatabaseName)), _sapErp, new SilentFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), _syncClock, NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), _lock, _sap, _log, _options, new SapInvoiceDraftKeyLookup(_sapErp),
            siagroCancel: _provider.CreateScope().ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>());

    /// <summary>Add-on sem resposta para nenhuma nota: a rodada não mexe na NF-e por ele.</summary>
    private sealed class SilentFiscal : ISapFiscalDocumentSource
    {
        public bool IsAvailable => true;
        public bool QueriesPerDocument => false;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                new Dictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>());

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
            IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());
    }

    private async Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification = Justification)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>()
            .CancelAsync(key, justification, "tester");
    }

    private async Task<bool> ContinueAsync(Guid key)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>().ContinueAsync(key);
    }

    private async Task<SalesInvoice> ReturnAsync(Guid? key = null)
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await db.SalesInvoices.AsNoTracking()
            .OrderBy(i => i.InvoiceNumber)
            .FirstAsync(i => i.InvoiceType == SalesInvoiceType.Return && (key == null || i.Key == key));
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync(SapRequestOperation operation)
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await db.SapDocumentRequests.AsNoTracking().Where(r => r.Operation == operation)
            .OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task UpdateReturnAsync(Guid key, Action<SalesInvoice> change)
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var tracked = await db.SalesInvoices.SingleAsync(i => i.Key == key);
        change(tracked);
        await db.SaveChangesAsync();
    }

    private async Task MarkCreditMemoCancelledInSapAsync(int docEntry)
    {
        var row = await _sapErp.SapCreditMemos.SingleAsync(c => c.DocEntry == docEntry);
        row.Canceled = "Y";
        await _sapErp.SaveChangesAsync();
    }

    /// <summary>Nada foi pedido a ninguém: nem ao TaxPlus, nem ao SAP, nem gravado como pedido.</summary>
    private async Task AssertNothingCalledAsync()
    {
        Assert.Equal(0, _api.DocumentQueries);
        Assert.Empty(_api.CancellationRequests);
        Assert.Empty(_sap.CancelledCreditMemos);
        Assert.Empty(_sap.CancelledInvoices);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
    }

    // ---------------------------------------------------------------- caminho feliz

    [Fact]
    public async Task Happy_path_cancels_the_nfe_then_the_credit_memo_once_then_the_return_undoing_the_refusal()
    {
        var ret = await AuthorizedReturnAsync();
        var afterRefusal = await SnapshotAsync();
        Assert.NotEqual(_beforeRefusal, afterRefusal);
        _api.Answer(Requested, Cancelled);

        var outcome = await CancelAsync(ret.Key);

        // Lote da nota de crédito (tipo 14); nenhum lote de nota de saída perguntado.
        Assert.Equal([(BatchId, Justification)], _api.CancellationRequests);
        Assert.All(_api.QueriedBatches, b => Assert.Equal(BatchId, b));
        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        Assert.Empty(_sap.CancelledInvoices);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(SapSalesInvoiceCancelService.CancelledReason, saved.NfeStatusReason);
        Assert.Equal(CancellationProtocol, saved.NfeCancellationProtocol);
        Assert.Equal("tester", saved.CanceledBy);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(NfeStatus.Cancelled, outcome.NfeStatus);
        Assert.Equal(InvoiceStatus.Cancelled, outcome.InvoiceStatus);

        // A recusa de refaturamento se desfaz: tudo volta ao que era antes dela, uma vez só.
        var after = await SnapshotAsync();
        Assert.Equal(_beforeRefusal with { Refusal = ShipmentLoadRefusalStatus.Cancelled }, after);

        // Pedidos com o tipo da devolução, um de cada.
        var nfe = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestDocumentType.SalesReturn, nfe.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, nfe.Status);
        var credit = Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        Assert.Equal(SapRequestDocumentType.SalesReturn, credit.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, credit.Status);
        Assert.Equal(CreditMemoEntry, credit.SapDocEntry);
    }

    [Fact]
    public async Task Cancel_with_the_physical_already_moved_keeps_the_effects_and_replaces_the_return_with_its_own_draft()
    {
        var ret = await AuthorizedReturnAsync(RefusalDestination.Transshipment);
        var afterRefusal = await SnapshotAsync();
        _api.Answer(Cancelled);

        await CancelAsync(ret.Key);

        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var returns = await db.SalesInvoices.AsNoTracking().Where(i => i.InvoiceType == SalesInvoiceType.Return).ToListAsync();
        Assert.Equal(InvoiceStatus.Cancelled, returns.Single(r => r.Key == ret.Key).InvoiceStatus);
        var replacement = returns.Single(r => r.Key != ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, replacement.InvoiceStatus);
        Assert.True(SalesReturnTaxDocument.IsPending(replacement));
        Assert.Equal(BasedDraftEntry + 1, replacement.SapDraftEntry);
        Assert.Null(replacement.SapDocEntry);
        // Efeitos mantidos: os saldos ficam exatamente como depois da recusa (nada volta duas vezes).
        Assert.Equal(afterRefusal, await SnapshotAsync());
    }

    /// <summary>Com <c>true</c>, a transação do cancelamento do documento desfaz de verdade o que gravou (ver
    /// <see cref="SnapshotRollbackUnitOfWork"/>).</summary>
    private bool _realRollback;

    /// <summary>
    /// O InMemory ignora transação: o que o cancelamento gravou antes da falha ficaria. Este é o rollback do SQL Server
    /// para os testes: no Begin guarda as linhas de todas as tabelas; no Rollback devolve o banco a elas (linhas novas saem,
    /// linhas alteradas voltam). Os pedidos ao SAP ficam de fora — gravam por escopo próprio e sobrevivem ao rollback.
    /// </summary>
    private sealed class SnapshotRollbackUnitOfWork(UnitOfWork inner, Func<Task<Func<Task>>> rollbackPoint) : IUnitOfWork
    {
        private Func<Task>? _restore;
        public AppDbContext Context => inner.Context;

        public async Task BeginTransactionAsync()
        {
            _restore = await rollbackPoint();
            await inner.BeginTransactionAsync();
        }

        public Task CommitAsync() => inner.CommitAsync();

        public async Task RollbackAsync()
        {
            await inner.RollbackAsync();
            if (_restore is not null) await _restore();
        }

        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }

    private async Task<Func<Task>> RollbackPointAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var saved = new List<(Microsoft.EntityFrameworkCore.Metadata.IEntityType Type, List<object> Rows)>();
        foreach (var type in db.Model.GetEntityTypes().Where(t => !t.IsOwned() && t.BaseType is null && !t.HasSharedClrType
                                                                 && t.ClrType != typeof(SapDocumentRequest)))
            saved.Add((type, await RowsAsync(db, type.ClrType)));

        return async () =>
        {
            await using var restore = new AppDbContext(TestDb.Options(_s.DatabaseName));
            foreach (var (type, rows) in saved)
            {
                var key = type.FindPrimaryKey()!.Properties;
                object[] KeyOf(object row) => key.Select(p => p.PropertyInfo!.GetValue(row)!).ToArray();
                var before = rows.ToDictionary(r => string.Join("|", KeyOf(r)));
                foreach (var current in await RowsAsync(restore, type.ClrType, tracked: true))
                {
                    if (before.TryGetValue(string.Join("|", KeyOf(current)), out var original))
                        restore.Entry(current).CurrentValues.SetValues(original);
                    else
                        restore.Remove(current);
                }
            }

            await restore.SaveChangesAsync();
        };
    }

    private static async Task<List<object>> RowsAsync(AppDbContext db, Type clrType, bool tracked = false)
    {
        var set = (IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(clrType).Invoke(db, null)!;
        return tracked ? await set.ToListAsync() : await set.AsNoTracking().ToListAsync();
    }

    /// <summary>
    /// Revisão final B-I3 (decisão D3): o passo final, DEPOIS de o SAP já ter cancelado a nota de crédito, cria o esboço da
    /// substituta; a falha dessa criação desfaz o cancelamento do documento e vira pendência — sem cancelar a nota de
    /// crédito de novo. A nova tentativa conclui com o mesmo retrato do caminho feliz e a nota cancelada uma vez só.
    /// </summary>
    [Fact]
    public async Task Replacement_draft_failing_after_sap_cancelled_the_credit_memo_leaves_a_pendency_and_the_retry_finishes_once()
    {
        var ret = await AuthorizedReturnAsync(RefusalDestination.Transshipment);
        var afterRefusal = await SnapshotAsync();
        _realRollback = true;
        _api.Answer(Cancelled);
        _sap.FailCreateWith = new DefaultException("O SAP recusou: depósito bloqueado.");
        _sap.FailCreateOnAttempt = 2; // a 1ª foi o esboço da devolução, na recusa

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(SapSalesInvoiceCancelService.DocumentRefusedPrefix + "O SAP recusou: depósito bloqueado.", ex.Message);
        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        var held = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, held.InvoiceStatus);
        Assert.True(held.SapCancelPending);
        Assert.Equal("O SAP recusou: depósito bloqueado.", held.SapCancelPendingReason);
        Assert.Equal(afterRefusal, await SnapshotAsync());
        await using (var db = new AppDbContext(TestDb.Options(_s.DatabaseName)))
            Assert.Single(await db.SalesInvoices.AsNoTracking().Where(i => i.InvoiceType == SalesInvoiceType.Return).ToListAsync());
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice)).Status);

        _sap.FailCreateWith = null;
        await CancelAsync(ret.Key, "");

        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        Assert.Single(_api.CancellationRequests);
        Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice));
        await using var after = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var returns = await after.SalesInvoices.AsNoTracking().Where(i => i.InvoiceType == SalesInvoiceType.Return).ToListAsync();
        var cancelled = returns.Single(r => r.Key == ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.InvoiceStatus);
        Assert.False(cancelled.SapCancelPending);
        var replacement = returns.Single(r => r.Key != ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, replacement.InvoiceStatus);
        Assert.True(SalesReturnTaxDocument.IsPending(replacement));
        Assert.NotNull(replacement.SapDraftEntry);
        // Mesmo retrato do caminho feliz com o físico movido: os saldos de depois da recusa, nada voltou duas vezes.
        Assert.Equal(afterRefusal, await SnapshotAsync());
    }

    [Fact]
    public async Task Credit_memo_already_cancelled_in_sap_counts_as_success()
    {
        // O cliente da Service Layer devolve normalmente quando o SAP responde -5002 e a nota de crédito está cancelada.
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Cancelled);

        await CancelAsync(ret.Key);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice)).Status);
    }

    [Fact]
    public async Task Credit_memo_cancelled_in_orin_while_waiting_cancels_the_return_without_calling_the_service_layer()
    {
        var ret = await AuthorizedReturnAsync();
        // Uma nota de SAÍDA com o mesmo DocEntry, viva, nunca é lida pela devolução.
        _sapErp.SapInvoices.Add(new SapInvoice { DocEntry = CreditMemoEntry, DocNum = 1, BPLId = 1, Canceled = "N" });
        await _sapErp.SaveChangesAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        await MarkCreditMemoCancelledInSapAsync(CreditMemoEntry);

        Assert.True(await ContinueAsync(ret.Key));

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Empty(_sap.CancelledCreditMemos);
        Assert.Empty(await RequestsAsync(SapRequestOperation.CancelInvoice));
    }

    [Fact]
    public async Task Sale_with_the_same_doc_entry_cancelled_in_oinv_does_not_count_for_the_return()
    {
        var ret = await AuthorizedReturnAsync();
        _sapErp.SapInvoices.Add(new SapInvoice { DocEntry = CreditMemoEntry, DocNum = 1, BPLId = 1, Canceled = "Y" });
        await _sapErp.SaveChangesAsync();
        _api.Answer(Requested);

        await CancelAsync(ret.Key);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
    }

    // ---------------------------------------------------------------- quem não é deste serviço

    [Fact]
    public async Task Informed_customer_note_is_refused_before_anything_even_without_justification()
    {
        var ret = await RefusedReturnAsync();
        await LinkCustomerNoteAsync(ret.Key, informed: true);
        var before = await SnapshotAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key, ""));

        Assert.Equal(CustomerNoteMessage, ex.Message);
        await AssertNothingCalledAsync();
        Assert.Equal(InvoiceStatus.Confirmed, (await ReturnAsync(ret.Key)).InvoiceStatus);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Customer_note_draft_not_yet_informed_is_refused_with_the_same_message()
    {
        var ret = await RefusedReturnAsync();
        await LinkCustomerNoteAsync(ret.Key, informed: false);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(CustomerNoteMessage, ex.Message);
        await AssertNothingCalledAsync();
    }

    [Fact]
    public async Task Return_with_the_note_pending_is_not_this_service_business()
    {
        var ret = await RefusedReturnAsync();
        var before = await SnapshotAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(SapSalesInvoiceCancelService.PendingReturnMessage, ex.Message);
        await AssertNothingCalledAsync();
        Assert.Equal(before, await SnapshotAsync());
    }

    /// <summary>
    /// Revisão final B-M1: NF-e própria rejeitada com a nota de crédito viva no SAP. O "Cancelar" do documento recusa
    /// documento com nota no SAP, então o texto não pode mandar para lá: a saída é cancelar a nota de crédito no SAP.
    /// </summary>
    [Fact]
    public async Task Rejected_own_note_with_the_credit_memo_alive_says_to_cancel_the_credit_memo_in_sap()
    {
        var ret = await AuthorizedReturnAsync();
        await UpdateReturnAsync(ret.Key, r =>
        {
            r.NfeStatus = NfeStatus.Rejected;
            r.NfeStatusReason = "Rejeição: duplicidade";
        });
        var before = await SnapshotAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(SapSalesInvoiceCancelService.RejectedReturnWithCreditMemoMessage, ex.Message);
        Assert.Contains("cancele a nota de crédito no SAP", ex.Message);
        await AssertNothingCalledAsync();
        Assert.Equal(before, await SnapshotAsync());
    }

    // ---------------------------------------------------------------- proteções da máquina da venda

    [Fact]
    public async Task Second_click_while_the_request_is_open_only_continues_it()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);

        await CancelAsync(ret.Key);
        var outcome = await CancelAsync(ret.Key, "");

        Assert.Single(_api.CancellationRequests);
        Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, outcome.Reason);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
    }

    [Fact]
    public async Task Waiting_return_is_locked_for_edits()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);

        await CancelAsync(ret.Key);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.True(SalesInvoiceNfeLock.IsSiagroCancellationRequested(saved));
    }

    [Fact]
    public async Task Blocked_service_layer_refuses_before_asking_the_addon()
    {
        var ret = await AuthorizedReturnAsync();
        _options = _options with { SapDatabase = "SBO_PRODUCAO" };

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(_options.WriteBlockReason, ex.Message);
        await AssertNothingCalledAsync();
    }

    [Fact]
    public async Task Sap_refusing_the_credit_memo_cancel_leaves_the_pendency_and_the_retry_only_asks_sap()
    {
        var ret = await AuthorizedReturnAsync();
        var afterRefusal = await SnapshotAsync();
        _api.Answer(Cancelled);
        _sap.FailCancelCreditMemoWith = new DefaultException("O SAP recusou: período fechado");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "O SAP recusou: período fechado", ex.Message);
        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapSalesInvoiceCancelService.SapRefusedPrefix + "O SAP recusou: período fechado",
            saved.SapCancelPendingReason);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, saved.NfeStatusReason);
        Assert.True(SalesInvoiceNfeLock.IsSiagroCancellationRequested(saved));
        Assert.Equal(afterRefusal, await SnapshotAsync());
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await RequestsAsync(SapRequestOperation.CancelInvoice)).Status);

        _sap.FailCancelCreditMemoWith = null;
        var queries = _api.DocumentQueries;
        await CancelAsync(ret.Key, "");

        Assert.Single(_api.CancellationRequests);
        Assert.Equal(queries, _api.DocumentQueries);
        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        var retried = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, retried.InvoiceStatus);
        Assert.Equal(Justification, retried.NfeCancellationReason);
        Assert.False(retried.SapCancelPending);
        Assert.Equal(_beforeRefusal with { Refusal = ShipmentLoadRefusalStatus.Cancelled }, await SnapshotAsync());
    }

    [Fact]
    public async Task Rejected_cancellation_event_goes_back_to_authorized_with_the_reason()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested, () => _api.Doc(4,
            new TaxPlusHistoryEntry(12, "2", DateTime.Now.AddMinutes(5), null, null,
                "Rejeição: Prazo de cancelamento superior ao previsto na legislação")));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelAsync(ret.Key));

        Assert.Equal(SapSalesInvoiceCancelService.RejectedPrefix +
                     "Rejeição: Prazo de cancelamento superior ao previsto na legislação", ex.Message);
        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal("Rejeição: Prazo de cancelamento superior ao previsto na legislação", saved.NfeStatusReason);
        Assert.Null(saved.NfeCancellationReason);
        Assert.False(SalesInvoiceNfeLock.IsSiagroCancellationRequested(saved));
        Assert.Empty(_sap.CancelledCreditMemos);
    }

    [Fact]
    public async Task Request_older_than_an_hour_is_closed_and_the_return_unlocked()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        _cancelClock.Advance(TimeSpan.FromMinutes(61));

        Assert.True(await ContinueAsync(ret.Key));

        var request = Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal(SapSalesInvoiceCancelService.TimeoutMessage, request.LastError);
        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.NfeCancellationReason);
        Assert.False(SalesInvoiceNfeLock.IsSiagroCancellationRequested(saved));
        Assert.Empty(_sap.CancelledCreditMemos);
    }

    [Fact]
    public async Task Transient_addon_failure_changes_nothing()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        var before = await ReturnAsync(ret.Key);
        var balances = await SnapshotAsync();
        _api.Answer(() => throw new TaxPlusApiException("TaxPlus indisponível, tente novamente.", true));

        Assert.True(await ContinueAsync(ret.Key));

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(before.NfeStatus, saved.NfeStatus);
        Assert.Equal(before.NfeStatusReason, saved.NfeStatusReason);
        Assert.Equal(before.NfeCancellationReason, saved.NfeCancellationReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapRequestStatus.Pending, Assert.Single(await RequestsAsync(SapRequestOperation.CancelNfe)).Status);
        Assert.Empty(_sap.CancelledCreditMemos);
        Assert.Equal(balances, await SnapshotAsync());
    }

    // ---------------------------------------------------------------- rodada e "Atualizar situação"

    [Fact]
    public async Task Round_continues_an_open_return_cancellation_and_cancels_once()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        _api.Answer(Cancelled);

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(SapInvoiceSyncService.SyncUser, saved.CanceledBy);
        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
        Assert.Equal(_beforeRefusal with { Refusal = ShipmentLoadRefusalStatus.Cancelled }, await SnapshotAsync());
    }

    [Fact]
    public async Task Round_with_the_credit_memo_cancelled_in_orin_does_not_fight_the_open_request()
    {
        // NF-e ainda em cancelamento no TaxPlus e a nota de crédito já cancelada no SAP: a rodada continua o pedido do
        // Siagro (justificativa do usuário) e não passa a devolução pelo tratamento da nota de crédito cancelada.
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        await MarkCreditMemoCancelledInSapAsync(CreditMemoEntry);

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(Justification, saved.NfeCancellationReason);
        Assert.Equal(SapSalesInvoiceCancelService.CancelledReason, saved.NfeStatusReason);
        Assert.False(saved.SapCancelPending);
        Assert.Empty(_sap.CancelledCreditMemos);
        Assert.Equal(_beforeRefusal with { Refusal = ShipmentLoadRefusalStatus.Cancelled }, await SnapshotAsync());
    }

    [Fact]
    public async Task Round_leaves_a_still_waiting_return_out_of_the_normal_treatment()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        var balances = await SnapshotAsync();

        await Sync().ExecuteAsync(CancellationToken.None, force: true);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, saved.NfeStatusReason);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(balances, await SnapshotAsync());
    }

    [Fact]
    public async Task Refresh_continues_an_open_return_cancellation()
    {
        var ret = await AuthorizedReturnAsync();
        _api.Answer(Requested);
        await CancelAsync(ret.Key);
        _api.Answer(Cancelled);

        await Sync().RefreshOneAsync(ret.Key);

        var saved = await ReturnAsync(ret.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal([CreditMemoEntry], _sap.CancelledCreditMemos);
    }
}
