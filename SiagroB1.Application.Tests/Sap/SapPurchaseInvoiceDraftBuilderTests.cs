using System.Text.Json.Nodes;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Esboço da nota de entrada de terceiro (GAC-1226 fatia 3, spec §7), conferido contra o payload aceito e efetivado no
/// SAP de teste (§4.1): sequência externa, série sem zeros, modelo "39", chave em <c>U_ChaveAcesso</c>, sem base.
/// </summary>
public class SapPurchaseInvoiceDraftBuilderTests
{
    private const string Reference = "A1B2C3D4E5F6";

    private static JsonObject Json(Domain.Dtos.Sap.SapDraftRequest draft) =>
        JsonNode.Parse(B1SLayerServiceLayerClient.SerializeDraft(draft))!.AsObject();

    private static Domain.Dtos.Sap.SapDraftRequest Build(Domain.Entities.PurchaseInvoice invoice, string? vehicleState = null) =>
        SapPurchaseInvoiceDraftBuilder.Build(invoice, SapPurchaseInvoiceDraftBuilder.Ordered(invoice.Items), Branch(),
            Reference, vehicleState, PurchaseFutureDeliveryRole.None, null);

    [Fact]
    public void Probe_data_produces_the_verified_payload()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));

        var json = Json(Build(invoice));
        var text = json.ToJsonString();

        Assert.Equal("oPurchaseInvoices", (string?)json["DocObjectCode"]);
        Assert.Equal("F022920", (string?)json["CardCode"]);
        Assert.Equal(3, (int?)json["BPL_IDAssignedToInvoice"]);
        Assert.Equal(-2, (int?)json["SequenceCode"]);
        Assert.Equal(992115, (int?)json["SequenceSerial"]);
        Assert.Equal("7", (string?)json["SeriesString"]);
        Assert.Equal("39", (string?)json["SequenceModel"]);
        Assert.Equal("2026-11-28", (string?)json["TaxDate"]);
        Assert.Equal("2026-11-30", (string?)json["DocDate"]);
        Assert.Equal(Key(), (string?)json["U_ChaveAcesso"]);
        Assert.StartsWith($"SIAGRO {Reference} DOC ", (string?)json["Comments"]);
        Assert.Equal($"SIAGRO {Reference} DOC DE000123", (string?)json["Comments"]);
        Assert.False(json.ContainsKey("ClosingRemarks"));
        Assert.DoesNotContain("BaseType", text);
        Assert.DoesNotContain("BaseEntry", text);
        Assert.DoesNotContain("BaseLine", text);

        var line = Assert.Single(json["DocumentLines"]!.AsArray())!.AsObject();
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"ItemCode":"P000803","Quantity":100,"UnitPrice":1.25,"WarehouseCode":"02","Usage":47}"""), line),
            line.ToJsonString());

        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"Incoterms":"1","NetWeight":100,"GrossWeight":100}"""), json["TaxExtension"]),
            json["TaxExtension"]!.ToJsonString());
    }

    [Fact]
    public void Without_payment_condition_due_date_is_the_posting_date_and_no_payment_group()
    {
        var json = Json(Build(Invoice(Line("P000803", 100m, 1.25m, 47))));

        Assert.Equal("2026-11-30", (string?)json["DocDueDate"]);
        Assert.False(json.ContainsKey("PaymentGroupCode"));
    }

    [Fact]
    public void With_payment_condition_sends_the_group_and_no_due_date()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.PaymentConditionCode = 12;

        var json = Json(Build(invoice));

        Assert.Equal(12, (int?)json["PaymentGroupCode"]);
        Assert.False(json.ContainsKey("DocDueDate"));
    }

    [Fact]
    public void Without_posting_date_the_document_date_is_the_issue_date()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.PostingDate = null;

        var json = Json(Build(invoice));

        Assert.Equal("2026-11-28", (string?)json["DocDate"]);
        Assert.Equal("2026-11-28", (string?)json["TaxDate"]);
    }

    [Fact]
    public void Transport_block_carries_carrier_vehicle_and_state()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.FreightTerms = Domain.Enums.FreightTerms.Cif;
        invoice.TruckingCompanyCode = "F004702";
        invoice.TruckCode = "ABC1D23";
        invoice.NetWeight = 300m;
        invoice.GrossWeight = 310m;

        var json = Json(Build(invoice, " PR "));

        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"Incoterms":"0","Carrier":"F004702","Vehicle":"ABC1D23","VehicleState":"PR","NetWeight":300,"GrossWeight":310}"""),
            json["TaxExtension"]), json["TaxExtension"]!.ToJsonString());
    }

    [Fact]
    public void Two_lines_follow_the_order_of_Ordered()
    {
        var first = Line("P000900", 10m, 2m, 47);
        var second = Line("P000803", 20m, 3m, 47);
        var invoice = Invoice(first, second);

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(invoice.Items);
        var json = Json(SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, Branch(), Reference, null,
            PurchaseFutureDeliveryRole.None, null));

        Assert.Equal([second, first], ordered);
        var lines = json["DocumentLines"]!.AsArray();
        Assert.Equal(["P000803", "P000900"], lines.Select(l => (string?)l!["ItemCode"]));
    }

    [Fact]
    public void Same_item_is_ordered_by_key()
    {
        var a = Line("P000803", 10m, 2m, 47);
        var b = Line("P000803", 20m, 3m, 47);
        a.Key = Guid.Parse("00000000-0000-0000-0000-000000000002");
        b.Key = Guid.Parse("00000000-0000-0000-0000-000000000001");

        Assert.Equal([b, a], SapPurchaseInvoiceDraftBuilder.Ordered([a, b]));
    }

    [Fact]
    public void Long_comments_are_cut_at_254()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        var reference = new string('R', 300);

        var draft = SapPurchaseInvoiceDraftBuilder.Build(invoice, invoice.Items.ToList(), Branch(), reference, null,
            PurchaseFutureDeliveryRole.None, null);

        Assert.Equal(254, draft.Comments.Length);
    }

    [Theory]
    [InlineData("99211A", "O número da nota informada (99211A) não é numérico.")]
    [InlineData("99999999999", "O número da nota informada (99999999999) não é numérico.")]
    public void Number_that_is_not_an_int_is_refused(string number, string message)
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.TaxDocumentNumber = number;

        var e = Assert.Throws<DefaultException>(() => Build(invoice));
        Assert.Equal(message, e.Message);
    }

    [Fact]
    public void Series_that_is_not_numeric_is_refused()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.TaxDocumentSeries = "A1";

        var e = Assert.Throws<DefaultException>(() => Build(invoice));
        Assert.Equal("A série da nota informada (A1) não é numérica.", e.Message);
    }

    [Fact]
    public void Series_zero_goes_as_zero()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.TaxDocumentSeries = "000";

        Assert.Equal("0", Build(invoice).SeriesString);
    }

    [Fact]
    public void Branch_that_is_not_numeric_is_refused()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        var branch = Branch();
        branch.Code = "MT";

        var e = Assert.Throws<DefaultException>(() =>
            SapPurchaseInvoiceDraftBuilder.Build(invoice, invoice.Items.ToList(), branch, Reference, null, PurchaseFutureDeliveryRole.None, null));
        Assert.Equal("A filial MT não corresponde a uma filial do SAP.", e.Message);
    }

    [Fact]
    public void Branch_without_warehouse_is_refused()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        var branch = Branch();
        branch.SapWarehouseCode = " ";

        var e = Assert.Throws<DefaultException>(() =>
            SapPurchaseInvoiceDraftBuilder.Build(invoice, invoice.Items.ToList(), branch, Reference, null, PurchaseFutureDeliveryRole.None, null));
        Assert.Equal("A filial 3 está sem o depósito do SAP configurado.", e.Message);
    }

    [Fact]
    public void Build_trims_the_item_code_and_strips_spaces_from_the_key_without_depending_on_the_rules()
    {
        // Sem SapPurchaseInvoicePostingRules.Ensure antes (que normaliza a chave no documento): o JSON sai limpo assim mesmo.
        var invoice = Invoice(Line(" P000803 ", 100m, 1.25m, 47));
        var key = Key();
        invoice.ChaveNFe = $" {key[..20]} {key[20..]} ";

        var json = Json(Build(invoice));

        Assert.Equal(key, (string?)json["U_ChaveAcesso"]);
        Assert.Equal("P000803", (string?)json["DocumentLines"]![0]!["ItemCode"]);
    }

    [Fact]
    public void Mother_draft_is_a_reserve_invoice()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));

        var body = B1SLayerServiceLayerClient.SerializeDraft(SapPurchaseInvoiceDraftBuilder.Build(invoice,
            invoice.Items.ToList(), Branch(), Reference, null, PurchaseFutureDeliveryRole.Mother, null));

        Assert.Equal(OrdinaryBody.Replace("\"SequenceModel\":\"39\",", "\"SequenceModel\":\"39\",\"ReserveInvoice\":\"tYES\",")
            .Replace(invoice.ChaveNFe!, Key()), body);
    }

    [Fact]
    public void Remittance_draft_cites_the_mother_note()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));

        var body = B1SLayerServiceLayerClient.SerializeDraft(SapPurchaseInvoiceDraftBuilder.Build(invoice,
            invoice.Items.ToList(), Branch(), Reference, null, PurchaseFutureDeliveryRole.Remittance, 9001));

        Assert.Equal(OrdinaryBody.Replace("\"SequenceModel\":\"39\",",
            "\"SequenceModel\":\"39\",\"DocumentReferences\":[{\"RefDocEntr\":9001,\"RefObjType\":\"rot_PurchaseInvoice\",\"LinkRefTyp\":\"lrt_00\"}],"),
            body);
    }

    [Fact]
    public void Remittance_without_the_mother_note_is_never_built()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));

        var e = Assert.Throws<DefaultException>(() => SapPurchaseInvoiceDraftBuilder.Build(invoice, invoice.Items.ToList(),
            Branch(), Reference, null, PurchaseFutureDeliveryRole.Remittance, null));
        Assert.Equal("Lance a NF mãe no SAP antes da remessa.", e.Message);
    }

    /// <summary>O papel vem do chamador, que sabe se a entrega futura está ligada: o gravado no documento não muda o corpo.</summary>
    [Theory]
    [InlineData(PurchaseFutureDeliveryRole.Mother)]
    [InlineData(PurchaseFutureDeliveryRole.Remittance)]
    public void Stored_role_alone_does_not_change_the_body(PurchaseFutureDeliveryRole stored)
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));
        invoice.FutureDeliveryRole = stored;

        Assert.Equal(OrdinaryBody, B1SLayerServiceLayerClient.SerializeDraft(Build(invoice)));
    }

    /// <summary>Caracterização: o corpo inteiro, byte a byte, do documento sem entrega futura (não muda com a parte B).</summary>
    [Fact]
    public void Ordinary_document_body_is_exactly_this()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47));

        Assert.Equal(OrdinaryBody, B1SLayerServiceLayerClient.SerializeDraft(Build(invoice)));
    }

    // Aspas simples no lugar das duplas só para ler melhor.
    private static string OrdinaryBody => (
        "{'DocObjectCode':'oPurchaseInvoices','CardCode':'F022920','BPL_IDAssignedToInvoice':3,'DocDate':'2026-11-30'," +
        "'SequenceCode':-2,'Comments':'SIAGRO A1B2C3D4E5F6 DOC DE000123'," +
        "'TaxExtension':{'Incoterms':'1','NetWeight':100,'GrossWeight':100}," +
        "'DocumentLines':[{'ItemCode':'P000803','Quantity':100,'UnitPrice':1.25,'WarehouseCode':'02','Usage':47}]," +
        "'TaxDate':'2026-11-28','DocDueDate':'2026-11-30','SequenceSerial':992115,'SeriesString':'7','SequenceModel':'39'," +
        "'U_ChaveAcesso':'" + Key() + "'}").Replace('\'', '"');
}
