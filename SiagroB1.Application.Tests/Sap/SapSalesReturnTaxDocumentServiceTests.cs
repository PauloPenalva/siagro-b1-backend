using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Informar Nota Fiscal" da devolução em SAPB1 (GAC-1226 fatia 2, Task 12, spec §7.3): a nota que o CLIENTE emitiu é
/// lançada no SAP como nota de crédito de sequência externa, sem NF-e nossa — o esboço baseado sai, o externo entra e é
/// efetivado na hora, e só então a nota é gravada no Siagro. Em todo teste: nunca dois esboços vivos no SAP, nunca nota
/// no Siagro sem nota de crédito efetivada, nunca uma segunda efetivação.
/// </summary>
public sealed partial class SapSalesReturnTaxDocumentServiceTests : IDisposable
{
    private const int BasedDraftEntry = 131500;
    private const int SaleDocEntry = 500;
    private const int CreditMemoEntry = 18784;
    private const decimal Price = 2m; // preço da venda do NfeTestSeed
    private const decimal Returned = 10_000m;
    private const string CustomerCnpj = "11222333000181"; // C-BA do NfeTestSeed
    private const string Number = "175245";
    private const string Series = "007";
    private static readonly DateTime IssueDate = new(2026, 10, 2);

    private const string Unconfirmed =
        "O SAP não confirmou o lançamento da nota do cliente. Aguarde alguns minutos e informe a nota de novo: o Siagro " +
        "confere no SAP antes de lançar outra vez.";

    private NfeLoadRefusalScenario _s = null!;
    private readonly FakeSapServiceLayerClient _sap = new();
    private readonly FakeNfeNumberReservationService _lock = new();
    private ServiceProvider _scopes = null!;
    private SapDocumentRequestLog _log = null!;
    private SapErpDbContext _sapErp = null!;
    private SapServiceLayerOptions _options = new("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager", "senha", false,
        "SBO_TESTE");
    private int _nextEntry = BasedDraftEntry;

    /// <summary>Esboços que o SAP de mentira criou, em ordem (para "vivos" = criados − apagados − efetivados).</summary>
    private readonly List<int> _created = [];

    /// <summary>Momentos em que um esboço foi criado com outro ainda vivo: tem de ficar vazio em TODOS os testes.</summary>
    private readonly List<string> _twoLiveDrafts = [];

    public void Dispose()
    {
        _scopes?.Dispose();
        _sapErp?.Dispose();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 5, 15, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private IEnumerable<int> LiveDrafts() =>
        _created.Except(_sap.DeletedDrafts).Except(_sap.ConvertedDrafts);

    /// <summary>Venda emitida pelo Siagro no SAP, recusada em parte: devolução Confirmada com o esboço baseado 131500.</summary>
    private async Task<SalesInvoice> ConfirmedReturnAsync()
    {
        _s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(_s, _s.SaleKeys.ToArray());

        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_s.DatabaseName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        _scopes = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_scopes.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());

        _sapErp = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = SaleDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = 30_000m, Price = Price,
        });
        await _sapErp.SaveChangesAsync();

        _sap.DraftFactory = d =>
        {
            if (LiveDrafts().Any())
                _twoLiveDrafts.Add($"esboço criado com {string.Join(",", LiveDrafts())} ainda vivo(s)");
            var entry = _nextEntry++;
            _created.Add(entry);
            return new SapDocumentResult(entry, null, d.DocumentLines.Sum(l => l.Quantity) * Price, null, null,
                d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());
        };

        var request = new RefusalRequest(_s.Load.Key, _s.SaleKeys.Select(k => new RefusalLine(k, Returned)).ToList(),
            RefusalDestination.Rebilling, null, "Recusado por umidade");
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService()).ExecuteAsync(request, "tester");

        _s.Db.Context.ChangeTracker.Clear();
        var returned = await _s.Db.Context.SalesInvoices.AsNoTracking()
            .SingleAsync(i => i.InvoiceType == SalesInvoiceType.Return);
        Assert.Equal(BasedDraftEntry, returned.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        return returned;
    }

    private SapSalesInvoiceDraftService DraftService(IUnitOfWork? db = null) =>
        new(db ?? _s.Db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _sap, _log,
            NullLogger<SapSalesInvoiceDraftService>.Instance, sapErp: _sapErp);

    private SapSalesInvoiceIssueService IssueService(IUnitOfWork? db = null) =>
        new(db ?? _s.Db, TaxTestServices.IssuanceGate(_s.Db, "SAPB1"), _sap, _log, _clock,
            NullLogger<SapSalesInvoiceIssueService>.Instance, _lock,
            _withDraftKey ? new SapInvoiceDraftKeyLookup(_sapErp) : null, DraftService(db));

    /// <summary>Com a busca pelo <c>ORIN.draftKey</c> (banco do SAP de mentira), como no container de SAPB1.</summary>
    private bool _withDraftKey;

    private SapSalesReturnTaxDocumentService TaxDocument(IUnitOfWork? db = null) =>
        new(db ?? _s.Db, _sap, _log, _options, IssueService(db), DraftService(db), _clock,
            NullLogger<SapSalesReturnTaxDocumentService>.Instance);

    private SalesReturnInformTaxDocumentService Inform(IUnitOfWork? db = null)
    {
        _s.Db.Context.ChangeTracker.Clear(); // cada clique é uma requisição nova
        return new(db ?? _s.Db, TaxDocument(db),
            new FakeBusinessPartnerService(names: new() { [NfeTestSeed.CardCode] = "CLIENTE BA LTDA" },
                taxIds: new() { [NfeTestSeed.CardCode] = CustomerCnpj }),
            _clock, emissionLock: _lock);
    }

    private TimeProvider _clock = new FixedClock();

    /// <summary>Relógio a <paramref name="minutes"/> minutos do fixo, na hora local dos pedidos (DateTime.Now).</summary>
    private sealed class LaterClock(int minutes) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(minutes);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }

    /// <summary>Gravação que falha quando <paramref name="failWhen"/> vale para o que está pendente no contexto.</summary>
    private sealed class FailingSaveUnitOfWork(IUnitOfWork inner, Func<AppDbContext, bool> failWhen) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();

        public Task SaveChangesAsync() =>
            failWhen(Context) ? throw new InvalidOperationException("Falha simulada ao gravar.") : inner.SaveChangesAsync();
    }

    /// <summary>Gravação que leva a nota informada (a do próprio InformAsync).</summary>
    private static bool SavingInformedNote(AppDbContext context) =>
        context.ChangeTracker.Entries<SalesInvoice>().Any(e => e.State == EntityState.Modified
            && e.Property(i => i.TaxDocumentIssuedByThirdParty).IsModified && e.Entity.TaxDocumentIssuedByThirdParty);

    /// <summary>Gravação que leva a nota de crédito (o SapDocEntry) para a devolução.</summary>
    private static bool SavingCreditMemo(AppDbContext context) =>
        context.ChangeTracker.Entries<SalesInvoice>().Any(e => e.State == EntityState.Modified
            && e.Property(i => i.SapDocEntry).IsModified && e.Entity.SapDocEntry is not null);

    /// <summary>Recusa sem a nota no Siagro: devolução continua com nota pendente.</summary>
    private async Task<SalesInvoice> AssertRefusedAsync(Guid key, string message, InformTaxDocumentRequest? request = null,
        IUnitOfWork? db = null)
    {
        var e = await Assert.ThrowsAsync<DefaultException>(() => Inform(db).InformAsync(request ?? Request(key), "tester"));
        Assert.Equal(message, e.Message);
        var saved = await ReloadAsync(key);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Null(saved.ChaveNFe);
        Assert.True(SalesReturnTaxDocument.IsPending(saved));
        Assert.Equal(0, _lock.LocksHeld);
        AssertNeverTwoLiveDrafts();
        return saved;
    }

    /// <summary>Chave da nota do cliente: UF 29, 10/2026, CNPJ do cliente, modelo 55, série 7, número 175245, DV módulo 11.</summary>
    private static string AccessKey(string number = Number, string series = Series)
    {
        var body = $"292610{CustomerCnpj}55{int.Parse(series):D3}{int.Parse(number):D9}112345678";
        var sum = 0;
        var weight = 2;
        for (var i = body.Length - 1; i >= 0; i--)
        {
            sum += (body[i] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var rest = sum % 11;
        return body + (rest is 0 or 1 ? 0 : 11 - rest);
    }

    private static InformTaxDocumentRequest Request(Guid key, string number = Number, string series = Series) =>
        new(key, number, series, AccessKey(number, series), IssueDate);

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync(Guid key)
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == key).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private static SapDocumentResult CustomerCreditMemo(int serial = 175245, string series = "7") =>
        new(CreditMemoEntry, 7001, Returned * Price, serial, series, []);

    private void AssertNeverTwoLiveDrafts()
    {
        Assert.Empty(_twoLiveDrafts);
        Assert.True(LiveDrafts().Count() <= 1, $"Esboços vivos: {string.Join(",", LiveDrafts())}");
    }

    // ---------------------------------------------------------------- caminho feliz

    [Fact]
    public async Task Informing_books_the_customer_note_as_an_external_credit_memo_and_then_saves_it()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        var sale = await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == _s.SaleKeys[0]);
        var usage = (await _s.Db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync(i => i.SalesInvoiceKey == ret.Key))
            .UsageCode!.Value;

        await Inform().InformAsync(Request(ret.Key), "tester");

        // Um delete (o baseado), um create externo, um convert (o externo).
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count); // o baseado da recusa + o externo
        var external = _sap.CreatedDrafts[1];
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();

        // Payload exato da nota do cliente (global-constraints, "SAP — nota do cliente").
        Assert.Equal("oCreditNotes", external.DocObjectCode);
        Assert.Equal(NfeTestSeed.CardCode, external.CardCode);
        Assert.Equal(1, external.BPL_IDAssignedToInvoice);
        Assert.Equal(-2, external.SequenceCode);
        Assert.Equal(175245, external.SequenceSerial);
        Assert.Equal("7", external.SeriesString);
        Assert.Equal("39", external.SequenceModel);
        Assert.Equal("2026-10-02", external.TaxDate);
        Assert.Equal(AccessKey(), Assert.Single(external.UserFields!).Value);
        Assert.Equal("U_ChaveAcesso", external.UserFields!.Single().Key);
        Assert.Equal(SapDraftLine.Priced("SOJA", Returned, Price, "02", usage), Assert.Single(external.DocumentLines));
        Assert.Null(external.PaymentGroupCode);

        var requests = await RequestsAsync(ret.Key);
        Assert.All(requests, r => Assert.Equal(SapRequestDocumentType.SalesReturn, r.DocumentType));
        var create = requests.Last(r => r.Operation == SapRequestOperation.CreateDraft);
        Assert.Equal(SapRequestStatus.Succeeded, create.Status);
        Assert.Equal(BasedDraftEntry + 1, create.SapDraftEntry);
        Assert.StartsWith($"SIAGRO {create.Reference} DOC {ret.InvoiceNumber}", external.Comments);
        Assert.EndsWith($"DEV REF NF {sale.TaxDocumentNumber!.TrimStart('0')}.", external.Comments);
        Assert.True(SapDocumentRequestLog.IsExternalReference(create.Reference));
        Assert.Contains(requests, r => r.Operation == SapRequestOperation.DeleteDraft && r.SapDraftEntry == BasedDraftEntry
            && r.Status == SapRequestStatus.Succeeded);
        var convert = Assert.Single(requests, r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Succeeded, convert.Status);
        Assert.Equal(create.Reference, convert.Reference);
        Assert.Equal(CreditMemoEntry, convert.SapDocEntry);

        var saved = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
        Assert.Equal(BasedDraftEntry + 1, saved.SapDraftEntry);
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal("000175245", saved.TaxDocumentNumber); // formato da NF-e própria (revisão final A-M1)
        Assert.Equal("7", saved.TaxDocumentSeries);
        Assert.Equal(AccessKey(), saved.ChaveNFe);
        // Sem NF-e nossa: nada para o add-on autorizar.
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        // A trava de emissão (a mesma do Transmitir) foi tomada uma vez e liberada.
        Assert.Equal(1, _lock.LockAttempts);
        Assert.Equal(0, _lock.LocksHeld);
    }

    // ---------------------------------------------------------------- recusas antes de tocar no SAP

    /// <summary>
    /// GAC-1226 I3: chamado direto (o "Informar" já recusa antes), o lado do SAP também recusa a devolução fiscal, antes
    /// de apagar o esboço baseado ou lançar a nota de crédito externa.
    /// </summary>
    [Fact]
    public async Task Fiscal_return_is_refused_before_touching_the_sap()
    {
        var ret = await ConfirmedReturnAsync();
        var stored = await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == ret.Key);
        stored.InvoiceType = SalesInvoiceType.FiscalReturn;
        await _s.Db.SaveChangesAsync();
        var requestsBefore = (await RequestsAsync(ret.Key)).Count;

        var e = await Assert.ThrowsAsync<DefaultException>(() => TaxDocument().RegisterAsync(stored, Request(ret.Key), "tester"));

        Assert.Equal("A devolução fiscal própria sai pela nota do SAP; a devolução emitida pelo cliente se registra em Ajustes fiscais de venda → Registrar devolução do cliente.", e.Message);
        Assert.Empty(_sap.DeletedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Single(_sap.CreatedDrafts); // só o baseado da recusa
        Assert.Equal(requestsBefore, (await RequestsAsync(ret.Key)).Count);
    }

    [Fact]
    public async Task Blocked_service_layer_refuses_before_deleting_anything()
    {
        var ret = await ConfirmedReturnAsync();
        var requestsBefore = (await RequestsAsync(ret.Key)).Count;
        _options = _options with { SapDatabase = "SBO_PRODUCAO" };

        var saved = await AssertRefusedAsync(ret.Key, _options.WriteBlockReason!);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts); // só o baseado da recusa
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
        Assert.Equal(requestsBefore, (await RequestsAsync(ret.Key)).Count);
    }

    [Fact]
    public async Task Busy_emission_lock_refuses_before_reading_or_calling_sap()
    {
        var ret = await ConfirmedReturnAsync();
        _lock.EmissionBusy = true;

        var saved = await AssertRefusedAsync(ret.Key,
            "A emissão deste documento já está em andamento. Aguarde e consulte a situação.");

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(0, _sap.DraftStateLookups);
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
    }

    [Fact]
    public async Task Based_draft_already_converted_in_sap_refuses_without_deleting_it()
    {
        // O esboço da NF-e própria foi efetivado no SAP fora do Siagro: a nota de crédito é a nossa, não a do cliente.
        var ret = await ConfirmedReturnAsync();
        _sap.DraftStates[BasedDraftEntry] = SapDraftState.Closed;
        _sap.CreditMemoByReference = CustomerCreditMemo(serial: 198240, series: "1");

        var saved = await AssertRefusedAsync(ret.Key, SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task Recent_uncertain_transmit_of_the_based_draft_refuses_without_deleting_it()
    {
        // "Transmitir" sem resposta: a NF-e própria pode estar nascendo no SAP — apagar o esboço agora é perder o rastro.
        var ret = await ConfirmedReturnAsync();
        var based = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.CreateDraft);
        var convert = await _log.OpenAsync(ret.Key, SapRequestOperation.ConvertDraft, based.Reference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(convert, SapRequestStatus.Unknown, BasedDraftEntry);

        await AssertRefusedAsync(ret.Key, Unconfirmed);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Single(_sap.CreatedDrafts);
    }

    // ---------------------------------------------------------------- falha ao criar o esboço externo

    [Fact]
    public async Task Sap_refusing_the_external_draft_restores_the_based_draft_and_keeps_the_note_pending()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailCreateWith = new DefaultException("O SAP recusou: série inválida.");
        _sap.FailCreateOnAttempt = 2; // a 1ª foi o baseado da recusa

        var saved = await AssertRefusedAsync(ret.Key, "O SAP recusou: série inválida.");

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count); // baseado da recusa + baseado recriado (o externo foi recusado)
        Assert.Equal(44, _sap.CreatedDrafts[1].SequenceCode);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(BasedDraftEntry + 1, saved.SapDraftEntry);
        Assert.Null(saved.SapDocEntry);

        var external = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.CreateDraft
            && SapDocumentRequestLog.IsExternalReference(r.Reference));
        Assert.Equal(SapRequestStatus.Failed, external.Status);
    }

    [Fact]
    public async Task External_draft_refused_and_based_not_restored_leaves_no_draft_and_says_so()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailCreateWith = new DefaultException("O SAP recusou: série inválida.");

        var saved = await AssertRefusedAsync(ret.Key,
            "O SAP recusou: série inválida." + SapSalesReturnTaxDocumentService.BasedDraftNotRestoredSuffix);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Null(saved.SapDraftEntry);
        Assert.Empty(LiveDrafts());
    }

    [Fact]
    public async Task Uncertain_external_draft_creation_is_looked_up_before_another_is_created()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailCreateWith = new SapResultUnknownException("timeout");
        _sap.FailCreateOnAttempt = 2;

        var saved = await AssertRefusedAsync(ret.Key, SapSalesReturnTaxDocumentService.CreateUnconfirmedMessage);
        // Sem resposta, nada é recriado: o externo ainda pode aparecer no SAP.
        Assert.Null(saved.SapDraftEntry);
        Assert.Single(_sap.CreatedDrafts);
        var pending = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.CreateDraft
            && SapDocumentRequestLog.IsExternalReference(r.Reference));
        Assert.Equal(SapRequestStatus.Unknown, pending.Status);

        // Logo depois, sem o esboço achado: recusa sem criar outro.
        await AssertRefusedAsync(ret.Key, SapSalesReturnTaxDocumentService.CreateUnconfirmedMessage);
        Assert.Single(_sap.CreatedDrafts);

        // O esboço aparece (POST lento): é adotado, apagado e trocado pelo de agora — um vivo por vez.
        const int lateDraft = 131777;
        _created.Add(lateDraft);
        _sap.SeedOpenCreditMemoDraft(lateDraft);
        _sap.CreditMemoDraftByReference = new SapDocumentResult(lateDraft, null, Returned * Price, 175245, "7", []);
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();

        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry, lateDraft], _sap.DeletedDrafts);
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        Assert.Equal(SapRequestStatus.Succeeded, (await RequestsAsync(ret.Key)).Single(r => r.Key == pending.Key).Status);
    }

    // ---------------------------------------------------------------- falha ao efetivar

    [Fact]
    public async Task Sap_refusing_the_conversion_keeps_the_external_draft_and_retry_swaps_it_once()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailConvertWith = new DefaultException("O SAP recusou: período contábil fechado.");

        var saved = await AssertRefusedAsync(ret.Key, "O SAP recusou: período contábil fechado.");

        // O externo fica (o usuário corrige no SAP e informa de novo); o baseado já saiu.
        Assert.Equal(BasedDraftEntry + 1, saved.SapDraftEntry);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Null(saved.SapDocEntry);
        var failed = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Failed, failed.Status);

        // Nova tentativa, mesmos dados: os dados do esboço anterior não são legíveis de volta — sai e entra outro, um vivo
        // por vez, e uma efetivação só.
        _sap.FailConvertWith = null;
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry, BasedDraftEntry + 1], _sap.DeletedDrafts);
        Assert.Equal([BasedDraftEntry + 2], _sap.ConvertedDrafts);
        Assert.Equal(3, _sap.CreatedDrafts.Count);
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.Equal(BasedDraftEntry + 2, done.SapDraftEntry);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Retry_with_different_data_after_refused_conversion_replaces_the_external_draft()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailConvertWith = new DefaultException("O SAP recusou: período contábil fechado.");
        await AssertRefusedAsync(ret.Key, "O SAP recusou: período contábil fechado.");

        _sap.FailConvertWith = null;
        _sap.CreditMemoAfterConvert = CustomerCreditMemo(serial: 175246);
        await Inform().InformAsync(Request(ret.Key, number: "175246"), "tester");

        Assert.Equal([BasedDraftEntry, BasedDraftEntry + 1], _sap.DeletedDrafts);
        Assert.Equal(175246, _sap.CreatedDrafts[2].SequenceSerial);
        Assert.Equal(AccessKey(number: "175246"), _sap.CreatedDrafts[2].UserFields!["U_ChaveAcesso"]);
        Assert.Equal([BasedDraftEntry + 2], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        Assert.Equal("000175246", (await ReloadAsync(ret.Key)).TaxDocumentNumber);
    }

    [Fact]
    public async Task Uncertain_conversion_then_credit_memo_found_is_adopted_without_converting_again()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        _sap.ConvertThenFailWith = new SapResultUnknownException("timeout"); // o SAP efetivou; a resposta se perdeu

        var saved = await AssertRefusedAsync(ret.Key, Unconfirmed);
        Assert.Null(saved.SapDocEntry);
        var unknown = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Unknown, unknown.Status);

        _sap.ConvertThenFailWith = null;
        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        var adopted = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Succeeded, adopted.Status);
        Assert.Equal(CreditMemoEntry, adopted.SapDocEntry);
    }

    [Fact]
    public async Task Recent_uncertain_conversion_without_credit_memo_refuses_without_any_sap_write()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.ConvertThenFailWith = new SapResultUnknownException("timeout");
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        _sap.ConvertThenFailWith = null;

        await AssertRefusedAsync(ret.Key, Unconfirmed);

        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
    }

    [Fact]
    public async Task Uncertain_conversion_that_never_happened_is_retried_after_the_settle_time()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailConvertWith = new SapResultUnknownException("timeout"); // a chamada caiu antes de o SAP efetivar
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        _sap.FailConvertWith = null;

        // Ainda dentro do tempo mínimo: recusa sem tocar no esboço.
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);

        // Passado o tempo mínimo, sem nota por nenhuma fonte e com o esboço aberto: troca o esboço e efetiva uma vez.
        _clock = new LaterClock(10);
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry, BasedDraftEntry + 1], _sap.DeletedDrafts);
        Assert.Equal([BasedDraftEntry + 2], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        Assert.True((await ReloadAsync(ret.Key)).TaxDocumentIssuedByThirdParty);
    }

    // ---------------------------------------------------------------- incerto passado pelo tempo mínimo: conferência depois do DELETE

    private async Task<Guid> SettledUnknownConversionOfTheBasedDraftAsync(Guid key)
    {
        var based = Assert.Single(await RequestsAsync(key), r => r.Operation == SapRequestOperation.CreateDraft);
        var convert = await _log.OpenAsync(key, SapRequestOperation.ConvertDraft, based.Reference, "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(convert, SapRequestStatus.Unknown, BasedDraftEntry);
        _clock = new LaterClock(10);
        return convert;
    }

    [Fact]
    public async Task Settled_uncertain_transmit_whose_credit_memo_appears_after_the_delete_refuses_without_creating()
    {
        // A efetivação do "Transmitir" terminou entre a sonda e o DELETE (que o SAP aceita mesmo com o esboço efetivado).
        var ret = await ConfirmedReturnAsync();
        var convert = await SettledUnknownConversionOfTheBasedDraftAsync(ret.Key);
        _sap.AfterDelete = () => _sap.CreditMemoByReference = CustomerCreditMemo(serial: 198240, series: "1");

        var saved = await AssertRefusedAsync(ret.Key, SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts); // nenhum externo
        Assert.Empty(_sap.ConvertedDrafts);
        // O ponteiro continua no esboço que virou a nota; o pedido incerto fica para a adoção (Transmitir/sincronização).
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
        Assert.Null(saved.SapDocEntry);
        var requests = await RequestsAsync(ret.Key);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.Equal(SapRequestStatus.Unknown, requests.Single(r => r.Key == convert).Status);
        Assert.DoesNotContain(requests, r => SapDocumentRequestLog.IsExternalReference(r.Reference));
    }

    /// <summary>
    /// GAC-1226 Task 13 (hand-off 4b): a busca pelo draftKey roda depois de TODA exclusão, como na venda
    /// (<c>EnsureNoInvoiceAfterDeleteAsync</c>), não só depois de uma efetivação incerta superada.
    /// </summary>
    [Fact]
    public async Task Credit_memo_of_the_based_draft_appearing_by_draft_key_right_after_the_delete_refuses_without_creating()
    {
        var ret = await ConfirmedReturnAsync();
        _withDraftKey = true;
        _sap.AfterDelete = () =>
        {
            _sapErp.SapCreditMemos.Add(new SapCreditMemo
            {
                DocEntry = 18785, DocNum = 18785, DraftKey = BasedDraftEntry, BPLId = 1, DocTotal = Returned * Price,
                Serial = 198240, SeriesStr = "1", Canceled = "N",
            });
            _sapErp.SaveChanges();
        };

        var saved = await AssertRefusedAsync(ret.Key, SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts); // nenhum externo
        Assert.Empty(_sap.ConvertedDrafts);
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
        Assert.Null(saved.SapDocEntry);
        var requests = await RequestsAsync(ret.Key);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.DoesNotContain(requests, r => SapDocumentRequestLog.IsExternalReference(r.Reference));
    }

    [Fact]
    public async Task Nothing_appearing_by_draft_key_after_the_delete_lets_the_swap_proceed()
    {
        var ret = await ConfirmedReturnAsync();
        _withDraftKey = true;
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();

        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        Assert.Single(_sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        Assert.True((await ReloadAsync(ret.Key)).TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Settled_uncertain_conversion_of_the_external_draft_appearing_after_the_delete_is_adopted()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.FailConvertWith = new SapResultUnknownException("timeout");
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        _sap.FailConvertWith = null;
        _clock = new LaterClock(10);
        _sap.AfterDelete = () => _sap.CreditMemoByReference = CustomerCreditMemo();

        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry, BasedDraftEntry + 1], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count); // nenhum segundo externo
        Assert.Empty(_sap.ConvertedDrafts); // nenhuma efetivação pelo Siagro depois da incerta
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.Equal(BasedDraftEntry + 1, done.SapDraftEntry);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        var requests = await RequestsAsync(ret.Key);
        var convert = Assert.Single(requests, r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Succeeded, convert.Status);
        Assert.Equal(CreditMemoEntry, convert.SapDocEntry);
        Assert.Equal(SapRequestStatus.Failed,
            Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft && r.SapDraftEntry == BasedDraftEntry + 1).Status);
    }

    [Fact]
    public async Task Settled_uncertain_conversion_with_nothing_after_the_delete_closes_it_failed_and_proceeds()
    {
        var ret = await ConfirmedReturnAsync();
        var convert = await SettledUnknownConversionOfTheBasedDraftAsync(ret.Key);
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();

        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        AssertNeverTwoLiveDrafts();
        var requests = await RequestsAsync(ret.Key);
        var stale = requests.Single(r => r.Key == convert);
        Assert.Equal(SapRequestStatus.Failed, stale.Status);
        Assert.Contains("apagado", stale.LastError);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.True((await ReloadAsync(ret.Key)).TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Uncertain_conversion_then_retry_with_another_number_is_refused_naming_the_booked_note()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        _sap.ConvertThenFailWith = new SapResultUnknownException("timeout");
        await AssertRefusedAsync(ret.Key, Unconfirmed);
        _sap.ConvertThenFailWith = null;

        var saved = await AssertRefusedAsync(ret.Key,
            string.Format(SapSalesReturnTaxDocumentService.CreditMemoMismatchMessage, 175245, "7"),
            Request(ret.Key, number: "175246"));

        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Null(saved.SapDocEntry);
    }

    // ---------------------------------------------------------------- nota no SAP, gravação no Siagro falhou

    [Fact]
    public async Task Credit_memo_booked_but_informed_note_not_saved_completes_on_the_next_click_without_sap_writes()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        var failing = new FailingSaveUnitOfWork(_s.Db, SavingInformedNote);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(failing).InformAsync(Request(ret.Key), "tester"));
        Assert.Equal("Falha simulada ao gravar.", e.Message);

        // A nota de crédito já está na devolução (gravação própria): o "Transmitir" a recusa, a nota segue pendente.
        var half = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, half.SapDocEntry);
        Assert.False(half.TaxDocumentIssuedByThirdParty);
        Assert.True(SalesReturnTaxDocument.IsPending(half));

        var stateLookups = _sap.DraftStateLookups;
        var requests = (await RequestsAsync(ret.Key)).Count;
        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Equal([BasedDraftEntry + 1], _sap.ConvertedDrafts);
        Assert.Equal([BasedDraftEntry], _sap.DeletedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        // A nota de crédito já é a da devolução: só a conferência pela referência, sem sonda nem pedido novo.
        Assert.Equal(stateLookups, _sap.DraftStateLookups);
        Assert.Equal(requests, (await RequestsAsync(ret.Key)).Count);
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.Equal(NfeStatus.None, done.NfeStatus);
    }

    [Fact]
    public async Task Own_credit_memo_rejected_by_sefaz_refuses_the_customer_note_without_sap_writes()
    {
        // "Transmitir" efetivou o esboço baseado (NF-e própria) e a SEFAZ rejeitou: a nota de crédito nossa existe no SAP.
        var ret = await ConfirmedReturnAsync();
        var stored = await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == ret.Key);
        stored.SapDocEntry = CreditMemoEntry;
        stored.NfeStatus = NfeStatus.Rejected;
        await _s.Db.SaveChangesAsync();
        var stateLookups = _sap.DraftStateLookups;

        var saved = await AssertRefusedAsync(ret.Key, SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Single(_sap.CreatedDrafts);
        Assert.Equal(stateLookups, _sap.DraftStateLookups);
        Assert.Equal(BasedDraftEntry, saved.SapDraftEntry);
        Assert.Equal(CreditMemoEntry, saved.SapDocEntry);
    }

    [Fact]
    public async Task Credit_memo_booked_but_informed_note_not_saved_refuses_another_number_on_the_next_click()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(new FailingSaveUnitOfWork(_s.Db, SavingInformedNote)).InformAsync(Request(ret.Key), "tester"));

        await AssertRefusedAsync(ret.Key, string.Format(SapSalesReturnTaxDocumentService.CreditMemoMismatchMessage, 175245, "7"),
            Request(ret.Key, number: "175246"));

        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
    }

    [Fact]
    public async Task Credit_memo_booked_but_not_stored_on_the_return_is_adopted_on_the_next_click()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();

        var saved = await AssertRefusedAsync(ret.Key, SapSalesReturnTaxDocumentService.SaveFailedMessage,
            db: new FailingSaveUnitOfWork(_s.Db, SavingCreditMemo));
        Assert.Null(saved.SapDocEntry);
        var unknown = Assert.Single(await RequestsAsync(ret.Key), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Unknown, unknown.Status);
        Assert.Equal(CreditMemoEntry, unknown.SapDocEntry);

        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal(2, _sap.CreatedDrafts.Count);
        AssertNeverTwoLiveDrafts();
        var done = await ReloadAsync(ret.Key);
        Assert.Equal(CreditMemoEntry, done.SapDocEntry);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
    }

    /// <summary>A pendência "informe de novo" que a sincronização marca na devolução interrompida (Task 13).</summary>
    private async Task FlagIncompleteCustomerNoteAsync(Guid key)
    {
        // Contexto novo: o da tentativa interrompida ainda rastreia a nota que não foi gravada.
        _s.Db.Context.ChangeTracker.Clear();
        await using var db = new AppDbContext(TestDb.Options(_s.DatabaseName));
        var stored = await db.SalesInvoices.SingleAsync(i => i.Key == key);
        stored.SapCancelPending = true;
        stored.SapCancelPendingReason = SapInvoiceSyncService.IncompleteCustomerNoteMessage;
        stored.SapCancelDetectedAt = new DateTime(2026, 10, 5, 12, 0, 0);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Informing_again_after_the_credit_memo_was_not_stored_clears_the_inform_again_pendency()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await AssertRefusedAsync(ret.Key, SapSalesReturnTaxDocumentService.SaveFailedMessage,
            db: new FailingSaveUnitOfWork(_s.Db, SavingCreditMemo));
        await FlagIncompleteCustomerNoteAsync(ret.Key);

        await Inform().InformAsync(Request(ret.Key), "tester");

        var done = await ReloadAsync(ret.Key);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        Assert.False(done.SapCancelPending);
        Assert.Null(done.SapCancelPendingReason);
        Assert.Null(done.SapCancelDetectedAt);
    }

    [Fact]
    public async Task Informing_again_after_the_note_was_not_saved_clears_the_inform_again_pendency()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(new FailingSaveUnitOfWork(_s.Db, SavingInformedNote)).InformAsync(Request(ret.Key), "tester"));
        await FlagIncompleteCustomerNoteAsync(ret.Key);

        await Inform().InformAsync(Request(ret.Key), "tester");

        var done = await ReloadAsync(ret.Key);
        Assert.True(done.TaxDocumentIssuedByThirdParty);
        Assert.False(done.SapCancelPending);
        Assert.Null(done.SapCancelPendingReason);
    }

    [Fact]
    public async Task Refused_inform_again_keeps_the_inform_again_pendency()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Inform(new FailingSaveUnitOfWork(_s.Db, SavingInformedNote)).InformAsync(Request(ret.Key), "tester"));
        await FlagIncompleteCustomerNoteAsync(ret.Key);

        await AssertRefusedAsync(ret.Key, string.Format(SapSalesReturnTaxDocumentService.CreditMemoMismatchMessage, 175245, "7"),
            Request(ret.Key, number: "175246"));

        Assert.Equal(SapInvoiceSyncService.IncompleteCustomerNoteMessage, (await ReloadAsync(ret.Key)).SapCancelPendingReason);
    }

    // ---------------------------------------------------------------- Transmitir × Informar

    [Fact]
    public async Task Transmit_after_the_customer_note_was_informed_is_refused_without_calling_sap()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Inform().InformAsync(Request(ret.Key), "tester");
        var lookups = _sap.CreditMemoLookups;
        _s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => IssueService().IssueAsync(ret.Key, "tester", null));

        Assert.Equal(SalesReturnInformTaxDocumentService.AlreadyInformedMessage, e.Message);
        Assert.Single(_sap.ConvertedDrafts);
        Assert.Equal(lookups, _sap.CreditMemoLookups);
        var saved = await ReloadAsync(ret.Key);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        AssertNeverTwoLiveDrafts();
    }

    [Fact]
    public async Task Informed_note_cannot_be_removed_in_sapb1()
    {
        var ret = await ConfirmedReturnAsync();
        _sap.CreditMemoAfterConvert = CustomerCreditMemo();
        await Inform().InformAsync(Request(ret.Key), "tester");

        Assert.False(TaxDocument().AllowsRemoval);
        var e = await Assert.ThrowsAsync<DefaultException>(() => Inform().RemoveAsync(ret.Key, "tester"));

        Assert.Equal(SalesReturnInformTaxDocumentService.RemovalNotAllowedMessage, e.Message);
        Assert.True((await ReloadAsync(ret.Key)).TaxDocumentIssuedByThirdParty);
        AssertNeverTwoLiveDrafts();
    }
}
