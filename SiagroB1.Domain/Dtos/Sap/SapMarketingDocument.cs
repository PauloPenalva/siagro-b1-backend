namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Tipo de documento de marketing do SAP que o SiagroB1 emite pela Service Layer (GAC-1226).</summary>
public enum SapMarketingDocument
{
    /// <summary>Nota fiscal de saída (A/R invoice, OINV).</summary>
    Invoice,

    /// <summary>Nota de crédito (A/R credit memo, ORIN): a nota da devolução de venda.</summary>
    CreditMemo,
}

/// <summary>Mapeamentos de <see cref="SapMarketingDocument"/> num lugar só.</summary>
public static class SapMarketingDocumentInfo
{
    /// <summary>Entidade da Service Layer.</summary>
    public static string EntitySet(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => "Invoices",
        SapMarketingDocument.CreditMemo => "CreditNotes",
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary><c>DocObjectCode</c> do esboço.</summary>
    public static string DocObjectCode(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => "oInvoices",
        SapMarketingDocument.CreditMemo => "oCreditNotes",
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary>Tipo do documento no TaxPlus (e no <c>BaseType</c> do SAP): 13 nota de saída, 14 nota de crédito.</summary>
    public static int TaxPlusDocType(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => 13,
        SapMarketingDocument.CreditMemo => 14,
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary>Tipo a partir do <c>DocObjectCode</c>; código desconhecido é erro de programação.</summary>
    public static SapMarketingDocument FromDocObjectCode(string docObjectCode) => docObjectCode switch
    {
        "oInvoices" => SapMarketingDocument.Invoice,
        "oCreditNotes" => SapMarketingDocument.CreditMemo,
        _ => throw new ArgumentException($"DocObjectCode sem suporte: {docObjectCode}.", nameof(docObjectCode)),
    };
}
