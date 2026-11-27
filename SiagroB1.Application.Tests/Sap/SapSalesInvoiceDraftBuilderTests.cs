using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap;

public class SapSalesInvoiceDraftBuilderTests
{
    private static SalesInvoice NewInvoice(int? usage = 70, int? payment = -1)
    {
        var invoice = new SalesInvoice
        {
            CardCode = "C0001",
            InvoiceNumber = "000012345",
            InvoiceDate = new DateTime(2026, 11, 27),
            PaymentConditionCode = payment,
            TruckingCompanyCode = "F004702",
            TruckCode = "ABC1D23",
            FreightTerms = FreightTerms.Cif,
            GrossWeight = 90000m,
            NetWeight = 90000m,
            TaxPayerComments = "Informações do contribuinte"
        };
        invoice.Items.Add(new SalesInvoiceItem
        {
            ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 90000m, UnitPrice = 2.05m, UsageCode = usage
        });
        return invoice;
    }

    private static Branch NewBranch(string? code = "3") => new()
    {
        Code = code, BranchName = "Filial", SapNfSequenceCode = 44, SapWarehouseCode = "02"
    };

    [Fact]
    public void Draft_carries_the_fields_of_the_design()
    {
        var invoice = NewInvoice();
        var d = SapSalesInvoiceDraftBuilder.Build(invoice, NewBranch(), "PR", "A1B2C3D4E5F6", "CG001844");

        Assert.Equal("oInvoices", d.DocObjectCode);
        Assert.Equal("C0001", d.CardCode);
        Assert.Equal(3, d.BPL_IDAssignedToInvoice);
        Assert.Equal("2026-11-27", d.DocDate);
        Assert.Equal(44, d.SequenceCode);
        Assert.Equal(-1, d.PaymentGroupCode);
        Assert.Equal("SIAGRO A1B2C3D4E5F6 DOC 000012345 CARGA CG001844", d.Comments);
        Assert.Equal(invoice.TaxPayerComments, d.ClosingRemarks);
        Assert.Equal(new SapDraftTaxExtension("0", "F004702", "ABC1D23", "PR", 90000m, 90000m), d.TaxExtension);
        Assert.Equal(new SapDraftLine("SOJA", 90000m, 2.05m, "02", 70), Assert.Single(d.DocumentLines));
    }

    [Theory]
    [InlineData(FreightTerms.Cif, "0")]
    [InlineData(FreightTerms.Fob, "1")]
    [InlineData(FreightTerms.Ter, "2")]
    [InlineData(FreightTerms.None, "9")]
    public void Incoterms_maps_freight_terms(FreightTerms terms, string expected)
        => Assert.Equal(expected, SapSalesInvoiceDraftBuilder.Incoterms(terms));

    [Fact]
    public void Dollar_contract_is_refused()
    {
        var ex = Assert.Throws<DefaultException>(() =>
            SapSalesInvoiceDraftBuilder.EnsureSupported(NewInvoice(), CurrencyType.Usd));
        Assert.Equal("Contrato em dólar ainda não é faturado pelo SAP a partir do Siagro.", ex.Message);
    }

    [Fact]
    public void Two_items_are_refused()
    {
        var invoice = NewInvoice();
        invoice.Items.Add(new SalesInvoiceItem { ItemCode = "MILHO", UnitOfMeasureCode = "KG", UsageCode = 70 });
        var ex = Assert.Throws<DefaultException>(() =>
            SapSalesInvoiceDraftBuilder.EnsureSupported(invoice, CurrencyType.Brl));
        Assert.Equal("Documento com mais de um item ainda não é enviado ao SAP.", ex.Message);
    }

    [Fact]
    public void Return_or_other_kind_is_refused()
    {
        var returned = NewInvoice();
        returned.InvoiceType = SalesInvoiceType.Return;
        var other = NewInvoice();
        other.TaxDocumentKind = TaxDocumentKind.Other;
        foreach (var invoice in new[] { returned, other })
        {
            var ex = Assert.Throws<DefaultException>(() =>
                SapSalesInvoiceDraftBuilder.EnsureSupported(invoice, CurrencyType.Brl));
            Assert.Equal("Só documento Normal do tipo NF-e é enviado ao SAP.", ex.Message);
        }
    }

    [Fact]
    public void Missing_usage_or_payment_condition_is_refused()
    {
        foreach (var invoice in new[] { NewInvoice(usage: null), NewInvoice(payment: null) })
        {
            var ex = Assert.Throws<DefaultException>(() =>
                SapSalesInvoiceDraftBuilder.EnsureSupported(invoice, CurrencyType.Brl));
            Assert.Equal("O documento está sem natureza de operação ou condição de pagamento do complemento fiscal.", ex.Message);
        }
    }

    [Fact]
    public void Supported_invoice_passes()
        => SapSalesInvoiceDraftBuilder.EnsureSupported(NewInvoice(), CurrencyType.Brl);

    [Fact]
    public void Branch_code_that_is_not_a_number_is_refused()
    {
        var ex = Assert.Throws<DefaultException>(() =>
            SapSalesInvoiceDraftBuilder.Build(NewInvoice(), NewBranch("ABC"), "PR", "REF", null));
        Assert.Equal("A filial ABC não corresponde a uma filial do SAP.", ex.Message);
    }

    [Fact]
    public void Branch_without_sequence_or_warehouse_is_refused()
    {
        var noSequence = NewBranch();
        noSequence.SapNfSequenceCode = null;
        var noWarehouse = NewBranch();
        noWarehouse.SapWarehouseCode = " ";
        foreach (var branch in new[] { noSequence, noWarehouse })
        {
            var ex = Assert.Throws<DefaultException>(() =>
                SapSalesInvoiceDraftBuilder.Build(NewInvoice(), branch, "PR", "REF", null));
            Assert.Contains("filial 3", ex.Message);
        }
    }

    [Fact]
    public void Blank_taxpayer_comments_become_null_closing_remarks()
    {
        var invoice = NewInvoice();
        invoice.TaxPayerComments = "  ";
        var d = SapSalesInvoiceDraftBuilder.Build(invoice, NewBranch(), null, "REF", null);
        Assert.Null(d.ClosingRemarks);
    }

    [Theory]
    [InlineData("REF", "123", "CG1", "SIAGRO REF DOC 123 CARGA CG1")]
    [InlineData("REF", null, "CG1", "SIAGRO REF CARGA CG1")]
    [InlineData("REF", " ", null, "SIAGRO REF")]
    [InlineData("REF", "123", "", "SIAGRO REF DOC 123")]
    public void Comments_omits_blank_segments(string reference, string? number, string? load, string expected)
        => Assert.Equal(expected, SapSalesInvoiceDraftBuilder.Comments(reference, number, load));

    [Fact]
    public void Comments_truncates_the_tail_to_254_and_keeps_the_reference()
    {
        var result = SapSalesInvoiceDraftBuilder.Comments("A1B2C3D4E5F6", "000012345", new string('X', 400));
        Assert.Equal(254, result.Length);
        Assert.StartsWith("SIAGRO A1B2C3D4E5F6 DOC 000012345 CARGA XXX", result);
    }

    [Fact]
    public void Blank_carrier_truck_and_state_become_null()
    {
        var invoice = NewInvoice();
        invoice.TruckingCompanyCode = "";
        invoice.TruckCode = "  ";
        var d = SapSalesInvoiceDraftBuilder.Build(invoice, NewBranch(), "", "REF", null);
        Assert.Null(d.TaxExtension.Carrier);
        Assert.Null(d.TaxExtension.Vehicle);
        Assert.Null(d.TaxExtension.VehicleState);
    }

    [Fact]
    public void Build_refuses_zero_or_two_items_with_default_exception()
    {
        var none = NewInvoice();
        none.Items.Clear();
        var two = NewInvoice();
        two.Items.Add(new SalesInvoiceItem { ItemCode = "MILHO", UnitOfMeasureCode = "KG", UsageCode = 70 });
        foreach (var invoice in new[] { none, two })
        {
            var ex = Assert.Throws<DefaultException>(() =>
                SapSalesInvoiceDraftBuilder.Build(invoice, NewBranch(), "PR", "REF", null));
            Assert.Equal("Documento com mais de um item ainda não é enviado ao SAP.", ex.Message);
        }
    }

    [Fact]
    public void Missing_invoice_date_is_refused()
    {
        var invoice = NewInvoice();
        invoice.InvoiceDate = null;
        var ex = Assert.Throws<DefaultException>(() =>
            SapSalesInvoiceDraftBuilder.Build(invoice, NewBranch(), "PR", "REF", null));
        Assert.Equal("O documento está sem data.", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Comments_with_blank_reference_is_a_programming_error(string reference)
        => Assert.Throws<ArgumentException>(() => SapSalesInvoiceDraftBuilder.Comments(reference, "1", null));
}
