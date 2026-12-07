using System.Text.Json.Nodes;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

public class SapMarketingDocumentKindTests
{
    [Fact]
    public void Sale_draft_json_stays_byte_identical()
    {
        // Caracterização: o JSON da venda existente não pode mudar com a generalização do pedido.
        var draft = new SapDraftRequest("oInvoices", "C0001", 3, "2026-11-27", 42, -1, "SIAGRO CG000123", "Obs",
            new SapDraftTaxExtension("0", "F004702", null, "PR", 30000.5m, 30120.25m),
            [new SapDraftLine("SOJA", 500.125m, 150.75m, "01", 9)]);

        Assert.Equal(
            "{\"DocObjectCode\":\"oInvoices\",\"CardCode\":\"C0001\",\"BPL_IDAssignedToInvoice\":3,\"DocDate\":\"2026-11-27\","
            + "\"SequenceCode\":42,\"PaymentGroupCode\":-1,\"Comments\":\"SIAGRO CG000123\",\"ClosingRemarks\":\"Obs\","
            + "\"TaxExtension\":{\"Incoterms\":\"0\",\"Carrier\":\"F004702\",\"VehicleState\":\"PR\",\"NetWeight\":30000.5,"
            + "\"GrossWeight\":30120.25},\"DocumentLines\":[{\"ItemCode\":\"SOJA\",\"Quantity\":500.125,\"UnitPrice\":150.75,"
            + "\"WarehouseCode\":\"01\",\"Usage\":9}]}",
            B1SLayerServiceLayerClient.SerializeDraft(draft));
    }

    [Theory]
    [InlineData(SapMarketingDocument.Invoice, "Invoices", "oInvoices", 13)]
    [InlineData(SapMarketingDocument.CreditMemo, "CreditNotes", "oCreditNotes", 14)]
    public void Info_maps_each_document_kind_in_one_place(
        SapMarketingDocument kind, string entitySet, string docObjectCode, int taxPlusDocType)
    {
        Assert.Equal(entitySet, SapMarketingDocumentInfo.EntitySet(kind));
        Assert.Equal(docObjectCode, SapMarketingDocumentInfo.DocObjectCode(kind));
        Assert.Equal(taxPlusDocType, SapMarketingDocumentInfo.TaxPlusDocType(kind));
        Assert.Equal(kind, SapMarketingDocumentInfo.FromDocObjectCode(docObjectCode));
    }

    [Fact]
    public void Unknown_doc_object_code_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => SapMarketingDocumentInfo.FromDocObjectCode("oOrders"));
    }

    private static void AssertSameJson(string expected, string actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)),
            $"JSON diferente.\nesperado: {expected}\nobtido:   {actual}");

    [Fact]
    public void Based_credit_memo_draft_matches_the_real_body()
    {
        var draft = new SapDraftRequest(
            DocObjectCode: "oCreditNotes", CardCode: "C004587", BPL_IDAssignedToInvoice: 3, DocDate: "2026-11-30",
            SequenceCode: 44, PaymentGroupCode: null, Comments: "SIAGRO ABC DOC 1", ClosingRemarks: null, TaxExtension: null,
            DocumentLines: [SapDraftLine.Based(13, 310026, 0, 40m, "02", 70)],
            TaxDate: "2026-11-30", DocDueDate: "2026-11-30");

        AssertSameJson("""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-11-30",
             "TaxDate":"2026-11-30","DocDueDate":"2026-11-30","SequenceCode":44,"Comments":"SIAGRO ABC DOC 1",
             "DocumentLines":[{"BaseType":13,"BaseEntry":310026,"BaseLine":0,"Quantity":40,"Usage":70,"WarehouseCode":"02"}]}
            """, B1SLayerServiceLayerClient.SerializeDraft(draft));
    }

    [Fact]
    public void External_credit_memo_draft_matches_the_real_body()
    {
        var key = new string('1', 44);
        var draft = new SapDraftRequest(
            DocObjectCode: "oCreditNotes", CardCode: "C004587", BPL_IDAssignedToInvoice: 3, DocDate: "2026-11-30",
            SequenceCode: -2, PaymentGroupCode: null, Comments: "SIAGRO ABC DOC 1", ClosingRemarks: null, TaxExtension: null,
            DocumentLines: [SapDraftLine.Priced("P026031", 10m, 2.5m, "02", 70)],
            TaxDate: "2026-11-28", DocDueDate: "2026-11-30", SequenceSerial: 999001, SeriesString: "7", SequenceModel: "39",
            UserFields: new Dictionary<string, object> { ["U_ChaveAcesso"] = key });

        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-11-30",
             "TaxDate":"2026-11-28","DocDueDate":"2026-11-30","SequenceCode":-2,"SequenceSerial":999001,"SeriesString":"7",
             "SequenceModel":"39","U_ChaveAcesso":"{{key}}","Comments":"SIAGRO ABC DOC 1",
             "DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.5,"Usage":70,"WarehouseCode":"02"}]}
            """, B1SLayerServiceLayerClient.SerializeDraft(draft));
    }

    [Theory]
    [InlineData("ChaveAcesso")]
    [InlineData("u_ChaveAcesso")]
    [InlineData("Comments")]
    [InlineData("")]
    public void User_field_keys_must_start_with_U_underscore(string key)
    {
        Assert.Throws<ArgumentException>(() => Draft(new Dictionary<string, object> { [key] = "x" }));
    }

    private static SapDraftRequest Draft(IDictionary<string, object>? userFields) =>
        new("oCreditNotes", "C1", 3, "2026-11-30", -2, null, "SIAGRO A", null, null,
            [SapDraftLine.Priced("P1", 1m, 1m, "02", 70)], UserFields: userFields);

    [Fact]
    public void Draft_line_cannot_mix_base_and_item_price()
    {
        Assert.Throws<ArgumentException>(() => new SapDraftLine("P1", 1m, 2m, "02", 70, 13, 1, 0));      // item + base
        Assert.Throws<ArgumentException>(() => new SapDraftLine("P1", 1m, null, "02", 70));               // item sem preço
        Assert.Throws<ArgumentException>(() => new SapDraftLine(null, 1m, 2m, "02", 70));                 // preço sem item
        Assert.Throws<ArgumentException>(() => new SapDraftLine(null, 1m, null, "02", 70, 13, null, 0));  // base incompleta
        Assert.Throws<ArgumentException>(() => new SapDraftLine(null, 1m, 2m, "02", 70, 13, 1, 0));       // base + preço
        Assert.Throws<ArgumentException>(() => new SapDraftLine(null, 1m, null, "02", 70));               // nada
    }

    [Fact]
    public void Document_search_ignores_the_cancellation_row_for_credit_memos_too()
    {
        var json = """
            {"value":[
              {"DocEntry":5,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csNo","DocumentLines":[]},
              {"DocEntry":9,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation","DocumentLines":[]},
              {"DocEntry":7,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csYes","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(5, B1SLayerServiceLayerClient.PickLatestDocument(json, "CG1")!.DocEntry);
        Assert.Equal(7, B1SLayerServiceLayerClient.PickLatestDocument(
            """{"value":[{"DocEntry":7,"Comments":"SIAGRO CG1","CancelStatus":"csYes"},{"DocEntry":9,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation"}]}""",
            "CG1")!.DocEntry);
        Assert.Null(B1SLayerServiceLayerClient.PickLatestDocument(
            """{"value":[{"DocEntry":9,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation"}]}""", "CG1"));
    }

    [Fact]
    public void Draft_search_keeps_only_drafts_of_the_requested_document_kind()
    {
        var json = """
            {"value":[
              {"DocEntry":10,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":20,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Open","DocObjectCode":"oCreditNotes","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(10, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG1")!.DocEntry);
        Assert.Equal(10, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG1", SapMarketingDocument.Invoice)!.DocEntry);
        Assert.Equal(20, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG1", SapMarketingDocument.CreditMemo)!.DocEntry);
    }

    [Fact]
    public void Already_cancelled_rule_is_the_same_for_credit_memos()
    {
        Assert.True(B1SLayerServiceLayerClient.IsAlreadyCancelled("-5002", "tYES"));
        Assert.False(B1SLayerServiceLayerClient.IsAlreadyCancelled("-5002", "tNO"));
        Assert.False(B1SLayerServiceLayerClient.IsAlreadyCancelled("-1", "tYES"));
    }

    [Fact]
    public void Cancel_resource_follows_the_document_kind()
    {
        Assert.Equal("CreditNotes(12)/Cancel", B1SLayerServiceLayerClient.CancelResource(SapMarketingDocument.CreditMemo, 12));
        Assert.Equal("Invoices(12)/Cancel", B1SLayerServiceLayerClient.CancelResource(SapMarketingDocument.Invoice, 12));
    }

    // ---- Terceiro tipo (GAC-1226 fatia 3): nota de entrada de terceiro (OPCH) ----

    public static TheoryData<SapMarketingDocument> AllKinds()
    {
        var data = new TheoryData<SapMarketingDocument>();
        foreach (var kind in Enum.GetValues<SapMarketingDocument>()) data.Add(kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Every_kind_has_entity_set_and_round_trips_its_doc_object_code(SapMarketingDocument kind)
    {
        Assert.False(string.IsNullOrWhiteSpace(SapMarketingDocumentInfo.EntitySet(kind)));
        var code = SapMarketingDocumentInfo.DocObjectCode(kind);
        Assert.False(string.IsNullOrWhiteSpace(code));
        Assert.Equal(kind, SapMarketingDocumentInfo.FromDocObjectCode(code));
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Every_kind_round_trips_through_the_request_log_type(SapMarketingDocument kind)
    {
        Assert.Equal(kind, SiagroB1.Application.Services.SAP.SapDocumentRequestLog.KindOf(
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.TypeOf(kind)));
    }

    [Fact]
    public void Purchase_invoice_maps_to_the_purchase_invoices_entity()
    {
        Assert.Equal("PurchaseInvoices", SapMarketingDocumentInfo.EntitySet(SapMarketingDocument.PurchaseInvoice));
        Assert.Equal("oPurchaseInvoices", SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseInvoice));
        Assert.Equal(SapMarketingDocument.PurchaseInvoice, SapMarketingDocumentInfo.FromDocObjectCode("oPurchaseInvoices"));
        Assert.Equal(SiagroB1.Domain.Enums.SapRequestDocumentType.PurchaseInvoice,
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.TypeOf(SapMarketingDocument.PurchaseInvoice));
        Assert.Equal(2, (int)SiagroB1.Domain.Enums.SapRequestDocumentType.PurchaseInvoice);
    }

    [Fact]
    public void Purchase_invoice_goes_through_tax_plus_as_type_18()
    {
        Assert.Equal(18, SapMarketingDocumentInfo.TaxPlusDocType(SapMarketingDocument.PurchaseInvoice));
        Assert.Equal(13, SapMarketingDocumentInfo.TaxPlusDocType(SapMarketingDocument.Invoice));
        Assert.Equal(14, SapMarketingDocumentInfo.TaxPlusDocType(SapMarketingDocument.CreditMemo));
    }

    [Fact]
    public void Unknown_request_log_values_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.KindOf((SiagroB1.Domain.Enums.SapRequestDocumentType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.TypeOf((SapMarketingDocument)99));
    }

    /// <summary>
    /// Revisão final B-M6: nenhum membro da Service Layer tem implementação padrão — a de antes lançava
    /// NotSupportedException para a nota de crédito em qualquer implementação que esquecesse de sobrescrever.
    /// </summary>
    [Fact]
    public void Service_layer_contract_has_no_default_implementation()
    {
        var withBody = typeof(SiagroB1.Domain.Interfaces.ISapServiceLayerClient).GetMethods()
            .Where(m => !m.IsAbstract).Select(m => m.Name).ToList();

        Assert.Empty(withBody);
    }

    // ---- Quarto tipo (GAC-1226 fatia 5): nota de crédito de fornecedor (ORPC), a devolução de compra ----

    [Fact]
    public void Purchase_credit_note_maps_to_the_purchase_credit_notes_entity_and_tax_plus_type_19()
    {
        Assert.Equal("PurchaseCreditNotes", SapMarketingDocumentInfo.EntitySet(SapMarketingDocument.PurchaseCreditNote));
        Assert.Equal("oPurchaseCreditNotes", SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseCreditNote));
        Assert.Equal(19, SapMarketingDocumentInfo.TaxPlusDocType(SapMarketingDocument.PurchaseCreditNote));
        Assert.Equal(SapMarketingDocument.PurchaseCreditNote,
            SapMarketingDocumentInfo.FromDocObjectCode("oPurchaseCreditNotes"));
        Assert.Equal("PurchaseCreditNotes(12)/Cancel",
            B1SLayerServiceLayerClient.CancelResource(SapMarketingDocument.PurchaseCreditNote, 12));
    }

    [Fact]
    public void Purchase_return_request_type_maps_to_the_purchase_credit_note_and_back()
    {
        Assert.Equal(3, (int)SiagroB1.Domain.Enums.SapRequestDocumentType.PurchaseReturn);
        Assert.Equal(SapMarketingDocument.PurchaseCreditNote,
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.KindOf(SiagroB1.Domain.Enums.SapRequestDocumentType.PurchaseReturn));
        Assert.Equal(SiagroB1.Domain.Enums.SapRequestDocumentType.PurchaseReturn,
            SiagroB1.Application.Services.SAP.SapDocumentRequestLog.TypeOf(SapMarketingDocument.PurchaseCreditNote));
    }
}
