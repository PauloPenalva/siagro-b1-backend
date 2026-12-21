using System.Net;
using System.Text;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Lote da nota no TaxPlus (GAC-1226): descobre a entidade emissora da filial e confirma a nota.</summary>
public class TaxPlusBatchResolverTests
{
    private const string BranchTaxId = "12345678000199";

    private sealed class FakeApi : ITaxPlusApiClient
    {
        public List<TaxPlusIssuer> Issuers { get; } = [];
        public Dictionary<string, TaxPlusDocument> Documents { get; } = [];
        public Dictionary<string, Exception> Failures { get; } = [];
        public List<string> Queried { get; } = [];

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>(Issuers);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            Queried.Add(batchId);
            if (Failures.TryGetValue(batchId, out var ex)) throw ex;
            return Task.FromResult(Documents.GetValueOrDefault(batchId));
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static TaxPlusDocument Doc(string batchId, int docEntry = 310028, string? cardCode = "C001",
        string? number = "000123", string? key = null) =>
        new(batchId, 4, docEntry, key, number, "1", cardCode, []);

    private static TaxPlusInvoiceProbe Probe(int? branchId = 1, string? serial = "123", string? key = null,
        string? taxId = BranchTaxId) =>
        new(310028, branchId, "C001", serial, key, taxId);

    private static FakeApi TwoIssuers()
    {
        var api = new FakeApi();
        api.Issuers.Add(new TaxPlusIssuer("3", "12.345.678/0001-99", "Matriz"));
        api.Issuers.Add(new TaxPlusIssuer("93", BranchTaxId, "Filial"));
        api.Issuers.Add(new TaxPlusIssuer("7", "99999999000100", "Outra"));
        return api;
    }

    [Fact]
    public void BatchId_ConcatenatesWithoutSeparator() =>
        Assert.Equal("9313310028", TaxPlusBatchResolver.BatchId("93", 13, 310028));

    [Fact]
    public async Task Resolve_TwoCandidates_OnlyOneReturnsInvoice_PicksItAndCachesBranch()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028");
        var resolver = new TaxPlusBatchResolver();

        var result = await resolver.ResolveAsync(api, Probe());
        Assert.NotNull(result);
        Assert.Equal("9313310028", result!.Value.BatchId);
        Assert.Equal(["313310028", "9313310028"], api.Queried);

        api.Queried.Clear();
        var again = await resolver.ResolveAsync(api, Probe());
        Assert.Equal("9313310028", again!.Value.BatchId);
        Assert.Single(api.Queried);
    }

    [Fact]
    public async Task Resolve_NoneConfirms_ReturnsNullAndDoesNotCache()
    {
        var api = TwoIssuers();
        var resolver = new TaxPlusBatchResolver();

        Assert.Null(await resolver.ResolveAsync(api, Probe()));
        api.Queried.Clear();
        Assert.Null(await resolver.ResolveAsync(api, Probe()));
        Assert.Equal(2, api.Queried.Count);
    }

    [Fact]
    public async Task Resolve_DifferentCardCode_DoesNotConfirm()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", cardCode: "OUTRO");
        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe()));
    }

    [Fact]
    public async Task Resolve_DifferentDocEntry_DoesNotConfirm()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", docEntry: 1);
        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe()));
    }

    [Fact]
    public async Task Resolve_NumberDiffersButAccessKeyMatches_Confirms()
    {
        var key = new string('1', 44);
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", number: "999", key: key);
        var result = await new TaxPlusBatchResolver().ResolveAsync(api, Probe(serial: "123", key: key));
        Assert.NotNull(result);
    }

    [Fact]
    public async Task Resolve_NumberDiffersAndNoKeyMatch_DoesNotConfirm()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", number: "999", key: new string('2', 44));
        var result = await new TaxPlusBatchResolver().ResolveAsync(api, Probe(serial: "123", key: new string('1', 44)));
        Assert.Null(result);
    }

    [Fact]
    public async Task Resolve_SingleCandidate_StillNeedsConfirmation()
    {
        var api = new FakeApi();
        api.Issuers.Add(new TaxPlusIssuer("93", BranchTaxId, null));
        api.Documents["9313310028"] = Doc("9313310028", cardCode: "OUTRO");
        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe()));
    }

    [Fact]
    public async Task Resolve_TransientFailure_Propagates()
    {
        var api = TwoIssuers();
        api.Failures["313310028"] = new TaxPlusApiException("fora do ar", transient: true);
        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => new TaxPlusBatchResolver().ResolveAsync(api, Probe()));
        Assert.True(ex.Transient);
    }

    [Fact]
    public async Task Resolve_BranchWithoutTaxId_ReturnsNull()
    {
        var api = TwoIssuers();
        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe(taxId: null)));
        Assert.Empty(api.Queried);
    }

    [Fact]
    public async Task Resolve_TaxIdFromAccessKey_WhenBranchTaxIdEmpty()
    {
        var key = "35" + "2611" + BranchTaxId + "55" + new string('0', 22);
        Assert.Equal(44, key.Length);
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", key: key);
        var result = await new TaxPlusBatchResolver().ResolveAsync(api, Probe(taxId: "", key: key));
        Assert.Equal("9313310028", result!.Value.BatchId);
    }

    [Fact]
    public async Task Resolve_NoCandidate_ReturnsNull()
    {
        var api = new FakeApi();
        api.Issuers.Add(new TaxPlusIssuer("7", "99999999000100", null));
        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe()));
        Assert.Empty(api.Queried);
    }

    [Fact]
    public async Task Resolve_NullBranchId_IsNeverCached()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028");
        var resolver = new TaxPlusBatchResolver();

        await resolver.ResolveAsync(api, Probe(branchId: null));
        api.Queried.Clear();
        await resolver.ResolveAsync(api, Probe(branchId: null));
        Assert.Equal(2, api.Queried.Count);
    }

    [Fact]
    public async Task Resolve_NumberComparisonIgnoresLeadingZerosAndSpaces()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", number: " 000123 ");
        Assert.NotNull(await new TaxPlusBatchResolver().ResolveAsync(api, Probe(serial: "0123")));
    }

    [Fact]
    public async Task Resolve_CachedIssuerNoLongerConfirms_FallsBackToSearch()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028");
        var resolver = new TaxPlusBatchResolver();
        await resolver.ResolveAsync(api, Probe());

        api.Documents.Clear();
        Assert.Null(await resolver.ResolveAsync(api, Probe()));
    }

    // ---------- I3 (revisão final): chave obrigatória quando conhecida; mais de uma candidata confirmando = nenhuma ----------

    [Fact]
    public async Task I3_known_keys_that_differ_do_not_confirm_even_with_the_same_number()
    {
        var api = TwoIssuers();
        api.Documents["9313310028"] = Doc("9313310028", number: "123", key: new string('2', 44));

        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, Probe(serial: "123", key: new string('1', 44))));
    }

    [Fact]
    public async Task I3_more_than_one_candidate_confirming_returns_null_logs_and_does_not_cache()
    {
        var api = new FakeApi();
        api.Issuers.Add(new TaxPlusIssuer("3", BranchTaxId, "Produção"));
        api.Issuers.Add(new TaxPlusIssuer("93", BranchTaxId, "Teste"));
        api.Documents["313310028"] = Doc("313310028");
        api.Documents["9313310028"] = Doc("9313310028");
        var logger = new TestLogger<TaxPlusBatchResolver>();
        var resolver = new TaxPlusBatchResolver(logger);

        Assert.Null(await resolver.ResolveAsync(api, Probe()));
        Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);

        api.Queried.Clear();
        Assert.Null(await resolver.ResolveAsync(api, Probe()));
        Assert.Equal(["313310028", "9313310028"], api.Queried);
    }

    private sealed class FixtureHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>
    /// Espelho da verificação real (T11, 30/11/2026): a lista real tem as entidades 3 (produção) e 93 (teste) com o CNPJ
    /// 11.735.975/0002-65; o lote da 3 devolve a cópia de produção (mesmo DocEntry, cliente e número, outra chave) e só a
    /// 93 tem a nota de teste. Resultado: 93.
    /// </summary>
    [Fact]
    public async Task I3_real_issuer_list_with_production_and_test_for_the_same_cnpj_confirms_93()
    {
        const string pilarTaxId = "11735975000265";
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sap", "Fixtures", "TaxPlus", "entidadesemissoras.json"),
            Encoding.UTF8);
        var realClient = new TaxPlusApiClient(new HttpClient(new FixtureHandler(json)),
            new TaxPlusApiOptions("http://taxplus.local/", "t", "SBO_X"));
        var api = new FakeApi();
        api.Issuers.AddRange(await realClient.GetIssuersAsync());
        var testKey = "35261111735975000265550010001982361835483678";
        var productionKey = "35261111735975000265550010001982361000000017";
        api.Documents["313310028"] = Doc("313310028", number: "198236", key: productionKey);
        api.Documents["9313310028"] = Doc("9313310028", number: "198236", key: testKey);
        var resolver = new TaxPlusBatchResolver();

        var result = await resolver.ResolveAsync(api, new TaxPlusInvoiceProbe(310028, 2, "C001", "198236", testKey, pilarTaxId));

        Assert.Equal(["313310028", "9313310028"], api.Queried);
        Assert.Equal("9313310028", result!.Value.BatchId);
    }

    // ---------- GAC-1226 fatia 2: nota de crédito da devolução (lote tipo 14) ----------

    private static TaxPlusInvoiceProbe CreditMemoProbe(string? serial = "123", string? key = null) =>
        new(18785, 1, "C001", serial, key, BranchTaxId, SapMarketingDocument.CreditMemo);

    [Fact]
    public async Task Credit_memo_is_asked_with_batch_type_14_and_never_13()
    {
        var api = TwoIssuers();
        api.Documents["931418785"] = Doc("931418785", docEntry: 18785);
        // A nota de saída com o mesmo DocEntry nunca é perguntada.
        api.Documents["931318785"] = Doc("931318785", docEntry: 18785);

        var result = await new TaxPlusBatchResolver().ResolveAsync(api, CreditMemoProbe());

        Assert.Equal("931418785", result!.Value.BatchId);
        Assert.Equal(["31418785", "931418785"], api.Queried);
    }

    [Fact]
    public async Task Credit_memo_confirming_in_more_than_one_issuer_returns_null()
    {
        var api = new FakeApi();
        api.Issuers.Add(new TaxPlusIssuer("3", BranchTaxId, "Produção"));
        api.Issuers.Add(new TaxPlusIssuer("93", BranchTaxId, "Teste"));
        api.Documents["31418785"] = Doc("31418785", docEntry: 18785);
        api.Documents["931418785"] = Doc("931418785", docEntry: 18785);

        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, CreditMemoProbe()));
    }

    [Fact]
    public async Task Credit_memo_with_known_keys_that_differ_does_not_confirm()
    {
        var api = TwoIssuers();
        api.Documents["931418785"] = Doc("931418785", docEntry: 18785, number: "123", key: new string('2', 44));

        Assert.Null(await new TaxPlusBatchResolver().ResolveAsync(api, CreditMemoProbe(key: new string('1', 44))));
    }
}
