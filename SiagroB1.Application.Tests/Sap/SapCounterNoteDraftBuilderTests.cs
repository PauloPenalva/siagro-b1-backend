using System.Text.Json.Nodes;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Esboço da contra-nota do produtor (GAC-1226 fatia 4, spec §7), conferido contra o payload aprovado pelo cliente.</summary>
public class SapCounterNoteDraftBuilderTests
{
    private const string Reference = "P112115";
    private const string ProducerKey = "35261112345678000199550010000003361000003369";
    private static readonly IReadOnlySet<int> FreeOfCharge = new HashSet<int> { 56 };
    private static readonly DateOnly Today = new(2026, 12, 2);

    private static PurchaseInvoice Producer() => new()
    {
        Key = Guid.NewGuid(), CardCode = "F008055", IssuerType = DocumentIssuerType.ThirdParty, TaxDocumentNumber = "000336",
        ChaveNFe = ProducerKey, IssueDate = new DateTime(2026, 11, 30),
    };

    private static PurchaseInvoice Note(string? codes, params PurchaseInvoiceItem[] lines)
    {
        var note = Invoice(lines);
        note.CardCode = "F008055";
        note.InvoiceNumber = "1532";
        note.IssuerType = DocumentIssuerType.Own;
        note.SapWithholdingCodes = codes;
        return note;
    }

    private static Branch SapBranch()
    {
        var branch = Branch();
        branch.SapNfSequenceCode = 44;
        return branch;
    }

    private static JsonObject Json(PurchaseInvoice note, Branch? branch = null, string? vehicleState = null) =>
        JsonNode.Parse(B1SLayerServiceLayerClient.SerializeDraft(SapCounterNoteDraftBuilder.Build(
            note, SapPurchaseInvoiceDraftBuilder.Ordered(note.Items), Producer(), branch ?? SapBranch(), Reference,
            vehicleState, Today, FreeOfCharge)))!.AsObject();

    [Fact]
    public void Approved_example_produces_the_approved_payload()
    {
        var json = Json(Note("E008,E009,E010", Line("P000803", 500m, 125m, 146)));
        var text = json.ToJsonString();

        Assert.Equal("oPurchaseInvoices", (string?)json["DocObjectCode"]);
        Assert.Equal("F008055", (string?)json["CardCode"]);
        Assert.Equal(3, (int?)json["BPL_IDAssignedToInvoice"]);
        Assert.Equal(44, (int?)json["SequenceCode"]);
        Assert.Equal("2026-12-02", (string?)json["DocDate"]);
        Assert.Equal("2026-11-30", (string?)json["TaxDate"]);
        Assert.Equal("2026-12-02", (string?)json["DocDueDate"]);
        Assert.Equal(ProducerKey, (string?)json["U_ChaveAcesso"]);
        Assert.Equal("SIAGRO P112115 DOC 1532. REF. A NF 336 DO DIA 30/11/2026.", (string?)json["Comments"]);
        Assert.False(json.ContainsKey("ClosingRemarks"));
        Assert.False(json.ContainsKey("PaymentGroupCode"));

        var line = Assert.Single(json["DocumentLines"]!.AsArray())!.AsObject();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"ItemCode":"P000803","Quantity":500,"UnitPrice":125,"WarehouseCode":"02","Usage":146,
             "WithholdingTaxLines":[{"WTCode":"E008"},{"WTCode":"E009"},{"WTCode":"E010"}]}
            """), line), line.ToJsonString());
        Assert.Contains("\"WithholdingTaxLines\":[{\"WTCode\":\"E008\"},{\"WTCode\":\"E009\"},{\"WTCode\":\"E010\"}]", text);

        foreach (var absent in new[] { "SequenceSerial", "SeriesString", "SequenceModel", "TaxCode", "BaseType",
                     "WithholdingTaxDataCollection", "WTLiable" })
            Assert.DoesNotContain(absent, text);
    }

    [Fact]
    public void Transport_data_is_the_same_as_the_third_party_entry()
    {
        var note = Note("E008", Line("P000803", 500m, 125m, 146));
        note.FreightTerms = FreightTerms.Cif;
        note.TruckingCompanyCode = "T000001";
        note.TruckCode = "ABC1D23";

        var json = Json(note, vehicleState: "SP");

        Assert.Equal(
            JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(SapPurchaseInvoiceDraftBuilder.TaxExtension(note, "SP"),
                B1SLayerServiceLayerClient.JsonOptions))!.ToJsonString(),
            json["TaxExtension"]!.ToJsonString());
        Assert.Equal("SP", (string?)json["TaxExtension"]!["VehicleState"]);
    }

    [Fact]
    public void Payment_condition_is_sent_and_replaces_the_due_date()
    {
        var note = Note("E008", Line("P000803", 500m, 125m, 146));
        note.PaymentConditionCode = 12;

        var json = Json(note);

        Assert.Equal(12, (int?)json["PaymentGroupCode"]);
        Assert.False(json.ContainsKey("DocDueDate"));
    }

    [Fact]
    public void Free_of_charge_usage_line_is_not_liable_and_carries_no_codes()
    {
        var json = Json(Note("E008,E009", Line("P000803", 500m, 125m, 146), Line("P000900", 10m, 1m, 56)));

        var lines = json["DocumentLines"]!.AsArray();
        var charged = lines.Single(l => (int?)l!["Usage"] == 146)!.AsObject();
        var shipment = lines.Single(l => (int?)l!["Usage"] == 56)!.AsObject();
        Assert.Equal(2, charged["WithholdingTaxLines"]!.AsArray().Count);
        Assert.False(charged.ContainsKey("WTLiable"));
        Assert.Equal("tNO", (string?)shipment["WTLiable"]);
        Assert.False(shipment.ContainsKey("WithholdingTaxLines"));
    }

    [Fact]
    public void None_marks_every_line_not_liable()
    {
        var json = Json(Note("NONE", Line("P000803", 500m, 125m, 146), Line("P000900", 10m, 1m, 47)));

        foreach (var line in json["DocumentLines"]!.AsArray())
        {
            Assert.Equal("tNO", (string?)line!["WTLiable"]);
            Assert.False(line.AsObject().ContainsKey("WithholdingTaxLines"));
        }
    }

    [Fact]
    public void Branch_without_nf_sequence_is_refused()
    {
        var ex = Assert.Throws<DefaultException>(() => Json(Note("E008", Line("P000803", 500m, 125m, 146)), Branch()));
        Assert.Equal(string.Format(SapCounterNoteDraftBuilder.NoSequenceMessage, "3"), ex.Message);
    }

    [Fact]
    public void Liable_line_without_withholding_codes_is_a_programming_error()
    {
        Assert.Throws<InvalidOperationException>(() => Json(Note(null, Line("P000803", 500m, 125m, 146))));
    }

    [Fact]
    public void Priced_withholding_without_codes_throws_and_priced_json_is_unchanged()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SapDraftLine.PricedWithholding("P000803", 1m, 1m, "02", 146, [], liable: true));

        Assert.Equal("""{"ItemCode":"P000803","Quantity":2,"UnitPrice":1.5,"WarehouseCode":"02","Usage":47}""",
            System.Text.Json.JsonSerializer.Serialize(SapDraftLine.Priced("P000803", 2m, 1.5m, "02", 47),
                B1SLayerServiceLayerClient.JsonOptions));
    }

    [Fact]
    public void Comments_are_cut_at_254_keeping_the_reference()
    {
        var text = SapCounterNoteDraftBuilder.Comments(Reference, new string('9', 300), "336", new DateTime(2026, 11, 30));
        Assert.Equal(254, text.Length);
        Assert.StartsWith("SIAGRO P112115 DOC ", text);
    }
}
