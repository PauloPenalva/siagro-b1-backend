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

/// <summary>XML e DANFE da nota de saída pela API do TaxPlus, só para NF-e autorizada (GAC-1226).</summary>
public class SapSalesInvoiceFiscalFilesServiceTests
{
    private const string AccessKey = "35261112345678000199550010001982361000000015";
    private const string BatchId = "93" + "13" + "310027";

    private sealed class FakeApi : ITaxPlusApiClient
    {
        public Exception? Failure { get; set; }
        public int FileCalls { get; private set; }
        public List<string> FileBatches { get; } = [];

        public Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaxPlusIssuer>>([new TaxPlusIssuer("93", "12345678000199", "Filial")]);

        /// <summary>Outros documentos do TaxPlus por lote (ex.: a nota de crédito da devolução, lote tipo 14).</summary>
        public Dictionary<string, TaxPlusDocument> Documents { get; } = [];

        public List<string> Queried { get; } = [];

        public Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default)
        {
            if (Failure != null) throw Failure;
            Queried.Add(batchId);
            if (Documents.TryGetValue(batchId, out var other)) return Task.FromResult<TaxPlusDocument?>(other);
            TaxPlusDocument? doc = batchId == BatchId
                ? new TaxPlusDocument(batchId, 4, 310027, AccessKey, "198236", "1", "C004587", [])
                : null;
            return Task.FromResult(doc);
        }

        public Task<TaxPlusDocument?> GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default)
        {
            FileCalls++; FileBatches.Add(batchId);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }

        public Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default)
        {
            FileCalls++; FileBatches.Add(batchId);
            return Task.FromResult(new byte[] { 9, 8 });
        }

        public Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static async Task<(SapSalesInvoiceFiscalFilesService Service, FakeApi Api, Guid Key)> Create(
        NfeStatus status = NfeStatus.Authorized, int? sapDocEntry = 310027, bool withSapRow = true,
        string accessKey = AccessKey)
    {
        var sap = SapLookupTestContext.Create();
        var app = new AppDbContext(TestDb.Options($"fiscal-files-{Guid.NewGuid()}"));
        if (withSapRow)
        {
            sap.SapInvoices.Add(new SapInvoice { DocEntry = 310027, CardCode = "C004587", Serial = 198236, BPLId = 7 });
            await sap.SaveChangesAsync();
        }
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "12345678000199" });
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C004587", BranchCode = "7", NfeStatus = status, ChaveNFe = accessKey,
            SapDocEntry = sapDocEntry,
        };
        app.SalesInvoices.Add(invoice);
        await app.SaveChangesAsync();

        var api = new FakeApi();
        // M4 (revisão final): "documento -> lote" num colaborador só, o mesmo do cancelamento.
        var service = new SapSalesInvoiceFiscalFilesService(app, api,
            new TaxPlusSalesInvoiceLocator(api, new TaxPlusBatchResolver(), new TaxPlusInvoiceProbeBuilder(sap, app)));
        return (service, api, invoice.Key);
    }

    [Fact]
    public async Task GetXml_authorized_returns_client_bytes_named_after_the_key()
    {
        var (service, api, key) = await Create();

        var (bytes, name) = await service.GetXmlAsync(key);

        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.Equal($"{AccessKey}-procNFe.xml", name);
        Assert.Equal([BatchId], api.FileBatches);
    }

    [Fact]
    public async Task GetDanfe_authorized_returns_client_bytes_named_after_the_key()
    {
        var (service, _, key) = await Create();

        var (bytes, name) = await service.GetDanfeAsync(key);

        Assert.Equal(new byte[] { 9, 8 }, bytes);
        Assert.Equal($"{AccessKey}.pdf", name);
    }

    [Fact]
    public async Task Cancelled_invoice_is_refused_without_calling_the_api()
    {
        var (service, api, key) = await Create(NfeStatus.Cancelled);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage, ex.Message);
        Assert.Equal(0, api.FileCalls);
    }

    [Fact]
    public async Task Invoice_without_sap_doc_entry_is_refused()
    {
        var (service, api, key) = await Create(sapDocEntry: null);

        await Assert.ThrowsAsync<DefaultException>(() => service.GetDanfeAsync(key));

        Assert.Equal(0, api.FileCalls);
    }

    [Fact]
    public async Task Unresolved_batch_is_reported_as_not_found_in_taxplus()
    {
        var (service, api, key) = await Create(withSapRow: false);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage, ex.Message);
        Assert.Equal(0, api.FileCalls);
    }

    [Fact]
    public async Task Transient_api_failure_surfaces_the_unavailable_message()
    {
        var (service, api, key) = await Create();
        api.Failure = new TaxPlusApiException(TaxPlusApiOptions.UnavailableMessage, true);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetDanfeAsync(key));

        Assert.Equal(TaxPlusApiOptions.UnavailableMessage, ex.Message);
    }

    [Fact]
    public async Task Unknown_invoice_key_is_not_found()
    {
        var (service, _, _) = await Create();

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetXmlAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task I3_document_key_that_is_not_a_valid_access_key_is_not_located_by_number()
    {
        // O número da nota bate com o do TaxPlus, mas sem a chave do documento a nota não se confirma.
        var (service, api, key) = await Create(accessKey: "198236");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.NotFoundInTaxPlusMessage, ex.Message);
        Assert.Equal(0, api.FileCalls);
    }

    // ---------- GAC-1226 fatia 2: devolução de venda (nota de crédito, lote tipo 14) ----------

    private const string CreditMemoKey = "35261112345678000199550010001982401000000016";
    private const string CreditMemoBatchId = "93" + "14" + "18785";

    /// <summary>Devolução marcada com a nota de crédito 18785 no ORIN (e uma nota de saída 18785 de outro cliente no OINV).</summary>
    private static async Task<(SapSalesInvoiceFiscalFilesService Service, FakeApi Api, Guid Key)> CreateReturn(
        NfeStatus status = NfeStatus.Authorized, bool customerNote = false)
    {
        var sap = SapLookupTestContext.Create();
        var app = new AppDbContext(TestDb.Options($"fiscal-files-{Guid.NewGuid()}"));
        sap.SapCreditMemos.Add(new SapCreditMemo { DocEntry = 18785, CardCode = "C004587", Serial = 198240, BPLId = 7 });
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 18785, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "12345678000199" });
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C004587", BranchCode = "7", InvoiceType = SalesInvoiceType.Return,
            InvoiceStatus = InvoiceStatus.Confirmed, IsNfeReturn = true, NfeStatus = status, ChaveNFe = CreditMemoKey,
            SapDocEntry = 18785, SapDraftEntry = 131500, TaxDocumentIssuedByThirdParty = customerNote,
        };
        app.SalesInvoices.Add(invoice);
        await app.SaveChangesAsync();

        var api = new FakeApi();
        api.Documents[CreditMemoBatchId] =
            new TaxPlusDocument(CreditMemoBatchId, 4, 18785, CreditMemoKey, "198240", "1", "C004587", []);
        var service = new SapSalesInvoiceFiscalFilesService(app, api,
            new TaxPlusSalesInvoiceLocator(api, new TaxPlusBatchResolver(), new TaxPlusInvoiceProbeBuilder(sap, app)));
        return (service, api, invoice.Key);
    }

    [Fact]
    public async Task Authorized_own_return_downloads_xml_and_danfe_from_the_credit_memo_batch()
    {
        var (service, api, key) = await CreateReturn();

        var (xml, xmlName) = await service.GetXmlAsync(key);
        var (pdf, pdfName) = await service.GetDanfeAsync(key);

        Assert.Equal(new byte[] { 1, 2, 3 }, xml);
        Assert.Equal($"{CreditMemoKey}-procNFe.xml", xmlName);
        Assert.Equal(new byte[] { 9, 8 }, pdf);
        Assert.Equal($"{CreditMemoKey}.pdf", pdfName);
        Assert.Equal([CreditMemoBatchId, CreditMemoBatchId], api.FileBatches);
        Assert.DoesNotContain(api.Queried, b => b.Contains("13" + "18785"));
    }

    [Fact]
    public async Task Return_with_the_customer_note_is_refused_without_calling_the_api()
    {
        var (service, api, key) = await CreateReturn(NfeStatus.None, customerNote: true);

        var xml = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));
        var pdf = await Assert.ThrowsAsync<DefaultException>(() => service.GetDanfeAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.CustomerNoteMessage, xml.Message);
        Assert.Equal(SapSalesInvoiceFiscalFilesService.CustomerNoteMessage, pdf.Message);
        Assert.Equal(0, api.FileCalls);
        Assert.Empty(api.Queried);
    }

    [Fact]
    public async Task Own_return_not_authorized_keeps_the_only_authorized_refusal()
    {
        var (service, api, key) = await CreateReturn(NfeStatus.Rejected);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.GetXmlAsync(key));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage, ex.Message);
        Assert.Equal(0, api.FileCalls);
    }
}
