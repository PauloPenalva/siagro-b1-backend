using System.Text.Json.Nodes;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Esboço da devolução de compra (GAC-1226 fatia 5, spec §7), conferido contra o exemplo do desenho.</summary>
public class SapPurchaseReturnDraftBuilderTests
{
    private const string Reference = "P112230";
    private static readonly IReadOnlySet<int> FreeOfCharge = new HashSet<int> { 56 };
    private static readonly IReadOnlyList<string> Codes = ["E009"];
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly DateTime OriginDate = new(2026, 12, 2);

    private static PurchaseInvoice Origin(params PurchaseInvoiceItem[] lines)
    {
        var origin = Invoice(lines);
        origin.CardCode = "F008055";
        origin.SapDocEntry = 139151;
        origin.SapDocNum = 139151;
        return origin;
    }

    private static PurchaseInvoice Return(PurchaseInvoice origin, params (PurchaseInvoiceItem Of, decimal Quantity, int? Usage)[] lines)
    {
        var returned = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), CardCode = origin.CardCode, InvoiceNumber = "DE000025", IssuerType = DocumentIssuerType.Own,
            InvoiceType = PurchaseInvoiceType.Return, PurchaseInvoiceOriginKey = origin.Key, TruckingCompanyCode = "T000123",
            TruckCode = "ABC1D23", FreightTerms = FreightTerms.Fob, NetWeight = 40m, GrossWeight = 40m, BranchCode = "3",
        };
        foreach (var (of, quantity, usage) in lines)
            returned.Items.Add(new PurchaseInvoiceItem
            {
                Key = Guid.NewGuid(), ItemCode = of.ItemCode, Quantity = quantity, UnitPrice = of.UnitPrice,
                UsageCode = usage ?? of.UsageCode, PurchaseInvoiceItemOriginKey = of.Key,
            });
        return returned;
    }

    private static Branch SapBranch()
    {
        var branch = Branch();
        branch.SapNfSequenceCode = 44;
        return branch;
    }

    private static SapDraftRequest Draft(PurchaseInvoice returned, PurchaseInvoice origin, IReadOnlyList<string>? codes = null,
        Branch? branch = null, string? originNumber = "198255", string? reason = "Produto fora do padrão.")
    {
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(returned.Items);
        var baseLines = origin.Items.ToDictionary(i => i.Key!.Value, i => SapPurchaseInvoiceDraftBuilder.Ordered(origin.Items)
            .ToList().FindIndex(o => o.Key == i.Key));
        return SapPurchaseReturnDraftBuilder.Build(returned, ordered, origin, baseLines, branch ?? SapBranch(), Reference, "SP",
            Today, codes ?? Codes, FreeOfCharge, originNumber!, OriginDate, reason);
    }

    private static JsonObject Json(SapDraftRequest draft) => JsonNode.Parse(B1SLayerServiceLayerClient.SerializeDraft(draft))!.AsObject();

    [Fact]
    public void Spec_example_produces_the_expected_payload()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        var returned = Return(origin, (origin.Items.Single(), 40m, null));

        var json = Json(Draft(returned, origin));
        var text = json.ToJsonString();

        Assert.Equal("oPurchaseCreditNotes", (string?)json["DocObjectCode"]);
        Assert.Equal("F008055", (string?)json["CardCode"]);
        Assert.Equal(3, (int?)json["BPL_IDAssignedToInvoice"]);
        Assert.Equal(44, (int?)json["SequenceCode"]);
        Assert.Equal("2026-12-03", (string?)json["DocDate"]);
        Assert.Equal("2026-12-03", (string?)json["DocDueDate"]);
        // Sempre 0: sem ele o SAP herda da OPCH com retenção um desconto igual à retenção (fato do SAP de teste).
        Assert.Equal(0m, (decimal?)json["DiscountPercent"]);
        Assert.Equal("SIAGRO P112230 DOC DE000025. REF. A NF 198255 DO DIA 02/12/2026. Produto fora do padrão.",
            (string?)json["Comments"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"Incoterms":"1","Carrier":"T000123","Vehicle":"ABC1D23","VehicleState":"SP","NetWeight":40,"GrossWeight":40}
            """), json["TaxExtension"]), json["TaxExtension"]!.ToJsonString());

        var line = Assert.Single(json["DocumentLines"]!.AsArray())!.AsObject();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"Quantity":40,"WarehouseCode":"02","Usage":47,"BaseType":18,"BaseEntry":139151,"BaseLine":0,
             "WithholdingTaxLines":[{"WTCode":"E009"}]}
            """), line), line.ToJsonString());
        Assert.Contains("\"WithholdingTaxLines\":[{\"WTCode\":\"E009\"}]", text);

        foreach (var absent in new[] { "U_ChaveAcesso", "SequenceSerial", "SeriesString", "SequenceModel", "TaxCode", "ItemCode",
                     "UnitPrice", "WTLiable", "PaymentGroupCode", "TaxDate" })
            Assert.DoesNotContain(absent, text);
    }

    [Fact]
    public void Origin_without_withholding_marks_every_line_not_liable()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47), Line("P000900", 10m, 2m, 47));
        var returned = Return(origin, (origin.Items.First(), 40m, null), (origin.Items.Last(), 5m, null));

        var json = Json(Draft(returned, origin, codes: []));

        Assert.All(json["DocumentLines"]!.AsArray(), l =>
        {
            Assert.Equal("tNO", (string?)l!["WTLiable"]);
            Assert.Null(l["WithholdingTaxLines"]);
        });
    }

    [Fact]
    public void Free_of_charge_usage_is_not_liable_and_the_other_line_keeps_the_codes()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47), Line("P000900", 10m, 2m, 56));
        var returned = Return(origin, (origin.Items.First(), 40m, null), (origin.Items.Last(), 5m, null));

        var lines = Json(Draft(returned, origin))["DocumentLines"]!.AsArray();

        var free = lines.Single(l => (int?)l!["Usage"] == 56)!;
        var charged = lines.Single(l => (int?)l!["Usage"] == 47)!;
        Assert.Equal("tNO", (string?)free["WTLiable"]);
        Assert.Null(free["WithholdingTaxLines"]);
        Assert.Null(charged["WTLiable"]);
        Assert.Equal("E009", (string?)charged["WithholdingTaxLines"]![0]!["WTCode"]);
    }

    [Fact]
    public void Counter_note_return_carries_the_producer_note_number_and_date()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        var returned = Return(origin, (origin.Items.Single(), 40m, null));
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(returned.Items);
        var baseLines = new Dictionary<Guid, int> { [origin.Items.Single().Key!.Value] = 0 };

        var draft = SapPurchaseReturnDraftBuilder.Build(returned, ordered, origin, baseLines, SapBranch(), Reference, "SP", Today,
            Codes, FreeOfCharge, "000000078", new DateTime(2026, 11, 13), "Sem uso.");

        Assert.Equal("SIAGRO P112230 DOC DE000025. REF. A NF 78 DO DIA 13/11/2026. Sem uso.", draft.Comments);
    }

    [Fact]
    public void Comments_are_cut_at_254_and_blank_reason_is_left_out()
    {
        var longReason = new string('x', 400);

        var cut = SapPurchaseReturnDraftBuilder.Comments(Reference, "DE000025", "198255", OriginDate, longReason);
        var blank = SapPurchaseReturnDraftBuilder.Comments(Reference, "DE000025", "198255", OriginDate, "  ");

        Assert.Equal(254, cut.Length);
        Assert.StartsWith("SIAGRO P112230 DOC DE000025. REF. A NF 198255 DO DIA 02/12/2026. xxx", cut);
        Assert.Equal("SIAGRO P112230 DOC DE000025. REF. A NF 198255 DO DIA 02/12/2026.", blank);
    }

    [Fact]
    public void Comments_flatten_line_breaks_in_the_reason()
    {
        var text = SapPurchaseReturnDraftBuilder.Comments(Reference, "DE000025", "198255", OriginDate, "linha 1\r\nlinha 2\nlinha 3");

        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.EndsWith("linha 1 linha 2 linha 3", text);
    }

    [Fact]
    public void Branch_without_sequence_or_warehouse_is_refused()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        var returned = Return(origin, (origin.Items.Single(), 40m, null));

        var noSequence = Assert.Throws<DefaultException>(() => Draft(returned, origin, branch: Branch()));
        var noWarehouse = Assert.Throws<DefaultException>(() =>
            Draft(returned, origin, branch: new Branch { Code = "3", BranchName = "Filial", SapNfSequenceCode = 44 }));

        Assert.Equal("A filial 3 está sem a sequência de nota fiscal do SAP.", noSequence.Message);
        Assert.Equal("A filial 3 está sem o depósito do SAP configurado.", noWarehouse.Message);
    }

    [Fact]
    public void Line_without_a_mapped_base_line_is_refused()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        var returned = Return(origin, (origin.Items.Single(), 40m, null));

        var e = Assert.Throws<DefaultException>(() => SapPurchaseReturnDraftBuilder.Build(returned,
            SapPurchaseInvoiceDraftBuilder.Ordered(returned.Items), origin, new Dictionary<Guid, int>(), SapBranch(), Reference,
            "SP", Today, Codes, FreeOfCharge, "198255", OriginDate, null));

        Assert.Equal("A linha do item P000803 não foi achada na nota de entrada 139151 do SAP.", e.Message);
    }

    /// <summary>Revisão final, item 4d: a linha de origem apontada pela devolução não está na origem — a recusa nomeia a origem.</summary>
    [Fact]
    public void Origin_line_not_found_is_refused_naming_the_origin_line()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        origin.InvoiceNumber = "DE000020";
        var returned = Return(origin, (origin.Items.Single(), 40m, null));
        var missing = Guid.NewGuid();
        returned.Items.Single().PurchaseInvoiceItemOriginKey = missing;

        var e = Assert.Throws<DefaultException>(() => SapPurchaseReturnDraftBuilder.Build(returned,
            SapPurchaseInvoiceDraftBuilder.Ordered(returned.Items), origin, new Dictionary<Guid, int> { [missing] = 0 },
            SapBranch(), Reference, "SP", Today, Codes, FreeOfCharge, "198255", OriginDate, null));

        Assert.Equal("A linha de origem do item P000803 não foi achada no documento de origem DE000020.", e.Message);
    }

    [Fact]
    public void Origin_without_sap_document_is_refused()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47));
        origin.SapDocEntry = null;
        var returned = Return(origin, (origin.Items.Single(), 40m, null));

        Assert.Throws<DefaultException>(() => Draft(returned, origin));
    }

    [Fact]
    public void Based_withholding_line_follows_the_priced_withholding_rules()
    {
        Assert.Throws<InvalidOperationException>(() => SapDraftLine.BasedWithholding(18, 1, 0, 1m, "02", 47, [], liable: true));

        var notLiable = SapDraftLine.BasedWithholding(18, 1, 0, 1m, "02", 47, ["E009"], liable: false);
        var liable = SapDraftLine.BasedWithholding(18, 1, 0, 1m, "02", 47, ["E009", "E010"], liable: true);

        Assert.Equal("tNO", notLiable.WTLiable);
        Assert.Null(notLiable.WithholdingTaxLines);
        Assert.Null(liable.WTLiable);
        Assert.Equal(["E009", "E010"], liable.WithholdingTaxLines!.Select(w => w.WTCode));
    }

    [Fact]
    public void Plain_based_line_json_is_unchanged()
    {
        var draft = new SapDraftRequest("oCreditNotes", "C1", 3, "2026-12-03", 44, null, "x", null, null,
            [SapDraftLine.Based(13, 310026, 0, 40m, "02", 70)]);

        var line = Json(draft)["DocumentLines"]![0]!.ToJsonString();

        Assert.Equal("{\"Quantity\":40,\"WarehouseCode\":\"02\",\"Usage\":70,\"BaseType\":13,\"BaseEntry\":310026,\"BaseLine\":0}", line);
    }

    [Fact]
    public void Usage_and_liability_follow_the_origin_line_not_the_return_line()
    {
        var origin = Origin(Line("P000803", 100m, 1.25m, 47), Line("P000900", 10m, 2m, 56));
        // A devolução traz as utilizações trocadas: o payload e o tNO têm de seguir a origem.
        var returned = Return(origin, (origin.Items.First(), 40m, 56), (origin.Items.Last(), 5m, 47));

        var lines = Json(Draft(returned, origin))["DocumentLines"]!.AsArray();

        var charged = lines.Single(l => (decimal?)l!["Quantity"] == 40m)!;
        var free = lines.Single(l => (decimal?)l!["Quantity"] == 5m)!;
        Assert.Equal(47, (int?)charged["Usage"]);
        Assert.Null(charged["WTLiable"]);
        Assert.Equal("E009", (string?)charged["WithholdingTaxLines"]![0]!["WTCode"]);
        Assert.Equal(56, (int?)free["Usage"]);
        Assert.Equal("tNO", (string?)free["WTLiable"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("000")]
    public void Blank_origin_number_leaves_out_the_reference_sentence(string? number)
    {
        var text = SapPurchaseReturnDraftBuilder.Comments(Reference, "DE000025", number, OriginDate, "Motivo.");

        Assert.Equal("SIAGRO P112230 DOC DE000025 Motivo.", text);
        Assert.DoesNotContain("REF. A NF", text);
    }
}
