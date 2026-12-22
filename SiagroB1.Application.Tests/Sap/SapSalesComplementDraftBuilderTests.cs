using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Esboço do complemento de valor no SAP (GAC-1226 parte A, spec §5.1): nota de saída com uma linha e a NF citada referenciada.</summary>
public class SapSalesComplementDraftBuilderTests
{
    private const string Reference = "A1B2C3D4E5F6";

    private static SalesInvoice NewOrigin(int? docEntry = 309604) => new()
    {
        CardCode = "C0001", Key = Guid.NewGuid(), InvoiceType = SalesInvoiceType.Normal, InvoiceNumber = "000009876", SapDocEntry = docEntry,
    };

    private static SalesInvoice NewComplement(SalesInvoice origin, int? usage = 70, int? payment = -1, bool valueOnly = false,
        decimal quantity = 1_000m, decimal price = 0.5m)
    {
        var invoice = new SalesInvoice
        {
            CardCode = "C0001", InvoiceNumber = "000012345", InvoiceDate = new DateTime(2026, 12, 22),
            InvoiceType = SalesInvoiceType.Complement, TaxDocumentKind = TaxDocumentKind.Nfe, IsNfeReturn = false,
            SalesInvoiceOriginKey = origin.Key, PaymentConditionCode = payment,
            TaxPayerComments = "COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº 9876",
        };
        invoice.Items.Add(new SalesInvoiceItem
        {
            ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = valueOnly ? 1m : quantity,
            UnitPrice = valueOnly ? 500m : price, UsageCode = usage, ValueOnly = valueOnly,
        });
        return invoice;
    }

    private static Branch NewBranch() => new()
    {
        Code = "3", BranchName = "Filial", SapNfSequenceCode = 44, SapWarehouseCode = "02",
    };

    [Fact]
    public void Draft_is_a_sales_invoice_with_one_priced_line_and_the_cited_note_referenced()
    {
        var origin = NewOrigin();
        var invoice = NewComplement(origin);

        var d = SapSalesComplementDraftBuilder.Build(invoice, origin, NewBranch(), Reference, "CG001844");

        Assert.Equal("oInvoices", d.DocObjectCode);
        Assert.Equal("C0001", d.CardCode);
        Assert.Equal(3, d.BPL_IDAssignedToInvoice);
        Assert.Equal("2026-12-22", d.DocDate);
        Assert.Equal(44, d.SequenceCode);
        Assert.Equal(-1, d.PaymentGroupCode);
        Assert.Equal(SapSalesInvoiceDraftBuilder.Comments(Reference, "000012345", "CG001844"), d.Comments);
        Assert.Equal("COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº 9876", d.ClosingRemarks);
        Assert.Equal(new SapDraftTaxExtension("9", null, null, null, 0m, 0m), d.TaxExtension);
        Assert.Equal(SapDraftLine.Priced("SOJA", 1_000m, 0.5m, "02", 70), Assert.Single(d.DocumentLines));
        var reference = Assert.Single(d.DocumentReferences!);
        Assert.Equal(new SapDraftDocumentReference(309604, "rot_SalesInvoice", "lrt_00"), reference);
    }

    [Fact]
    public void Value_only_line_keeps_quantity_one_and_the_amount_as_price()
    {
        var origin = NewOrigin();
        var d = SapSalesComplementDraftBuilder.Build(NewComplement(origin, valueOnly: true), origin, NewBranch(), Reference, null);

        Assert.Equal(SapDraftLine.Priced("SOJA", 1m, 500m, "02", 70), Assert.Single(d.DocumentLines));
        Assert.Equal(SapSalesInvoiceDraftBuilder.Comments(Reference, "000012345", null), d.Comments);
    }

    [Fact]
    public void Document_references_are_serialized_with_the_service_layer_names()
    {
        var origin = NewOrigin();
        var json = B1SLayerServiceLayerClient.SerializeDraft(
            SapSalesComplementDraftBuilder.Build(NewComplement(origin), origin, NewBranch(), Reference, null));

        Assert.Contains("\"DocumentReferences\":[{\"RefDocEntr\":309604,\"RefObjType\":\"rot_SalesInvoice\",\"LinkRefTyp\":\"lrt_00\"}]", json);
    }

    [Fact]
    public void Sale_draft_without_references_omits_the_member_from_the_json()
    {
        var draft = new SapDraftRequest("oInvoices", "C0001", 3, "2026-11-27", 42, -1, "SIAGRO X", null, null,
            [SapDraftLine.Priced("SOJA", 1m, 1m, "01", 9)]);

        Assert.DoesNotContain("DocumentReferences", B1SLayerServiceLayerClient.SerializeDraft(draft));
    }

    [Fact]
    public void More_than_one_line_is_refused()
    {
        var origin = NewOrigin();
        var invoice = NewComplement(origin);
        invoice.Items.Add(new SalesInvoiceItem { ItemCode = "MILHO", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m, UsageCode = 70 });

        var e = Assert.Throws<DefaultException>(() => SapSalesComplementDraftBuilder.EnsureSupported(invoice, origin));
        Assert.Equal("Documento com mais de um item ainda não é enviado ao SAP.", e.Message);
    }

    [Theory]
    [InlineData(null, -1)]
    [InlineData(70, null)]
    public void Missing_usage_or_payment_condition_is_refused(int? usage, int? payment)
    {
        var origin = NewOrigin();

        var e = Assert.Throws<DefaultException>(() =>
            SapSalesComplementDraftBuilder.EnsureSupported(NewComplement(origin, usage, payment), origin));
        Assert.Equal("O documento está sem natureza de operação ou condição de pagamento.", e.Message);
    }

    [Fact]
    public void Origin_without_a_sap_note_is_refused()
    {
        var origin = NewOrigin(docEntry: null);

        var e = Assert.Throws<DefaultException>(() =>
            SapSalesComplementDraftBuilder.EnsureSupported(NewComplement(origin), origin));
        Assert.Equal("A NF citada não tem nota no SAP.", e.Message);
    }

    [Fact]
    public void Build_applies_the_same_refusals()
    {
        var origin = NewOrigin(docEntry: null);

        Assert.Throws<DefaultException>(() =>
            SapSalesComplementDraftBuilder.Build(NewComplement(origin), origin, NewBranch(), Reference, null));
    }
}
