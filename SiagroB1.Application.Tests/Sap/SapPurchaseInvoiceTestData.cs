using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Dados da sondagem no SAP de teste (spec §4.1) para os testes do lançamento da nota de entrada de terceiro: fornecedor
/// F022920, nota 992115 série "007", filial 3, depósito 02, utilização 47.
/// </summary>
internal static class SapPurchaseInvoiceTestData
{
    public const string SupplierTaxId = "07.526.557/0001-00";
    public const string Number = "992115";
    public const string Series = "007";

    /// <summary>Chave de NF-e (modelo 55) coerente com fornecedor, série e número; DV calculado pela guarda.</summary>
    public static string Key(string taxId = SupplierTaxId, string series = Series, string number = Number, string model = "55")
    {
        var digits = string.Concat(taxId.Where(char.IsAsciiDigit)).PadLeft(14, '0');
        var first43 = "41" + "2611" + digits + model + series.PadLeft(3, '0') + number.PadLeft(9, '0') + "1" + "12345678";
        return first43 + SupplierNfeKeyGuard.CheckDigit(first43);
    }

    public static PurchaseInvoiceItem Line(string? item, decimal quantity, decimal price, int? usage, string? unit = "KG") => new()
    {
        Key = Guid.NewGuid(), ItemCode = item, Quantity = quantity, UnitPrice = price, UsageCode = usage,
        UnitOfMeasureCode = unit,
    };

    public static PurchaseInvoice Invoice(params PurchaseInvoiceItem[] lines)
    {
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), CardCode = "F022920", InvoiceNumber = "DE000123", IssuerType = DocumentIssuerType.ThirdParty,
            InvoiceType = PurchaseInvoiceType.Normal, TaxDocumentKind = TaxDocumentKind.Nfe, TaxDocumentNumber = Number,
            TaxDocumentSeries = Series, ChaveNFe = Key(), IssueDate = new DateTime(2026, 11, 28),
            PostingDate = new DateTime(2026, 11, 30), FreightTerms = FreightTerms.Fob, NetWeight = 100m, GrossWeight = 100m,
            BranchCode = "3",
        };
        foreach (var line in lines) invoice.Items.Add(line);
        return invoice;
    }

    public static Branch Branch() => new() { Code = "3", BranchName = "Filial", SapWarehouseCode = "02" };
}
