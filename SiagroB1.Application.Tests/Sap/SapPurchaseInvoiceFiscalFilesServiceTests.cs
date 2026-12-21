using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>XML e DANFE da contra-nota emitida pelo SAP, pela API do TaxPlus, lote tipo 18 (GAC-1226 fatia 4).</summary>
public class SapPurchaseInvoiceFiscalFilesServiceTests
{
    private const string AccessKey = "35261112345678000199550010001982471000000017";
    private const int DocEntry = 139138;
    private const string BatchId = "93" + "18" + "139138";

    private sealed class FakeApi : ITaxPlusApiClient
    {
        public List<string> Queried { get; } = [];
        public List<string> FileBatches { get; } = [];

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", "12345678000199", "Filial")]);

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            Queried.Add(batchId);
            TaxPlusDocument? doc = batchId == BatchId
                ? new TaxPlusDocument(batchId, 4, DocEntry, AccessKey, "198247", "1", "F001", [])
                : null;
            return Task.FromResult(doc);
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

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

        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static async Task<(SapPurchaseInvoiceFiscalFilesService Service, FakeApi Api, Guid Key)> Create(
        Action<PurchaseInvoice>? adjust = null)
    {
        var sap = SapLookupTestContext.Create();
        var app = new AppDbContext(TestDb.Options($"purchase-fiscal-files-{Guid.NewGuid()}"));
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice
            { DocEntry = DocEntry, DocNum = 7001, CardCode = "F001", Serial = 198247, SeriesStr = "1", BPLId = 3, Canceled = "N" });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = "12345678000199" });
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "3", CardCode = "F001", InvoiceNumber = "DE000124",
            IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, ProducerInvoiceKey = Guid.NewGuid(),
            InvoiceStatus = InvoiceStatus.Confirmed, NfeStatus = NfeStatus.Authorized, ChaveNFe = AccessKey,
            SapDocEntry = DocEntry,
        };
        adjust?.Invoke(invoice);
        app.PurchaseInvoices.Add(invoice);
        await app.SaveChangesAsync();

        var api = new FakeApi();
        var service = new SapPurchaseInvoiceFiscalFilesService(app, api,
            new TaxPlusSalesInvoiceLocator(api, new TaxPlusBatchResolver(), new TaxPlusInvoiceProbeBuilder(sap, app)));
        return (service, api, invoice.Key);
    }

    [Fact]
    public async Task GetXml_authorized_asks_for_the_type_18_batch_and_names_the_file_after_the_key()
    {
        var (service, api, key) = await Create();

        var (bytes, name) = await service.GetXmlAsync(key);

        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.Equal($"{AccessKey}-procNFe.xml", name);
        Assert.Equal([BatchId], api.FileBatches);
    }

    [Fact]
    public async Task GetDanfe_authorized_asks_for_the_type_18_batch_and_names_the_file_after_the_key()
    {
        var (service, api, key) = await Create();

        var (bytes, name) = await service.GetDanfeAsync(key);

        Assert.Equal(new byte[] { 9, 8 }, bytes);
        Assert.Equal($"{AccessKey}.pdf", name);
        Assert.Equal([BatchId], api.FileBatches);
    }

    [Fact]
    public async Task Cancelled_counter_note_still_offers_the_files()
    {
        var (service, _, key) = await Create(i => i.NfeStatus = NfeStatus.Cancelled);

        var (_, name) = await service.GetXmlAsync(key);

        Assert.Equal($"{AccessKey}-procNFe.xml", name);
    }

    [Theory]
    [InlineData(DocumentIssuerType.ThirdParty)]
    [InlineData(DocumentIssuerType.Own)]
    public async Task Document_without_sap_doc_entry_is_refused(DocumentIssuerType issuer)
    {
        var (service, api, key) = await Create(i => { i.SapDocEntry = null; i.IssuerType = issuer; });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage, ex.Message);
        Assert.False(await service.AppliesToAsync(key));
        Assert.Empty(api.FileBatches);
    }

    [Fact]
    public async Task Not_authorized_is_refused_without_calling_the_api()
    {
        var (service, api, key) = await Create(i => i.NfeStatus = NfeStatus.Processing);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetDanfeAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage, ex.Message);
        Assert.Empty(api.Queried);
    }

    [Fact]
    public async Task Counter_note_with_sap_doc_entry_applies()
    {
        var (service, _, key) = await Create();

        Assert.True(await service.AppliesToAsync(key));
    }

    [Fact]
    public async Task Unknown_key_is_not_found()
    {
        var (service, _, _) = await Create();

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetXmlAsync(Guid.NewGuid()));
    }
}
