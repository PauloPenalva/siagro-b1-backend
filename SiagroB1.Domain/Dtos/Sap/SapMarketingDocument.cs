namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Tipo de documento de marketing do SAP que o SiagroB1 emite pela Service Layer (GAC-1226).</summary>
public enum SapMarketingDocument
{
    /// <summary>Nota fiscal de saída (A/R invoice, OINV).</summary>
    Invoice,

    /// <summary>Nota de crédito (A/R credit memo, ORIN): a nota da devolução de venda.</summary>
    CreditMemo,

    /// <summary>Nota de entrada de terceiro (A/P invoice, OPCH): a nota do fornecedor lançada no SAP (GAC-1226 fatia 3).</summary>
    PurchaseInvoice,
}

/// <summary>Mapeamentos de <see cref="SapMarketingDocument"/> num lugar só.</summary>
public static class SapMarketingDocumentInfo
{
    /// <summary>Entidade da Service Layer.</summary>
    public static string EntitySet(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => "Invoices",
        SapMarketingDocument.CreditMemo => "CreditNotes",
        SapMarketingDocument.PurchaseInvoice => "PurchaseInvoices",
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary><c>DocObjectCode</c> do esboço.</summary>
    public static string DocObjectCode(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => "oInvoices",
        SapMarketingDocument.CreditMemo => "oCreditNotes",
        SapMarketingDocument.PurchaseInvoice => "oPurchaseInvoices",
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary>
    /// Tipo do documento no TaxPlus (e no <c>BaseType</c> do SAP): 13 nota de saída, 14 nota de crédito, 18 nota de entrada.
    /// Só a nota de entrada PRÓPRIA (contra-nota do produtor, GAC-1226 fatia 4) passa pelo TaxPlus; a de terceiro não
    /// (a NF-e é do fornecedor) e quem a trata não pergunta o tipo.
    /// </summary>
    public static int TaxPlusDocType(SapMarketingDocument document) => document switch
    {
        SapMarketingDocument.Invoice => 13,
        SapMarketingDocument.CreditMemo => 14,
        SapMarketingDocument.PurchaseInvoice => 18,
        _ => throw new ArgumentOutOfRangeException(nameof(document)),
    };

    /// <summary>Tipo a partir do <c>DocObjectCode</c>; código desconhecido é erro de programação.</summary>
    public static SapMarketingDocument FromDocObjectCode(string docObjectCode) => docObjectCode switch
    {
        "oInvoices" => SapMarketingDocument.Invoice,
        "oCreditNotes" => SapMarketingDocument.CreditMemo,
        "oPurchaseInvoices" => SapMarketingDocument.PurchaseInvoice,
        _ => throw new ArgumentException($"DocObjectCode sem suporte: {docObjectCode}.", nameof(docObjectCode)),
    };
}
