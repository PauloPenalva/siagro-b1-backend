using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.FiscalCoverage;
using SiagroB1.Application.Tests.SalesInvoices;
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
/// Cenário dos documentos só fiscais no SAP (GAC-1226 parte A, tarefa 5): complemento (nota de saída sem base) ou devolução
/// fiscal (nota de crédito baseada na NF de origem), com ou sem carga. A NF de origem é uma venda Normal da carga,
/// autorizada, alocada no contrato CV000045 (30 t); o documento só fiscal é montado à mão, Confirmado hoje, e o esboço
/// nasce pelo serviço real (<see cref="CreateDraftAsync"/>). Todos os serviços do SAP (Transmitir, sincronização,
/// cancelamento, XML/DANFE) usam o mesmo banco e as mesmas fontes de mentira. Nada fala com SAP, TaxPlus ou Service Layer reais.
/// </summary>
internal sealed class SapFiscalAdjustmentScenario : IDisposable
{
    public const int OriginDraftEntry = 400;
    public const int OriginDocEntry = 500;
    public const int ChosenUsage = 77;
    public const decimal Quantity = 1_000m;
    public const decimal ComplementPrice = 0.10m;
    public const decimal OriginPrice = 2.00m;
    public const int ComplementDraftEntry = 777;
    public const int CreditMemoDraftEntry = 888;
    public const int ComplementNoteEntry = 310500;
    public const int CreditMemoNoteEntry = 18900;
    public const int NoteNumber = 198233;
    public const string Branch = "1";
    public const string IssuerTaxId = "12345678000199";
    public const string Justification = "Documento emitido por engano pelo faturamento";

    /// <summary>cUF(2) AAMM(4) CNPJ(14) mod(2) série(3) nNF(9) tpEmis(1) cNF(8) cDV(1): NF 198233 série 1.</summary>
    public const string AccessKey = "35" + "2612" + IssuerTaxId + "55" + "001" + "000198233" + "1" + "12345678" + "9";

    public const string OriginAccessKey = "35" + "2612" + IssuerTaxId + "55" + "001" + "000009876" + "1" + "87654321" + "0";

    /// <summary>Agora: 22/12/2026 10h em Brasília. O documento é gravado no mesmo fuso (o do relógio).</summary>
    public static readonly DateTime Today = new(2026, 12, 22, 9, 30, 0);

    public static readonly DateTime Yesterday = new(2026, 12, 21, 16, 0, 0);

    private readonly string _providerDbName;
    private readonly ServiceProvider _provider;
    private readonly List<TimeSpan> _delays = [];
    private int _nextCreditMemoDraft = CreditMemoDraftEntry;

    private SapFiscalAdjustmentScenario(FiscalCoverageSeed seed, SalesInvoiceType type, bool withLoad)
    {
        Seed = seed;
        Type = type;
        WithLoad = withLoad;
        _providerDbName = seed.DatabaseName;

        SapErp = SapLookupTestContext.Create();
        Fake = new TaxPlusFake(this);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_providerDbName)));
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
        services.AddSingleton<TimeProvider>(CancelClock);
        services.AddSingleton<SapErpDbContext>(SapErp);
        services.AddSingleton<ITaxPlusApiClient>(Fake);
        services.AddSingleton<TaxPlusBatchResolver>();
        services.AddScoped<TaxPlusInvoiceProbeBuilder>();
        services.AddScoped<TaxPlusSalesInvoiceLocator>();
        services.AddTransient(_ => Options);
        services.AddSingleton<ISapServiceLayerClient>(Sap);
        services.AddSingleton<NfeNumberReservationService>(Emission);
        services.AddScoped(sp => new SapDocumentRequestLog(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
        // Intervalo da espera pela SEFAZ: registrado, nunca esperado.
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapSalesInvoiceCancelService>(sp,
            new Func<TimeSpan, CancellationToken, Task>((wait, _) =>
            {
                _delays.Add(wait);
                return Task.CompletedTask;
            })));
        _provider = services.BuildServiceProvider();
        Log = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
        DraftLookup = new SapInvoiceDraftKeyLookup(SapErp);
    }

    public FiscalCoverageSeed Seed { get; }
    public SalesInvoiceType Type { get; }
    public bool WithLoad { get; }
    public bool IsComplement => Type == SalesInvoiceType.Complement;
    public SapMarketingDocument Kind => IsComplement ? SapMarketingDocument.Invoice : SapMarketingDocument.CreditMemo;
    public int DraftEntry => IsComplement ? ComplementDraftEntry : CreditMemoDraftEntry;
    public int NoteEntry => IsComplement ? ComplementNoteEntry : CreditMemoNoteEntry;
    public string BatchId => "93" + (IsComplement ? "13" : "14") + NoteEntry;
    public decimal Total => Quantity * (IsComplement ? ComplementPrice : OriginPrice);

    public SalesInvoice Origin { get; private set; } = null!;
    public Guid DocKey { get; private set; }

    public SapErpDbContext SapErp { get; }
    public FakeSapServiceLayerClient Sap { get; } = new();
    public SapDocumentRequestLog Log { get; }
    public SapInvoiceDraftKeyLookup DraftLookup { get; }
    public TaxPlusFake Fake { get; }
    public FakeNfeNumberReservationService Emission { get; } = new();
    public InMemorySapInvoiceSyncLock SyncLock { get; } = new();

    /// <summary>Relógio do cancelamento: o "agora" real, a mesma base do <c>CreatedAt</c> dos pedidos.</summary>
    public ManualTimeProvider CancelClock { get; } = new(DateTimeOffset.Now);

    public IReadOnlyList<TimeSpan> Delays => _delays;

    public SapServiceLayerOptions Options { get; } =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    /// <summary>Relógio fixo cujo fuso local é Brasília: o teste não depende do fuso da máquina.</summary>
    public sealed class BrasiliaClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 22, 13, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => NfeIssueInputAssembler.BrasiliaZone;
    }

    public void Dispose()
    {
        _provider.Dispose();
        SapErp.Dispose();
    }

    public static async Task<SapFiscalAdjustmentScenario> CreateAsync(SalesInvoiceType type, bool withLoad,
        DateTime? documentDate = null, bool originHasSapNote = true)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var scenario = new SapFiscalAdjustmentScenario(seed, type, withLoad);
        await scenario.SeedAsync(documentDate ?? Today, originHasSapNote);
        return scenario;
    }

    private async Task SeedAsync(DateTime documentDate, bool originHasSapNote)
    {
        var context = Seed.Db.Context;
        context.Branchs.Add(new Branch
        {
            Code = Branch, BranchName = "FILIAL 1", StateCode = "RS", IssuesNfe = true, SapNfSequenceCode = 44,
            SapWarehouseCode = "02", TaxId = IssuerTaxId,
        });

        // A NF de origem: venda Normal Confirmada e autorizada, emitida pelo Siagro no SAP (esboço + nota).
        Origin = await Seed.InvoiceAsync(30_000m, Seed.Contract45, NfeStatus.Authorized, (invoice, item) =>
        {
            invoice.BranchCode = Branch;
            invoice.InvoiceDate = new DateTime(2026, 12, 1);
            invoice.TaxDocumentNumber = "000009876";
            invoice.TaxDocumentSeries = "001";
            invoice.ChaveNFe = OriginAccessKey;
            invoice.NfeProtocol = "135260000000001";
            invoice.NfeAuthorizedAt = new DateTime(2026, 12, 1, 9, 0, 0);
            invoice.SapDraftEntry = OriginDraftEntry;
            invoice.SapDocEntry = originHasSapNote ? OriginDocEntry : null;
            item.UsageCode = 70;
        });
        context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R000001", CardCode = FiscalCoverageSeed.Customer, ItemCode = FiscalCoverageSeed.Product,
            UnitOfMeasureCode = "KG", WarehouseCode = "ARM01", BranchCode = Branch, TruckCode = "ABC-1D23",
            GrossWeight = 30_000m, NetWeight = 30_000m, TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Invoiced, ShipmentLoadKey = Seed.Load.Key,
        });

        SapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = OriginDocEntry, LineNum = 0, ItemCode = FiscalCoverageSeed.Product, Quantity = 30_000m,
            Price = OriginPrice,
        });
        await SapErp.SaveChangesAsync();

        var fiscalReturn = Type == SalesInvoiceType.FiscalReturn;
        var doc = Seed.NewInvoice(Type, Quantity);
        doc.BranchCode = Branch;
        doc.InvoiceDate = documentDate;
        doc.InvoiceStatus = InvoiceStatus.Confirmed;
        doc.ShipmentLoadKey = WithLoad ? Seed.Load.Key : null;
        doc.SalesInvoiceOriginKey = Origin.Key;
        doc.IsNfeReturn = fiscalReturn;
        doc.PaymentConditionCode = 1;
        doc.TaxPayerComments = fiscalReturn
            ? "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 9876"
            : "COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº 9876";
        var line = FiscalCoverageSeed.NewLine(Quantity, fiscalReturn ? OriginPrice : ComplementPrice, Seed.Contract45);
        line.SalesContractKey = null;
        line.UsageCode = ChosenUsage;
        if (fiscalReturn)
            line.SalesInvoiceItemOriginKey = Origin.Items.Single().Key;
        doc.AddItem(line);
        context.SalesInvoices.Add(doc);
        await Seed.Db.SaveChangesAsync();
        DocKey = doc.Key;
    }

    // ---------------------------------------------------------------- serviços

    public NfeIssuanceGate Gate(IUnitOfWork db) => TaxTestServices.IssuanceGate(db, "SAPB1");

    public SapSalesInvoiceDraftService DraftService(IUnitOfWork db) =>
        new(db, Gate(db), Sap, Log, NullLogger<SapSalesInvoiceDraftService>.Instance, draftKeyLookup: DraftLookup,
            sapErp: SapErp);

    public SapSalesInvoiceIssueService IssueService(IUnitOfWork db) =>
        new(db, Gate(db), Sap, Log, new BrasiliaClock(), NullLogger<SapSalesInvoiceIssueService>.Instance, Emission,
            DraftLookup, DraftService(db));

    public SapInvoiceSyncService Sync(ISapFiscalDocumentSource? fiscal = null) =>
        new(new AppDbContext(TestDb.Options(_providerDbName)), SapErp, fiscal ?? new SilentFiscal(),
            _provider.GetRequiredService<IServiceScopeFactory>(), new SyncClock(), NullLogger<SapInvoiceSyncService>.Instance,
            new FakeCompanyContext(), SyncLock, Sap, Log, Options, DraftLookup);

    public SapSalesInvoiceFiscalFilesService FiscalFiles()
    {
        var app = new AppDbContext(TestDb.Options(_providerDbName));
        return new SapSalesInvoiceFiscalFilesService(app, Fake,
            new TaxPlusSalesInvoiceLocator(Fake, new TaxPlusBatchResolver(), new TaxPlusInvoiceProbeBuilder(SapErp, app)));
    }

    public async Task<T> InScopeAsync<T>(Func<SapSalesInvoiceCancelService, Task<T>> work)
    {
        using var scope = _provider.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>());
    }

    public Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> CancelAsync(string? justification = Justification) =>
        InScopeAsync(s => s.CancelAsync(DocKey, justification, "tester"));

    /// <summary>Relógio da rodada (fuso de Brasília −3 sem horário de verão, como o da sincronização).</summary>
    private sealed class SyncClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 22, 13, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    // ---------------------------------------------------------------- esboço, nota e leitura

    /// <summary>Esboço pelo serviço real (o que a confirmação faz): complemento = nota de saída; devolução fiscal = nota de crédito.</summary>
    public async Task CreateDraftAsync()
    {
        if (IsComplement)
            Sap.NextDraft = SapDraftBillingScenario_SapDraft(Total, ComplementDraftEntry);
        else
            Sap.DraftFactory = _ => new SapDocumentResult(_nextCreditMemoDraft++, null, Total, null, null,
                [new SapDocumentLineResult("RTS-0001", "1202")]);

        var db = Seed.NewDb();
        var doc = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == DocKey);
        await DraftService(db).CreateAsync(doc, "tester");
        await db.SaveChangesAsync();
        Assert.Equal(DraftEntry, (await ReloadAsync()).SapDraftEntry);
    }

    private static SapDocumentResult SapDraftBillingScenario_SapDraft(decimal total, int entry) =>
        new(entry, null, total, null, null, [new SapDocumentLineResult("RTS-0001", "5502")]);

    /// <summary>A nota que o SAP devolve ao efetivar o esboço (<see cref="SapDocumentResult"/> da nota de saída ou de crédito).</summary>
    public SapDocumentResult Note() => new(NoteEntry, NoteEntry, Total, NoteNumber, "1", []);

    public void ProgramConvert()
    {
        if (IsComplement)
            Sap.InvoiceAfterConvert = Note();
        else
            Sap.CreditMemoAfterConvert = Note();
    }

    /// <summary>A linha da nota no SAP (OINV para o complemento, ORIN para a devolução fiscal).</summary>
    public async Task AddSapNoteAsync(string canceled = "N")
    {
        if (IsComplement)
            SapErp.SapInvoices.Add(new SapInvoice
            {
                DocEntry = NoteEntry, DocNum = NoteEntry, DraftKey = DraftEntry, CardCode = FiscalCoverageSeed.Customer,
                BPLId = 1, Canceled = canceled, Serial = NoteNumber, SeriesStr = "1", DocTotal = Total,
            });
        else
            SapErp.SapCreditMemos.Add(new SapCreditMemo
            {
                DocEntry = NoteEntry, DocNum = NoteEntry, DraftKey = DraftEntry, CardCode = FiscalCoverageSeed.Customer,
                BPLId = 1, Canceled = canceled, Serial = NoteNumber, SeriesStr = "1", DocTotal = Total,
            });
        await SapErp.SaveChangesAsync();
    }

    public async Task SetSapNoteCanceledAsync(string canceled)
    {
        if (IsComplement)
            (await SapErp.SapInvoices.SingleAsync(i => i.DocEntry == NoteEntry)).Canceled = canceled;
        else
            (await SapErp.SapCreditMemos.SingleAsync(i => i.DocEntry == NoteEntry)).Canceled = canceled;
        await SapErp.SaveChangesAsync();
    }

    /// <summary>
    /// Documento já transmitido: nota no SAP adotada e NF-e <paramref name="nfeStatus"/> (gravados direto, como a
    /// adoção do Transmitir deixaria), com a chave quando autorizada.
    /// </summary>
    public async Task MarkIssuedAsync(NfeStatus nfeStatus)
    {
        await AddSapNoteAsync();
        await UpdateDocAsync(d =>
        {
            d.SapDocEntry = NoteEntry;
            d.SapDocNum = NoteEntry;
            d.TaxDocumentNumber = "000198233";
            d.TaxDocumentSeries = "001";
            d.NfeStatus = nfeStatus;
            if (nfeStatus == NfeStatus.Processing)
                d.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
            if (nfeStatus == NfeStatus.Authorized)
            {
                d.NfeStatusReason = SapInvoiceSyncService.AuthorizedReason;
                d.ChaveNFe = AccessKey;
                d.NfeProtocol = "135260000123456";
                d.NfeAuthorizedAt = new DateTime(2026, 12, 22, 9, 40, 0);
            }
        });
    }

    public async Task UpdateDocAsync(Action<SalesInvoice> change)
    {
        var db = Seed.NewDb();
        var doc = await db.Context.SalesInvoices.SingleAsync(i => i.Key == DocKey);
        change(doc);
        await db.SaveChangesAsync();
    }

    public async Task<SalesInvoice> ReloadAsync()
    {
        await using var fresh = new AppDbContext(TestDb.Options(_providerDbName));
        return await fresh.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(x => x.Key == DocKey);
    }

    public async Task<List<SapDocumentRequest>> RequestsAsync(SapRequestOperation? operation = null)
    {
        await using var fresh = new AppDbContext(TestDb.Options(_providerDbName));
        var query = fresh.SapDocumentRequests.AsNoTracking();
        if (operation is { } op)
            query = query.Where(r => r.Operation == op);
        return await query.OrderBy(r => r.CreatedAt).ToListAsync();
    }

    public Task<FiscalOnlyEffectsSnapshot> SnapshotAsync() =>
        FiscalOnlyEffectsSnapshot.TakeAsync(Seed.NewDb().Context, Seed.Contract45.Key, Seed.Load.Key, Origin.Key);

    /// <summary>Documento que o Transmitir/sincronização leem, com os mesmos itens (para os serviços que querem a entidade).</summary>
    public async Task<SalesInvoice> LoadTrackedAsync(IUnitOfWork db) =>
        await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == DocKey);

    // ---------------------------------------------------------------- fontes de mentira

    /// <summary>Add-on sem resposta para nenhuma nota: a rodada não mexe na NF-e por ele.</summary>
    public sealed class SilentFiscal : ISapFiscalDocumentSource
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

    /// <summary>Add-on com a situação programada da nota (uma só), para o tipo de documento do cenário.</summary>
    public sealed class FixedFiscal(params SapFiscalDocumentInfo[] infos) : ISapFiscalDocumentSource
    {
        public List<int> AskedInvoices { get; } = [];
        public List<int> AskedCreditMemos { get; } = [];
        public bool IsAvailable => true;
        public bool QueriesPerDocument => false;

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            AskedInvoices.AddRange(invoices.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(Pick(invoices));
        }

        public Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
        {
            AskedInvoices.AddRange(invoices.Select(i => i.DocEntry));
            var wanted = invoices.Select(i => i.DocEntry).ToHashSet();
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>>(
                infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<SapFiscalDocumentInfo>)g.ToList()));
        }

        public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
            IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default)
        {
            AskedCreditMemos.AddRange(creditMemos.Select(i => i.DocEntry));
            return Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(Pick(creditMemos));
        }

        private Dictionary<int, SapFiscalDocumentInfo> Pick(IReadOnlyCollection<SapInvoiceRef> refs)
        {
            var wanted = refs.Select(i => i.DocEntry).ToHashSet();
            return infos.Where(i => wanted.Contains(i.DocEntry)).GroupBy(i => i.DocEntry).ToDictionary(g => g.Key, g => g.First());
        }
    }

    public SapFiscalDocumentInfo Authorized() =>
        new(NoteEntry, AccessKey, true, false, "135260000123456", AuthorizedAt: new DateTime(2026, 12, 22, 9, 40, 0));

    public SapFiscalDocumentInfo Rejected(string reason = "Rejeição 539: duplicidade de NF-e") =>
        new(NoteEntry, null, false, false, null, Rejected: true, StatusReason: reason, CompanyScoped: true);

    /// <summary>
    /// TaxPlus de mentira: uma entidade emissora (CNPJ da filial) e a nota do documento do cenário no lote do tipo
    /// (13 nota de saída, 14 nota de crédito). Antes do pedido de cancelamento a nota está autorizada; depois, as
    /// consultas devolvem em ordem as situações programadas (a última se repete). Registra lotes consultados, XML e PDF.
    /// </summary>
    public sealed class TaxPlusFake(SapFiscalAdjustmentScenario scenario) : ITaxPlusApiClient
    {
        private readonly Queue<Func<TaxPlusDocument>> _answers = new();
        private Func<TaxPlusDocument>? _last;

        public List<(string BatchId, string Reason)> CancellationRequests { get; } = [];
        public List<string> QueriedBatches { get; } = [];
        public List<string> FileBatches { get; } = [];

        public void Answer(params Func<TaxPlusDocument>[] answers)
        {
            foreach (var answer in answers) _answers.Enqueue(answer);
        }

        public TaxPlusDocument Doc(int statusId, params TaxPlusHistoryEntry[] history) =>
            new(scenario.BatchId, statusId, scenario.NoteEntry, AccessKey, "198233", "1", FiscalCoverageSeed.Customer, history);

        public static TaxPlusHistoryEntry CancelledEntry() =>
            new(10, "2", new DateTime(2026, 12, 22, 10, 0, 1), new DateTime(2026, 12, 22, 10, 0, 3), "135260000999999",
                "Cód. 135 - Evento registrado e vinculado a NF-e");

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", IssuerTaxId, "Filial")]);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            QueriedBatches.Add(batchId);
            if (batchId != scenario.BatchId) return Task.FromResult<TaxPlusDocument?>(null);
            if (CancellationRequests.Count == 0) return Task.FromResult<TaxPlusDocument?>(Doc(TaxPlusStatus.Authorized));
            if (_answers.Count > 0) _last = _answers.Dequeue();
            return Task.FromResult<TaxPlusDocument?>(_last is null ? Doc(TaxPlusStatus.Authorized) : _last());
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default)
        {
            FileBatches.Add(batchId);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }

        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default)
        {
            FileBatches.Add(batchId);
            return Task.FromResult(new byte[] { 9, 8 });
        }

        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default)
        {
            CancellationRequests.Add((batchId, reason));
            return Task.CompletedTask;
        }
    }
}
