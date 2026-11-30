using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Interfaces;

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

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static TaxPlusDocument Doc(string batchId, int docEntry = 310028, string? cardCode = "C001",
        string? number = "000123", string? key = null) =>
        new(batchId, 4, docEntry, key, number, "1", cardCode, false, []);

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
}
