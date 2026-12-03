using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Nota de entrada de terceiro (OPCH, GAC-1226 fatia 3) na Service Layer: o cliente já é genérico pelo
/// <see cref="SapMarketingDocumentInfo"/>; estes testes provam o terceiro tipo nas peças puras e no falso.
/// Valores tirados da base de teste (spec §4.1): nota 139120 e o estorno 139122 com o mesmo <c>Comments</c>.
/// </summary>
public class SapPurchaseInvoiceServiceLayerTests
{
    [Fact]
    public void Cancel_resource_of_a_purchase_invoice()
    {
        Assert.Equal("PurchaseInvoices(139120)/Cancel",
            B1SLayerServiceLayerClient.CancelResource(SapMarketingDocument.PurchaseInvoice, 139120));
    }

    [Fact]
    public void Draft_search_keeps_only_open_purchase_invoice_drafts()
    {
        var json = """
            {"value":[
              {"DocEntry":10,"Comments":"SIAGRO AB12 DOC 1","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":20,"Comments":"SIAGRO AB12 DOC 1","DocumentStatus":"bost_Open","DocObjectCode":"oCreditNotes","DocumentLines":[]},
              {"DocEntry":40,"Comments":"SIAGRO AB12 DOC 1","DocumentStatus":"bost_Close","DocObjectCode":"oPurchaseInvoices","DocumentLines":[]},
              {"DocEntry":30,"Comments":"SIAGRO AB12 DOC 1","DocumentStatus":"bost_Open","DocObjectCode":"oPurchaseInvoices","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(30, B1SLayerServiceLayerClient.PickLatestDraft(json, "AB12", SapMarketingDocument.PurchaseInvoice)!.DocEntry);
        Assert.Equal(10, B1SLayerServiceLayerClient.PickLatestDraft(json, "AB12", SapMarketingDocument.Invoice)!.DocEntry);
        Assert.Equal(20, B1SLayerServiceLayerClient.PickLatestDraft(json, "AB12", SapMarketingDocument.CreditMemo)!.DocEntry);
        Assert.Null(B1SLayerServiceLayerClient.PickLatestDraft(
            """{"value":[{"DocEntry":10,"Comments":"SIAGRO AB12","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices"}]}""",
            "AB12", SapMarketingDocument.PurchaseInvoice));
    }

    [Fact]
    public void Document_search_ignores_the_purchase_invoice_cancellation_row()
    {
        var json = """
            {"value":[
              {"DocEntry":139122,"DocNum":5001,"DocTotal":100,"Comments":"SIAGRO AB12 DOC 77","CancelStatus":"csCancellation","DocumentLines":[]},
              {"DocEntry":139120,"DocNum":5000,"DocTotal":100,"Comments":"SIAGRO AB12 DOC 77","CancelStatus":"csYes","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(139120, B1SLayerServiceLayerClient.PickLatestDocument(json, "AB12")!.DocEntry);
        Assert.Null(B1SLayerServiceLayerClient.PickLatestDocument(
            """{"value":[{"DocEntry":139122,"Comments":"SIAGRO AB12 DOC 77","CancelStatus":"csCancellation"}]}""", "AB12"));
    }

    [Fact]
    public void Draft_response_lines_carry_tax_code_cfop_and_line_total()
    {
        var document = B1SLayerServiceLayerClient.ParseDocument("""
            {"DocEntry":131500,"DocNum":131500,"DocTotal":1234.56,"SequenceSerial":999001,"SeriesString":"7",
             "DocumentLines":[{"LineNum":0,"ItemCode":"P026031","TaxCode":"1102-F01","CFOPCode":"1102","LineTotal":1234.56}]}
            """);

        var line = Assert.Single(document.DocumentLines);
        Assert.Equal("1102-F01", line.TaxCode);
        Assert.Equal("1102", line.CFOPCode);
        Assert.Equal(1234.56m, line.LineTotal);
    }

    [Fact]
    public void Response_line_without_line_total_reads_null()
    {
        var document = B1SLayerServiceLayerClient.ParseDocument("""
            {"DocEntry":131500,"DocTotal":10,"DocumentLines":[{"TaxCode":"1102-F01","CFOPCode":"1102"}]}
            """);

        Assert.Null(Assert.Single(document.DocumentLines).LineTotal);
    }

    [Fact]
    public void Response_withholding_amount_is_read_and_missing_reads_null()
    {
        Assert.Equal(2.04m, B1SLayerServiceLayerClient.ParseDocument(
            "{\"DocEntry\":140000,\"DocTotal\":122.96,\"WTAmount\":2.04,\"DocumentLines\":[]}").WTAmount);
        Assert.Null(B1SLayerServiceLayerClient.ParseDocument(
            "{\"DocEntry\":140000,\"DocTotal\":125,\"DocumentLines\":[]}").WTAmount);
    }

    private static SapDraftRequest PurchaseDraft() =>
        new("oPurchaseInvoices", "F000123", 3, "2026-12-01", -2, null, "SIAGRO AB12 DOC 77", null, null,
            [SapDraftLine.Priced("P026031", 10m, 2.5m, "02", 56)],
            TaxDate: "2026-11-28", SequenceSerial: 77, SeriesString: "1", SequenceModel: "39",
            UserFields: new Dictionary<string, object> { ["U_ChaveAcesso"] = new string('4', 44) });

    [Fact]
    public async Task Fake_converts_a_purchase_invoice_draft_without_touching_sale_or_credit_memo()
    {
        var invoice = new SapDocumentResult(1, 1, 1m, null, null, []);
        var creditMemo = new SapDocumentResult(2, 2, 2m, null, null, []);
        var after = new SapDocumentResult(139120, 5000, 25m, 77, "1", []);
        var fake = new FakeSapServiceLayerClient
        {
            NextDraft = new SapDocumentResult(131500, null, 25m, 77, "1", []),
            InvoiceByReference = invoice,
            InvoiceAfterConvert = new SapDocumentResult(3, 3, 3m, null, null, []),
            CreditMemoByReference = creditMemo,
            CreditMemoAfterConvert = new SapDocumentResult(4, 4, 4m, null, null, []),
            PurchaseInvoiceAfterConvert = after,
        };
        var hooked = new List<int>();
        fake.BeforeConvert = entry => hooked.Add(entry);

        var draft = await fake.CreateDraftAsync(PurchaseDraft());
        Assert.Equal(SapDraftState.Open, await fake.GetDraftStateAsync(draft.DocEntry));
        Assert.Null(await fake.FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, "AB12", "F000123"));

        await fake.ConvertDraftAsync(draft.DocEntry);

        Assert.Equal([131500], hooked);
        Assert.Same(after, await fake.FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, "AB12", "F000123"));
        Assert.Equal(2, fake.PurchaseInvoiceLookups);
        Assert.Equal(SapDraftState.Closed, await fake.GetDraftStateAsync(draft.DocEntry));
        Assert.Single(fake.CreatedPurchaseInvoiceDrafts);
        Assert.Empty(fake.CreatedCreditMemoDrafts);
        Assert.Equal([SapMarketingDocument.PurchaseInvoice], fake.CreatedDraftDocuments);

        // Nota de saída e de crédito intactas.
        Assert.Same(invoice, fake.InvoiceByReference);
        Assert.Same(creditMemo, fake.CreditMemoByReference);
        Assert.Equal(0, fake.InvoiceLookups);
        Assert.Equal(0, fake.CreditMemoLookups);
    }

    [Fact]
    public async Task Fake_seeded_purchase_invoice_draft_and_draft_lookup()
    {
        var seededDraft = new SapDocumentResult(131600, null, 25m, null, null, []);
        var fake = new FakeSapServiceLayerClient
        {
            PurchaseInvoiceDraftByReference = seededDraft,
            DraftByReference = new SapDocumentResult(9, null, 1m, null, null, []),
            PurchaseInvoiceAfterConvert = new SapDocumentResult(139120, 5000, 25m, 77, "1", []),
        };
        fake.SeedOpenPurchaseInvoiceDraft(131600);

        Assert.Same(seededDraft,
            await fake.FindDraftByReferenceAsync("AB12", "F000123", SapMarketingDocument.PurchaseInvoice));
        Assert.Equal(SapDraftState.Open, await fake.GetDraftStateAsync(131600));

        await fake.ConvertDraftAsync(131600);

        Assert.Null(await fake.FindDraftByReferenceAsync("AB12", "F000123", SapMarketingDocument.PurchaseInvoice));
        Assert.NotNull(fake.DraftByReference);
        Assert.Equal(139120,
            (await fake.FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, "AB12", null))!.DocEntry);
        Assert.Null(fake.InvoiceByReference);
    }

    [Fact]
    public async Task Fake_purchase_invoice_failures_are_separate_from_the_sale()
    {
        var boom = new InvalidOperationException("boom");
        var fake = new FakeSapServiceLayerClient
        {
            FailFindPurchaseInvoiceWith = boom,
            FailFindPurchaseInvoiceDraftWith = boom,
            FailCancelPurchaseInvoiceWith = boom,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fake.FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, "AB12", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fake.FindDraftByReferenceAsync("AB12", null, SapMarketingDocument.PurchaseInvoice));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fake.CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, 139120));
        Assert.Equal(1, fake.PurchaseInvoiceLookups);
        Assert.Empty(fake.CancelledPurchaseInvoices);

        // A venda não herda a falha programada para a entrada.
        Assert.Null(await fake.FindInvoiceByReferenceAsync("AB12", null));
        await fake.CancelDocumentAsync(SapMarketingDocument.Invoice, 1);
        Assert.Equal([1], fake.CancelledInvoices);
    }

    [Fact]
    public async Task Fake_cancel_then_fail_records_the_cancellation_first()
    {
        var fake = new FakeSapServiceLayerClient { CancelPurchaseInvoiceThenFailWith = new TimeoutException() };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            fake.CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, 139120));

        Assert.Equal([139120], fake.CancelledPurchaseInvoices);
        Assert.Empty(fake.CancelledInvoices);
        Assert.Empty(fake.CancelledCreditMemos);
    }
}
