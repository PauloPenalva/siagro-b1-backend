using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Situação da NF-e lida pela API do TaxPlus (GAC-1226), com as respostas reais capturadas.</summary>
public class TaxPlusApiFiscalDocumentSourceTests
{
    private const string TaxId = "11735975000265";

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sap", "Fixtures", "TaxPlus", name), Encoding.UTF8);

    private sealed class FixtureHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>Documento real da fixture, lido pelo cliente verdadeiro.</summary>
    private static async Task<TaxPlusDocument> RealDocument(string fixture, Func<string, string>? edit = null)
    {
        var json = edit == null ? Fixture(fixture) : edit(Fixture(fixture));
        var client = new TaxPlusApiClient(new HttpClient(new FixtureHandler(json)),
            new TaxPlusApiOptions("http://taxplus.local/", "t", "SBO_X"));
        return (await client.GetDocumentAsync("x"))!;
    }

    private sealed class FakeApi : ITaxPlusApiClient
    {
        public Dictionary<string, TaxPlusDocument> Documents { get; } = [];
        public Dictionary<string, Exception> Failures { get; } = [];
        public Dictionary<string, byte[]> Xml { get; } = [];
        public List<string> Queried { get; } = [];

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", TaxId, "Filial")]);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            Queried.Add(batchId);
            if (Failures.TryGetValue(batchId, out var ex)) throw ex;
            return Task.FromResult(Documents.GetValueOrDefault(batchId));
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default) => Task.FromResult(Xml[batchId]);
        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static TaxPlusApiFiscalDocumentSource NewSource(ITaxPlusApiClient api, SapErpDbContext sap, AppDbContext app,
        Microsoft.Extensions.Logging.ILogger<TaxPlusApiFiscalDocumentSource>? logger = null) =>
        new(api, new TaxPlusBatchResolver(), new TaxPlusInvoiceProbeBuilder(sap, app),
            logger ?? NullLogger<TaxPlusApiFiscalDocumentSource>.Instance);

    private static Task<TaxPlusApiFiscalDocumentSource> CreateSource(FakeApi api, params (int DocEntry, int Serial)[] invoices) =>
        CreateSource(api, null, invoices);

    private static async Task<TaxPlusApiFiscalDocumentSource> CreateSource(FakeApi api,
        Microsoft.Extensions.Logging.ILogger<TaxPlusApiFiscalDocumentSource>? logger, params (int DocEntry, int Serial)[] invoices)
    {
        var sap = SapLookupTestContext.Create();
        foreach (var (docEntry, serial) in invoices)
            sap.SapInvoices.Add(new SapInvoice { DocEntry = docEntry, CardCode = "C004587", Serial = serial, BPLId = 7 });
        await sap.SaveChangesAsync();
        var app = new AppDbContext(TestDb.Options($"src-{Guid.NewGuid()}"));
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = TaxId });
        await app.SaveChangesAsync();
        return NewSource(api, sap, app, logger);
    }

    [Fact]
    public async Task Map_authorized_fills_key_protocol_date_and_first_line_of_the_reason()
    {
        var info = TaxPlusApiFiscalDocumentSource.Map(await RealDocument("consultar-authorized.json"));

        Assert.Equal(310027, info.DocEntry);
        Assert.True(info.Authorized);
        Assert.False(info.Cancelled);
        Assert.False(info.Rejected);
        Assert.True(info.CompanyScoped);
        Assert.Equal("35261111735975000265550010001982361835483678", info.AccessKey);
        Assert.Equal("135260011017951", info.Protocol);
        Assert.Equal(new DateTime(2026, 11, 27, 21, 35, 0), info.AuthorizedAt);
        Assert.StartsWith("Cód. 100", info.StatusReason);
        Assert.DoesNotContain('\n', info.StatusReason);
    }

    [Fact]
    public async Task Map_cancelled_is_cancelled_not_rejected_and_keeps_the_authorization()
    {
        var info = TaxPlusApiFiscalDocumentSource.Map(await RealDocument("consultar-cancelled.json"));

        Assert.True(info.Cancelled);
        Assert.False(info.Rejected);
        Assert.False(info.Authorized);
        Assert.NotNull(info.Protocol);
        Assert.NotNull(info.AuthorizedAt);
    }

    [Fact]
    public async Task Map_rejected_uses_the_latest_entry_of_the_same_status_as_reason()
    {
        var info = TaxPlusApiFiscalDocumentSource.Map(await RealDocument("consultar-rejected.json"));

        Assert.True(info.Rejected);
        Assert.False(info.Authorized);
        Assert.False(info.Cancelled);
        Assert.Equal("[O Certificado está vencido!]", info.StatusReason);
        Assert.Null(info.Protocol);
        Assert.False(info.Denied);
    }

    /// <summary>GAC-1226 fatia 4: Uso Denegado (25) é rejeitada E denegada; o motivo é o da mesma situação.</summary>
    [Fact]
    public async Task Map_status_25_is_rejected_and_denied()
    {
        var document = await RealDocument("consultar-rejected.json",
            json => json.Replace("\"statusId\":\"12\"", "\"statusId\":\"25\""));

        var info = TaxPlusApiFiscalDocumentSource.Map(document);

        Assert.True(info.Rejected);
        Assert.True(info.Denied);
        Assert.Equal("[O Certificado está vencido!]", info.StatusReason);
    }

    [Fact]
    public async Task Map_status_8_is_not_authorized_nor_cancelled()
    {
        var document = await RealDocument("consultar-authorized.json",
            json => json.Replace("\"statusId\":\"4\",\"companyId\"", "\"statusId\":\"8\",\"companyId\""));

        var info = TaxPlusApiFiscalDocumentSource.Map(document);

        Assert.Equal(8, document.StatusId);
        Assert.False(info.Authorized);
        Assert.False(info.Cancelled);
        Assert.Equal("135260011017951", info.Protocol);
    }

    [Fact]
    public void QueriesPerDocument_is_true_only_for_the_api_source()
    {
        var source = NewSource(new FakeApi(), SapLookupTestContext.Create(), new AppDbContext(TestDb.Options("q")));

        Assert.True(source.QueriesPerDocument);
        Assert.True(source.IsAvailable);
        Assert.False(((ISapFiscalDocumentSource)new NullSapFiscalDocumentSource()).QueriesPerDocument);
        Assert.False(((ISapFiscalDocumentSource)new InvOneFiscalDocumentSource(null!)).QueriesPerDocument);
    }

    [Fact]
    public async Task GetAll_skips_the_invoice_that_fails_transiently_and_keeps_the_others()
    {
        var api = new FakeApi();
        var authorized = await RealDocument("consultar-authorized.json");
        api.Documents["9313310027"] = authorized;
        api.Documents["9313310029"] = authorized with { BatchId = "9313310029", DocEntry = 310029, Number = "198238" };
        api.Failures["9313310028"] = new TaxPlusApiException("503", transient: true);
        var source = await CreateSource(api, (310027, 198236), (310028, 198237), (310029, 198238));
        SapInvoiceRef[] refs = [new(310027, 7), new(310028, 7), new(310029, 7)];

        var all = await source.GetAllForInvoicesAsync(refs);
        var single = await source.GetForInvoicesAsync(refs);

        Assert.Equal([310027, 310029], all.Keys.OrderBy(k => k));
        Assert.Single(all[310027]);
        Assert.Equal([310027, 310029], single.Keys.OrderBy(k => k));
        Assert.True(single[310027].Authorized);
    }

    [Fact]
    public async Task GetInvoicePurposes_reads_finNFe_from_the_plain_xml()
    {
        var api = new FakeApi();
        api.Documents["9313310027"] = await RealDocument("consultar-authorized.json");
        api.Xml["9313310027"] =
            Encoding.UTF8.GetBytes("<nfeProc><NFe><infNFe><ide><finNFe>4</finNFe></ide></infNFe></NFe></nfeProc>");
        var source = await CreateSource(api, (310027, 198236));

        var result = await source.GetInvoicePurposesAsync([new SapInvoiceRef(310027, 7)]);

        Assert.Equal("4", result[310027]);
    }

    // ---------- I5 (revisão final): disjuntor para a API pendurada ----------

    private static (int DocEntry, int Serial)[] FiveInvoices() =>
        [(310031, 198241), (310032, 198242), (310033, 198243), (310034, 198244), (310035, 198245)];

    private static SapInvoiceRef[] FiveRefs() => FiveInvoices().Select(i => new SapInvoiceRef(i.DocEntry, 7)).ToArray();

    [Fact]
    public async Task I5_three_transient_failures_in_a_row_stop_asking_the_rest_with_a_single_warning()
    {
        var api = new FakeApi();
        foreach (var (docEntry, _) in FiveInvoices())
            api.Failures[$"9313{docEntry}"] = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", transient: true);
        var logger = new TestLogger<TaxPlusApiFiscalDocumentSource>();
        var source = await CreateSource(api, logger, FiveInvoices());

        var all = await source.GetAllForInvoicesAsync(FiveRefs());

        Assert.Empty(all);
        Assert.Equal(["9313310031", "9313310032", "9313310033"], api.Queried);
        Assert.Equal(3, TaxPlusApiFiscalDocumentSource.ConsecutiveTransientFailureLimit);
        Assert.Single(logger.Entries, e => e.Message.Contains("restante"));
    }

    [Fact]
    public async Task I5_non_transient_failures_do_not_trip_the_breaker()
    {
        var api = new FakeApi();
        foreach (var (docEntry, _) in FiveInvoices())
            api.Failures[$"9313{docEntry}"] = new TaxPlusApiException("O TaxPlus recusou a requisição (HTTP 400).", transient: false);
        var source = await CreateSource(api, FiveInvoices());

        await source.GetAllForInvoicesAsync(FiveRefs());

        Assert.Equal(5, api.Queried.Count);
    }

    [Fact]
    public async Task I5_an_answer_between_transient_failures_resets_the_count()
    {
        var api = new FakeApi();
        var authorized = await RealDocument("consultar-authorized.json");
        var transient = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", transient: true);
        api.Failures["9313310031"] = transient;
        api.Failures["9313310032"] = transient;
        api.Documents["9313310033"] = authorized with { BatchId = "9313310033", DocEntry = 310033, Number = "198243" };
        api.Failures["9313310034"] = transient;
        api.Failures["9313310035"] = transient;
        var source = await CreateSource(api, FiveInvoices());

        var all = await source.GetAllForInvoicesAsync(FiveRefs());

        Assert.Equal(5, api.Queried.Count);
        Assert.Equal([310033], all.Keys);
    }

    // ---------- tarefa 12, revisão 1: falha x resposta ("não encontrada" é resposta) ----------

    /// <summary>
    /// Só a falha da API (timeout, erro HTTP, resposta inválida) vai para <c>LastFailedDocEntries</c>. "Não encontrada",
    /// nota sem probe e entidade que não confirma são respostas: ficam fora do resultado e fora das falhas.
    /// </summary>
    [Fact]
    public async Task Only_api_failures_are_reported_as_failed()
    {
        var api = new FakeApi();
        var authorized = await RealDocument("consultar-authorized.json");
        api.Documents["9313310031"] = authorized with { BatchId = "9313310031", DocEntry = 310031, Number = "198241" };
        // 310032: a API respondeu que o lote não existe. 310035: o lote existe mas é de outra nota (não confirma).
        api.Documents["9313310035"] = authorized with { BatchId = "9313310035", DocEntry = 310035, Number = "999999" };
        api.Failures["9313310033"] = new TaxPlusApiException("O TaxPlus devolveu uma resposta inválida.", transient: false);
        api.Failures["9313310034"] = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", transient: true);
        var source = await CreateSource(api, FiveInvoices());

        var all = await source.GetAllForInvoicesAsync([.. FiveRefs(), new SapInvoiceRef(399999, 7)]);

        Assert.Equal([310031], all.Keys);
        Assert.Equal([310033, 310034], source.LastFailedDocEntries.Order());
    }

    /// <summary>Disjuntor aberto: as notas que nem foram perguntadas também ficaram sem resposta por falha.</summary>
    [Fact]
    public async Task Open_circuit_reports_the_notes_not_asked_as_failed()
    {
        var api = new FakeApi();
        foreach (var (docEntry, _) in FiveInvoices())
            api.Failures[$"9313{docEntry}"] = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", transient: true);
        var source = await CreateSource(api, FiveInvoices());

        await source.GetForInvoicesAsync(FiveRefs());

        Assert.Equal(3, api.Queried.Count);
        Assert.Equal(FiveInvoices().Select(i => i.DocEntry), source.LastFailedDocEntries.Order());
    }

    /// <summary>Cada consulta começa sem falhas: a anterior não contamina a seguinte.</summary>
    [Fact]
    public async Task Each_query_starts_with_no_failures()
    {
        var api = new FakeApi();
        api.Failures["9313310031"] = new TaxPlusApiException("O TaxPlus recusou a requisição (HTTP 500).", transient: true);
        var source = await CreateSource(api, FiveInvoices());

        await source.GetForInvoicesAsync([new SapInvoiceRef(310031, 7)]);
        Assert.Equal([310031], source.LastFailedDocEntries);

        await source.GetForCreditMemosAsync([new SapInvoiceRef(310032, 7)]);
        Assert.Empty(source.LastFailedDocEntries);
    }

    /// <summary>As fontes de banco e a nula nunca têm falha por nota: falha delas derruba a consulta inteira.</summary>
    [Fact]
    public void Batch_sources_report_no_failed_notes()
    {
        Assert.Empty(((ISapFiscalDocumentSource)new NullSapFiscalDocumentSource()).LastFailedDocEntries);
        Assert.Empty(((ISapFiscalDocumentSource)new InvOneFiscalDocumentSource(null!)).LastFailedDocEntries);
    }

    // ---------- GAC-1226 fatia 2: nota de crédito da devolução (lote tipo 14) ----------

    /// <summary>Fonte com notas de crédito no ORIN (DocEntry próprio) e a filial 7 (Pilar).</summary>
    private static async Task<TaxPlusApiFiscalDocumentSource> CreateCreditMemoSource(FakeApi api,
        params (int DocEntry, int Serial)[] creditMemos)
    {
        var sap = SapLookupTestContext.Create();
        foreach (var (docEntry, serial) in creditMemos)
            sap.SapCreditMemos.Add(new SapCreditMemo { DocEntry = docEntry, CardCode = "C004587", Serial = serial, BPLId = 7 });
        await sap.SaveChangesAsync();
        var app = new AppDbContext(TestDb.Options($"src-{Guid.NewGuid()}"));
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = TaxId });
        await app.SaveChangesAsync();
        return NewSource(api, sap, app);
    }

    /// <summary>
    /// Retorno real (30/11/2026, base de teste) da nota de crédito própria 18785 transmitida pelo add-on: tipo 14, situação
    /// 5, rejeição 267 porque a nota de saída base nunca foi autorizada.
    /// </summary>
    [Fact]
    public async Task Map_rejected_credit_memo_carries_the_267_reason()
    {
        var document = await RealDocument("consultar-rejected-credit-memo.json");

        var info = TaxPlusApiFiscalDocumentSource.Map(document);

        Assert.Equal(18785, info.DocEntry);
        Assert.True(info.Rejected);
        Assert.False(info.Authorized);
        Assert.False(info.Cancelled);
        Assert.Equal("Cód. 267 - Rejeição: Chave de Acesso referenciada inexistente [nRef: 1]", info.StatusReason);
        Assert.Equal("35261111735975000265550010001982401540468919", info.AccessKey);
    }

    [Fact]
    public async Task GetForCreditMemos_asks_the_type_14_batch_with_the_orin_data()
    {
        var api = new FakeApi();
        api.Documents["931418785"] = await RealDocument("consultar-rejected-credit-memo.json");
        var source = await CreateCreditMemoSource(api, (18785, 198240));

        var result = await source.GetForCreditMemosAsync([new SapInvoiceRef(18785, 7)]);

        Assert.Equal(["931418785"], api.Queried);
        Assert.True(result[18785].Rejected);
        Assert.StartsWith("Cód. 267", result[18785].StatusReason);
    }

    [Fact]
    public async Task GetForCreditMemos_three_transient_failures_in_a_row_stop_asking_the_rest()
    {
        var api = new FakeApi();
        var memos = Enumerable.Range(18781, 5).Select(d => (d, 198240 + d - 18781)).ToArray();
        foreach (var (docEntry, _) in memos)
            api.Failures[$"9314{docEntry}"] = new TaxPlusApiException("TaxPlus indisponível, tente novamente.", transient: true);
        var source = await CreateCreditMemoSource(api, memos);

        var result = await source.GetForCreditMemosAsync(memos.Select(m => new SapInvoiceRef(m.Item1, 7)).ToList());

        Assert.Empty(result);
        Assert.Equal(["931418781", "931418782", "931418783"], api.Queried);
    }

    // ---------- GAC-1226 fatia 4: nota de entrada própria (lote tipo 18) ----------

    [Fact]
    public async Task GetForPurchaseInvoices_asks_the_type_18_batch_with_the_opch_data()
    {
        var api = new FakeApi();
        api.Documents["9318139138"] = (await RealDocument("consultar-rejected-credit-memo.json")) with { BatchId = "9318139138", DocEntry = 139138 };
        var sap = SapLookupTestContext.Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 139138, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 139138, CardCode = "C004587", Serial = 198240, BPLId = 7 });
        await sap.SaveChangesAsync();
        var app = new AppDbContext(TestDb.Options($"src-{Guid.NewGuid()}"));
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = TaxId });
        await app.SaveChangesAsync();
        var source = NewSource(api, sap, app);

        var result = await source.GetForPurchaseInvoicesAsync([new SapInvoiceRef(139138, 7)]);

        Assert.True(source.KnowsPurchaseInvoices);
        Assert.Equal(["9318139138"], api.Queried);
        Assert.True(result[139138].Rejected);
    }

    // ---------- GAC-1226 fatia 5: nota de crédito de fornecedor (ORPC, lote tipo 19) ----------

    /// <summary>Sonda uma ORPC 1687 (a OPCH 1687 de outro fornecedor existe e nunca pode ser lida) e devolve a fonte.</summary>
    private static async Task<TaxPlusApiFiscalDocumentSource> CreatePurchaseCreditNoteSource(FakeApi api)
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 1687, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        sap.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote { DocEntry = 1687, CardCode = "F000123", Serial = 500, BPLId = 7 });
        await sap.SaveChangesAsync();
        var app = new AppDbContext(TestDb.Options($"src-{Guid.NewGuid()}"));
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = TaxId });
        await app.SaveChangesAsync();
        return NewSource(api, sap, app);
    }

    private static async Task<TaxPlusDocument> PurchaseCreditNoteDocument(string fixture) =>
        (await RealDocument(fixture)) with { BatchId = "93191687", DocEntry = 1687, CardCode = "F000123", Number = "500" };

    [Fact]
    public async Task GetForPurchaseCreditNotes_asks_the_type_19_batch_and_never_reads_the_opch_with_the_same_doc_entry()
    {
        var api = new FakeApi();
        api.Documents["93191687"] = await PurchaseCreditNoteDocument("consultar-authorized.json");
        var source = await CreatePurchaseCreditNoteSource(api);

        var result = await source.GetForPurchaseCreditNotesAsync([new SapInvoiceRef(1687, 7)]);

        Assert.True(source.KnowsPurchaseCreditNotes);
        Assert.Equal(["93191687"], api.Queried);
        Assert.True(result[1687].Authorized);
        Assert.False(result[1687].Rejected);
    }

    [Fact]
    public async Task GetForPurchaseCreditNotes_maps_rejected_and_cancelled()
    {
        var rejectedApi = new FakeApi();
        rejectedApi.Documents["93191687"] = await PurchaseCreditNoteDocument("consultar-rejected.json");
        var rejected = await (await CreatePurchaseCreditNoteSource(rejectedApi))
            .GetForPurchaseCreditNotesAsync([new SapInvoiceRef(1687, 7)]);

        var cancelledApi = new FakeApi();
        cancelledApi.Documents["93191687"] = await PurchaseCreditNoteDocument("consultar-cancelled.json");
        var cancelled = await (await CreatePurchaseCreditNoteSource(cancelledApi))
            .GetForPurchaseCreditNotesAsync([new SapInvoiceRef(1687, 7)]);

        Assert.True(rejected[1687].Rejected);
        Assert.False(rejected[1687].Authorized);
        Assert.True(cancelled[1687].Cancelled);
        Assert.False(cancelled[1687].Rejected);
    }
}
