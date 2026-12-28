using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.SapPurchaseInvoiceTestData;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// O que torna a nota de entrada de terceiro lançável no SAP (GAC-1226 fatia 3, spec §6.2 passo 1 e §7): nota completa e
/// coerente, emissão não futura, linhas completas, sem encargos de linha, unidade = unidade de estoque do item no SAP.
/// </summary>
public class SapPurchaseInvoicePostingRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 1);

    private static Dictionary<string, string?> Uoms(params (string Item, string? Uom)[] items) =>
        items.ToDictionary(i => i.Item, i => i.Uom, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string?> Kg = Uoms(("P000803", "KG"), ("P000900", "KG"));

    private static void Ensure(PurchaseInvoice invoice, IReadOnlyDictionary<string, string?>? uoms = null,
        string? taxId = SupplierTaxId, DateOnly? today = null) =>
        SapPurchaseInvoicePostingRules.Ensure(invoice, invoice.Items.ToList(), taxId, uoms ?? Kg, today ?? Today);

    private static string Refused(PurchaseInvoice invoice, IReadOnlyDictionary<string, string?>? uoms = null,
        string? taxId = SupplierTaxId, DateOnly? today = null) =>
        Assert.Throws<DefaultException>(() => Ensure(invoice, uoms, taxId, today)).Message;

    private static PurchaseInvoice Good() => Invoice(Line("P000803", 100m, 1.25m, 47));

    [Theory]
    [InlineData(PurchaseFutureDeliveryRole.None, null)]
    [InlineData(PurchaseFutureDeliveryRole.Mother, null)]
    [InlineData(PurchaseFutureDeliveryRole.Remittance, 9001)]
    public void Future_delivery_that_can_be_posted_passes(PurchaseFutureDeliveryRole role, int? motherDocEntry)
    {
        SapPurchaseInvoicePostingRules.EnsureFutureDelivery(role, motherDocEntry);
    }

    [Fact]
    public void Remittance_of_a_mother_outside_sap_is_refused()
    {
        var e = Assert.Throws<DefaultException>(() =>
            SapPurchaseInvoicePostingRules.EnsureFutureDelivery(PurchaseFutureDeliveryRole.Remittance, null));

        Assert.Equal("Lance a NF mãe no SAP antes da remessa.", e.Message);
    }

    [Fact]
    public void Complete_document_passes()
    {
        Ensure(Good());
    }

    [Theory]
    [InlineData("number")]
    [InlineData("series")]
    [InlineData("key")]
    public void Missing_number_series_or_key_is_refused(string field)
    {
        var invoice = Good();
        switch (field)
        {
            case "number": invoice.TaxDocumentNumber = " "; break;
            case "series": invoice.TaxDocumentSeries = null; break;
            default: invoice.ChaveNFe = ""; break;
        }

        Assert.Equal(SapPurchaseInvoicePostingRules.MissingTaxDocumentMessage, Refused(invoice));
    }

    [Fact]
    public void Key_of_another_supplier_is_refused_by_the_existing_guard()
    {
        var invoice = Good();
        invoice.ChaveNFe = Key(taxId: "11222333000181");

        Assert.Equal("A chave é de outro emitente: o CNPJ/CPF não é o do fornecedor.", Refused(invoice));
    }

    [Fact]
    public void Producer_cpf_in_the_key_is_accepted()
    {
        var invoice = Good();
        invoice.ChaveNFe = Key(taxId: "12345678909");

        Ensure(invoice, taxId: "123.456.789-09");
    }

    [Fact]
    public void Wrong_check_digit_is_refused_by_the_existing_guard()
    {
        var invoice = Good();
        var key = Key();
        invoice.ChaveNFe = key[..43] + (char)('0' + (key[43] - '0' + 1) % 10);

        Assert.Equal("Chave de acesso inválida: o dígito verificador não confere.", Refused(invoice));
    }

    [Fact]
    public void Key_with_a_different_number_is_refused_by_the_existing_guard()
    {
        var invoice = Good();
        invoice.ChaveNFe = Key(number: "992116");

        Assert.Equal("O número/série da chave não conferem com os do documento.", Refused(invoice));
    }

    [Fact]
    public void Issue_date_today_passes_and_tomorrow_is_refused()
    {
        var invoice = Good();
        invoice.IssueDate = new DateTime(2026, 12, 1, 23, 59, 0);
        Ensure(invoice);

        invoice.IssueDate = new DateTime(2026, 12, 2);
        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.FutureIssueDateMessage, new DateTime(2026, 12, 2)),
            Refused(invoice));
    }

    [Theory]
    [InlineData(null, 100, 1.25, 47)]
    [InlineData(" ", 100, 1.25, 47)]
    [InlineData("P000900", 0, 1.25, 47)]
    [InlineData("P000900", 100, 0, 47)]
    [InlineData("P000900", 100, -1, 47)]
    [InlineData("P000900", 100, 1.25, null)]
    public void Incomplete_line_is_refused_with_its_position(string? item, double quantity, double price, int? usage)
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47), Line(item, (decimal)quantity, (decimal)price, usage));
        var ordered = invoice.Items.ToList();

        var e = Assert.Throws<DefaultException>(() =>
            SapPurchaseInvoicePostingRules.Ensure(invoice, ordered, SupplierTaxId, Kg, Today));

        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, 2), e.Message);
    }

    [Theory]
    [InlineData("freight")]
    [InlineData("insurance")]
    [InlineData("discount")]
    [InlineData("other")]
    public void Any_line_charge_is_refused(string charge)
    {
        var line = Line("P000803", 100m, 1.25m, 47);
        switch (charge)
        {
            case "freight": line.FreightValue = 1m; break;
            case "insurance": line.InsuranceValue = 0.01m; break;
            case "discount": line.DiscountValue = 5m; break;
            default: line.OtherExpensesValue = -1m; break;
        }

        Assert.Equal(SapPurchaseInvoicePostingRules.LineChargesMessage, Refused(Invoice(line)));
    }

    [Fact]
    public void Line_in_ton_for_an_item_stocked_in_kg_is_refused_naming_both_units()
    {
        var invoice = Invoice(Line("P000803", 100m, 1250m, 47, unit: "TON"));

        var message = Refused(invoice);

        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.UnitMismatchMessage, 1, "P000803", "TON", "KG"), message);
        Assert.Contains("TON", message);
        Assert.Contains("(KG)", message);
    }

    [Fact]
    public void Typed_kg_with_spaces_and_lower_case_passes()
    {
        Ensure(Invoice(Line("P000803", 100m, 1.25m, 47, unit: "kg ")));
    }

    [Fact]
    public void Item_missing_from_sap_is_refused()
    {
        var invoice = Invoice(Line("P000803", 100m, 1.25m, 47), Line("P999999", 1m, 1m, 47));

        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.UnknownItemMessage, 2, "P999999"), Refused(invoice));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void Item_without_inventory_unit_in_sap_is_refused(string? sapUom)
    {
        var invoice = Good();

        var message = Refused(invoice, Uoms(("P000803", sapUom)));

        Assert.StartsWith("Linha 1 (P000803): a unidade KG é diferente da unidade de estoque do item no SAP", message);
    }

    [Fact]
    public void Line_without_unit_is_refused()
    {
        var message = Refused(Invoice(Line("P000803", 100m, 1.25m, 47, unit: null)));

        Assert.StartsWith("Linha 1 (P000803): a unidade", message);
        Assert.Contains("(KG)", message);
    }

    [Fact]
    public void Checks_run_in_order_note_date_lines_charges_unit()
    {
        var line = Line(null, 0m, 0m, null, unit: "TON");
        line.FreightValue = 1m;
        var invoice = Invoice(line);
        invoice.IssueDate = new DateTime(2026, 12, 5);
        invoice.ChaveNFe = null;

        Assert.Equal(SapPurchaseInvoicePostingRules.MissingTaxDocumentMessage, Refused(invoice));

        invoice.ChaveNFe = Key();
        Assert.StartsWith("A data de emissão", Refused(invoice));

        invoice.IssueDate = new DateTime(2026, 11, 28);
        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, 1), Refused(invoice));

        line.ItemCode = "P000803";
        line.Quantity = 1m;
        line.UnitPrice = 1m;
        line.UsageCode = 47;
        Assert.Equal(SapPurchaseInvoicePostingRules.LineChargesMessage, Refused(invoice));

        line.FreightValue = 0m;
        Assert.StartsWith("Linha 1 (P000803): a unidade TON", Refused(invoice));
    }

    [Fact]
    public void Blank_unit_reads_as_not_registered_in_the_message()
    {
        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.UnitMismatchMessage, 1, "P000803", "não cadastrada", "KG"),
            Refused(Invoice(Line("P000803", 100m, 1.25m, 47, unit: " "))));
        Assert.Equal(string.Format(SapPurchaseInvoicePostingRules.UnitMismatchMessage, 1, "P000803", "KG", "não cadastrada"),
            Refused(Good(), Uoms(("P000803", null))));
    }
}
