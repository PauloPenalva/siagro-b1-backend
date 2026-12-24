using System.Text.Json.Nodes;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Esboço da nota de crédito da devolução de venda (GAC-1226 fatia 2, spec §7.1/§7.3): baseado na nota de saída do SAP
/// (nota própria) ou externo (nota do cliente), com o payload exato das regras globais.
/// </summary>
public class SapSalesReturnDraftBuilderTests
{
    private const string Reference = "A1B2C3D4E5F6";
    private const int OriginDocEntry = 310026;

    /// <summary>Dia do lançamento no SAP (hoje), posterior ao da devolução (30/11).</summary>
    private static readonly DateOnly Today = new(2026, 12, 1);

    private static SalesInvoice Origin() => new()
    {
        Key = Guid.NewGuid(), CardCode = "C004587", InvoiceNumber = "000002388", InvoiceType = SalesInvoiceType.Normal,
        TaxDocumentNumber = "000198051", TaxDocumentSeries = "1", SapDraftEntry = 131000, SapDocEntry = OriginDocEntry,
    };

    private static SalesInvoice Return(params (string Item, decimal Quantity, decimal Price, int? Usage)[] lines)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C004587", InvoiceNumber = "000002390", InvoiceType = SalesInvoiceType.Return,
            IsNfeReturn = true, TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceDate = new DateTime(2026, 11, 30, 14, 5, 0),
            // Rodada residual R3: transporte e pesos da PRÓPRIA devolução (a venda inteira pesava 3.000).
            FreightTerms = FreightTerms.Fob, TruckingCompanyCode = "F004702", TruckCode = "ABC1D23", NetWeight = 300m,
            GrossWeight = 310m,
            Comments = "Recusa da carga CG000001. Devolução da NF-e 198051 série 1 (doc.saída 000002388). Motivo: umidade",
        };
        foreach (var (item, quantity, price, usage) in lines)
            invoice.Items.Add(new SalesInvoiceItem
            {
                ItemCode = item, UnitOfMeasureCode = "KG", Quantity = quantity, UnitPrice = price, UsageCode = usage,
            });
        return invoice;
    }

    private static Branch Branch() => new() { Code = "3", BranchName = "Filial", SapNfSequenceCode = 44, SapWarehouseCode = "02" };

    private static readonly IReadOnlyList<SapInvoiceLineRef> OneLine = [new(0, "P026031", 100m)];

    private static void AssertSameJson(string expected, SapDraftRequest draft)
    {
        var actual = B1SLayerServiceLayerClient.SerializeDraft(draft);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)),
            $"JSON diferente.\nesperado: {expected}\nobtido:   {actual}");
    }

    [Fact]
    public void Based_draft_with_one_partial_line_is_the_exact_payload()
    {
        var draft = SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, 70)), Origin(), Branch(), OneLine, Reference, "CG000001", vehicleState: "PR");

        AssertSameJson("""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-11-30",
             "SequenceCode":44,
             "Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390 CARGA CG000001 Recusa da carga CG000001. Devolução da NF-e 198051 série 1 (doc.saída 000002388). Motivo: umidade",
             "TaxExtension":{"Incoterms":"1","Carrier":"F004702","Vehicle":"ABC1D23","VehicleState":"PR","NetWeight":300,"GrossWeight":310},
             "DocumentLines":[{"BaseType":13,"BaseEntry":310026,"BaseLine":0,"Quantity":40,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
    }

    [Fact]
    public void Based_draft_rebuilt_by_transmit_carries_today_in_the_three_dates()
    {
        // Revisão final D1: a devolução foi confirmada em 30/11 e é transmitida em 01/12.
        var draft = SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, 70)), Origin(), Branch(), OneLine, Reference, "CG000001", Today, "PR");

        AssertSameJson("""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-01",
             "TaxDate":"2026-12-01","DocDueDate":"2026-12-01","SequenceCode":44,
             "Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390 CARGA CG000001 Recusa da carga CG000001. Devolução da NF-e 198051 série 1 (doc.saída 000002388). Motivo: umidade",
             "TaxExtension":{"Incoterms":"1","Carrier":"F004702","Vehicle":"ABC1D23","VehicleState":"PR","NetWeight":300,"GrossWeight":310},
             "DocumentLines":[{"BaseType":13,"BaseEntry":310026,"BaseLine":0,"Quantity":40,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
    }

    /// <summary>
    /// E2E F1 (GAC-1226 parte A): a devolução FÍSICA não manda o texto ao contribuinte (<c>TaxPayerComments</c>) ao SAP —
    /// o payload segue byte a byte o de antes da correção, com ou sem esse texto, na confirmação e no esboço refeito hoje.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Physical_return_payload_does_not_change_with_the_tax_payer_text(bool rebuiltToday)
    {
        var returnInvoice = Return(("P026031", 40m, 2.5m, 70));
        returnInvoice.TaxPayerComments = "DEVOLUÇÃO REFERENTE A NOTA FISCAL Nº 198051";

        var draft = SapSalesReturnDraftBuilder.BuildBased(returnInvoice, Origin(), Branch(), OneLine, Reference, "CG000001",
            rebuiltToday ? Today : null, "PR");

        var dates = rebuiltToday
            ? """ "DocDate":"2026-12-01","TaxDate":"2026-12-01","DocDueDate":"2026-12-01", """
            : """ "DocDate":"2026-11-30", """;
        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,{{dates}}
             "SequenceCode":44,
             "Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390 CARGA CG000001 Recusa da carga CG000001. Devolução da NF-e 198051 série 1 (doc.saída 000002388). Motivo: umidade",
             "TaxExtension":{"Incoterms":"1","Carrier":"F004702","Vehicle":"ABC1D23","VehicleState":"PR","NetWeight":300,"GrossWeight":310},
             "DocumentLines":[{"BaseType":13,"BaseEntry":310026,"BaseLine":0,"Quantity":40,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
    }

    /// <summary>
    /// E2E F1 (GAC-1226 parte A): o texto da devolução fiscal ("DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº …") vai ao
    /// SAP no mesmo campo do complemento (<c>ClosingRemarks</c>), na confirmação e no esboço refeito com a data de hoje.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fiscal_return_sends_its_tax_payer_text_in_the_closing_remarks(bool rebuiltToday)
    {
        var returnInvoice = Return(("P026031", 40m, 2.5m, 70));
        returnInvoice.InvoiceType = SalesInvoiceType.FiscalReturn;
        returnInvoice.Comments = null;
        returnInvoice.TaxPayerComments = "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 198051";

        var draft = SapSalesReturnDraftBuilder.BuildBased(returnInvoice, Origin(), Branch(), OneLine, Reference, null,
            rebuiltToday ? Today : null);

        Assert.Equal("DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 198051", draft.ClosingRemarks);
        Assert.Equal("DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº 198051",
            JsonNode.Parse(B1SLayerServiceLayerClient.SerializeDraft(draft))!["ClosingRemarks"]!.GetValue<string>());
    }

    [Fact]
    public void Fiscal_return_without_tax_payer_text_sends_no_closing_remarks()
    {
        var returnInvoice = Return(("P026031", 40m, 2.5m, 70));
        returnInvoice.InvoiceType = SalesInvoiceType.FiscalReturn;
        returnInvoice.TaxPayerComments = "  ";

        Assert.Null(SapSalesReturnDraftBuilder.BuildBased(returnInvoice, Origin(), Branch(), OneLine, Reference, null).ClosingRemarks);
    }

    [Fact]
    public void Dated_reference_carries_the_draft_date_and_is_neither_hex_nor_external()
    {
        var reference = SapDocumentRequestLog.NewDatedReference(Today);

        Assert.Matches("^T261201[0-9A-F]{5}$", reference);
        Assert.Equal(Today, SapDocumentRequestLog.DateOfReference(reference));
        Assert.False(SapDocumentRequestLog.IsExternalReference(reference));
        Assert.Null(SapDocumentRequestLog.DateOfReference(Reference));
        Assert.Null(SapDocumentRequestLog.DateOfReference(SapDocumentRequestLog.NewExternalReference()));
        Assert.Null(SapDocumentRequestLog.DateOfReference(null));
    }

    [Fact]
    public void Based_draft_with_two_lines_finds_each_base_line_by_item()
    {
        IReadOnlyList<SapInvoiceLineRef> lines = [new(0, "P026031", 100m), new(1, "P026032", 50m)];

        var draft = SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026032", 50m, 3m, 71), ("P026031", 10m, 2.5m, 70)), Origin(), Branch(), lines, Reference, null);

        Assert.Equal(
            [SapDraftLine.Based(13, OriginDocEntry, 1, 50m, "02", 71), SapDraftLine.Based(13, OriginDocEntry, 0, 10m, "02", 70)],
            draft.DocumentLines);
        Assert.StartsWith("SIAGRO A1B2C3D4E5F6 DOC 000002390 Recusa", draft.Comments);
        Assert.Null(draft.PaymentGroupCode);
        Assert.Equal(new SapDraftTaxExtension("1", "F004702", "ABC1D23", null, 300m, 310m), draft.TaxExtension);
        Assert.Null(draft.ClosingRemarks);
        Assert.Null(draft.UserFieldProperties);
    }

    [Fact]
    public void Based_comments_are_cut_at_the_sale_limit_and_keep_one_line()
    {
        var returnInvoice = Return(("P026031", 40m, 2.5m, 70));
        returnInvoice.Comments = "Motivo:\r\n  " + new string('x', 400);

        var draft = SapSalesReturnDraftBuilder.BuildBased(returnInvoice, Origin(), Branch(), OneLine, Reference, "CG000001");

        Assert.Equal(254, draft.Comments.Length);
        Assert.StartsWith("SIAGRO A1B2C3D4E5F6 DOC 000002390 CARGA CG000001 Motivo: xxx", draft.Comments);
    }

    [Fact]
    public void Item_not_found_in_the_sap_invoice_refuses()
    {
        var e = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return(("MILHO", 40m, 2.5m, 70)), Origin(), Branch(), OneLine, Reference, null));

        Assert.Equal(string.Format(SapSalesReturnDraftBuilder.OriginLineNotFoundMessage, "MILHO", "198051"), e.Message);
    }

    [Fact]
    public void Item_in_more_than_one_sap_invoice_line_refuses()
    {
        IReadOnlyList<SapInvoiceLineRef> lines = [new(0, "P026031", 60m), new(1, "P026031", 40m)];

        var e = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, 70)), Origin(), Branch(), lines, Reference, null));

        Assert.Equal(string.Format(SapSalesReturnDraftBuilder.OriginLineAmbiguousMessage, "P026031", "198051"), e.Message);
    }

    [Fact]
    public void Return_line_without_usage_refuses()
    {
        var e = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, null)), Origin(), Branch(), OneLine, Reference, null));

        Assert.Equal(
            "A devolução do documento 000002388 não tem natureza de operação: confira a natureza na venda de origem.",
            e.Message);
    }

    [Fact]
    public void Origin_without_sap_invoice_refuses()
    {
        var origin = Origin();
        origin.SapDocEntry = null;

        Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, 70)), origin, Branch(), OneLine, Reference, null));
    }

    [Theory]
    [InlineData(null, "02")]
    [InlineData(44, "")]
    public void Branch_without_sequence_or_warehouse_refuses(int? sequence, string warehouse)
    {
        var branch = Branch();
        branch.SapNfSequenceCode = sequence;
        branch.SapWarehouseCode = warehouse;

        Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return(("P026031", 40m, 2.5m, 70)), Origin(), branch, OneLine, Reference, null));
    }

    [Fact]
    public void External_draft_is_the_exact_payload()
    {
        var key = "29261111222333000181550070001982381123456780";
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "000198238", "007", key, new DateTime(2026, 11, 28));

        var draft = SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, 70)), Origin(), Branch(), taxDocument, Reference, Today);

        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-01",
             "TaxDate":"2026-11-28","SequenceCode":-2,"SequenceSerial":198238,"SeriesString":"7","SequenceModel":"39",
             "U_ChaveAcesso":"{{key}}","Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390 DEV REF NF 198051.",
             "DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.5,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
    }

    /// <summary>Devolução do cliente (parte B): <c>FiscalReturn</c> com a nota emitida pelo cliente, sem NF citada.</summary>
    private static SalesInvoice CustomerReturn(string? taxPayerText)
    {
        var invoice = Return(("P026031", 10m, 2.5m, 70));
        invoice.InvoiceType = SalesInvoiceType.FiscalReturn;
        invoice.TaxDocumentIssuedByThirdParty = true;
        invoice.Comments = null;
        invoice.TaxPayerComments = taxPayerText;
        return invoice;
    }

    private const string CustomerKey = "29261111222333000181550070001982381123456780";

    private static SapDraftRequest CustomerDraft(string? taxPayerText) => SapSalesReturnDraftBuilder.BuildExternal(
        CustomerReturn(taxPayerText), null, Branch(),
        new InformTaxDocumentRequest(Guid.NewGuid(), "000198238", "007", CustomerKey, new DateTime(2026, 11, 28)),
        Reference, Today);

    /// <summary>
    /// S-3 da conferência real no SAP de teste: o "Texto fiscal" digitado em "Registrar devolução do cliente" ficava no
    /// Siagro e a ORIN saía com <c>Footer</c> NULL. Vai no mesmo campo e pela mesma regra da devolução fiscal própria e do
    /// complemento (<c>ClosingRemarks</c>, o texto como gravado).
    /// </summary>
    [Fact]
    public void Customer_return_sends_its_tax_payer_text_in_the_closing_remarks()
    {
        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-01",
             "TaxDate":"2026-11-28","SequenceCode":-2,"SequenceSerial":198238,"SeriesString":"7","SequenceModel":"39",
             "U_ChaveAcesso":"{{CustomerKey}}","Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390",
             "ClosingRemarks":"Devolução por avaria\nconforme NF do cliente",
             "DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.5,"Usage":70,"WarehouseCode":"02"}]}
            """, CustomerDraft("Devolução por avaria\nconforme NF do cliente"));
    }

    /// <summary>Sem texto: o pedido é o mesmo de antes da correção, sem <c>ClosingRemarks</c>.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Customer_return_without_tax_payer_text_keeps_the_request_unchanged(string? taxPayerText)
    {
        Assert.Equal(
            "{\"DocObjectCode\":\"oCreditNotes\",\"CardCode\":\"C004587\",\"BPL_IDAssignedToInvoice\":3,\"DocDate\":\"2026-12-01\"," +
            "\"SequenceCode\":-2,\"Comments\":\"SIAGRO A1B2C3D4E5F6 DOC 000002390\",\"DocumentLines\":[{\"ItemCode\":\"P026031\"," +
            "\"Quantity\":10,\"UnitPrice\":2.5,\"WarehouseCode\":\"02\",\"Usage\":70}],\"TaxDate\":\"2026-11-28\"," +
            "\"SequenceSerial\":198238,\"SeriesString\":\"7\",\"SequenceModel\":\"39\",\"U_ChaveAcesso\":\"" + CustomerKey + "\"}",
            B1SLayerServiceLayerClient.SerializeDraft(CustomerDraft(taxPayerText)));
    }

    /// <summary>
    /// O "Informar Nota Fiscal" da devolução FÍSICA (tipo <c>Return</c>) monta o mesmo esboço externo: com texto ao
    /// contribuinte no documento, o pedido segue o de antes (nada de <c>ClosingRemarks</c>).
    /// </summary>
    [Fact]
    public void Physical_return_external_payload_does_not_change_with_the_tax_payer_text()
    {
        var returnInvoice = Return(("P026031", 10m, 2.5m, 70));
        returnInvoice.TaxPayerComments = "DEVOLUÇÃO REFERENTE A NOTA FISCAL Nº 198051";
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "000198238", "007", CustomerKey, new DateTime(2026, 11, 28));

        var draft = SapSalesReturnDraftBuilder.BuildExternal(returnInvoice, Origin(), Branch(), taxDocument, Reference, Today);

        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-01",
             "TaxDate":"2026-11-28","SequenceCode":-2,"SequenceSerial":198238,"SeriesString":"7","SequenceModel":"39",
             "U_ChaveAcesso":"{{CustomerKey}}","Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390 DEV REF NF 198051.",
             "DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.5,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
    }

    [Fact]
    public void External_series_zero_stays_zero()
    {
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "1", "000", new string('1', 44), new DateTime(2026, 11, 28));

        var draft = SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, 70)), Origin(), Branch(), taxDocument, Reference, Today);

        Assert.Equal("0", draft.SeriesString);
        Assert.Equal(1, draft.SequenceSerial);
    }

    [Fact]
    public void External_number_that_is_not_numeric_refuses()
    {
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "12A", "1", new string('1', 44), new DateTime(2026, 11, 28));

        Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, 70)), Origin(), Branch(), taxDocument, Reference, Today));
    }

    [Fact]
    public void External_line_without_usage_refuses()
    {
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "1", "1", new string('1', 44), new DateTime(2026, 11, 28));

        var e = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, null)), Origin(), Branch(), taxDocument, Reference, Today));

        Assert.StartsWith("A devolução do documento 000002388 não tem natureza de operação", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void Return_line_without_item_refuses_in_both_shapes(string? itemCode)
    {
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "1", "1", new string('1', 44), new DateTime(2026, 11, 28));

        var based = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildBased(
            Return((itemCode!, 40m, 2.5m, 70)), Origin(), Branch(), OneLine, Reference, null));
        var external = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildExternal(
            Return((itemCode!, 10m, 2.5m, 70)), Origin(), Branch(), taxDocument, Reference, Today));

        Assert.Equal("A devolução do documento 000002388 tem linha sem produto.", based.Message);
        Assert.Equal(based.Message, external.Message);
    }

    [Fact]
    public void External_without_origin_has_no_dev_ref_text_and_keeps_the_rest_of_the_payload()
    {
        var key = "29261111222333000181550070001982381123456780";
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "000198238", "007", key, new DateTime(2026, 11, 28));

        var draft = SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, 70)), null, Branch(), taxDocument, Reference, Today);

        AssertSameJson($$"""
            {"DocObjectCode":"oCreditNotes","CardCode":"C004587","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-01",
             "TaxDate":"2026-11-28","SequenceCode":-2,"SequenceSerial":198238,"SeriesString":"7","SequenceModel":"39",
             "U_ChaveAcesso":"{{key}}","Comments":"SIAGRO A1B2C3D4E5F6 DOC 000002390",
             "DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.5,"Usage":70,"WarehouseCode":"02"}]}
            """, draft);
        Assert.DoesNotContain("DEV REF NF", draft.Comments);
    }

    [Fact]
    public void External_without_origin_names_the_document_itself_when_a_line_has_no_usage_or_item()
    {
        var taxDocument = new InformTaxDocumentRequest(Guid.NewGuid(), "1", "1", new string('1', 44), new DateTime(2026, 11, 28));

        var usage = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildExternal(
            Return(("P026031", 10m, 2.5m, null)), null, Branch(), taxDocument, Reference, Today));
        var item = Assert.Throws<DefaultException>(() => SapSalesReturnDraftBuilder.BuildExternal(
            Return((" ", 10m, 2.5m, 70)), null, Branch(), taxDocument, Reference, Today));

        Assert.StartsWith("A devolução do documento 000002390 não tem natureza de operação", usage.Message);
        Assert.Equal("A devolução do documento 000002390 tem linha sem produto.", item.Message);
    }
}
