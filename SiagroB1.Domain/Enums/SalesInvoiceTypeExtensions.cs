namespace SiagroB1.Domain.Enums;

public static class SalesInvoiceTypeExtensions
{
    /// <summary>Documento só fiscal (GAC-1226): complemento de valor ou devolução fiscal. Sem movimento físico.</summary>
    public static bool IsFiscalOnly(this SalesInvoiceType type) =>
        type is SalesInvoiceType.Complement or SalesInvoiceType.FiscalReturn;

    /// <summary>Documento de devolução: a devolução física (recusa) ou a fiscal.</summary>
    public static bool IsReturnDocument(this SalesInvoiceType type) =>
        type is SalesInvoiceType.Return or SalesInvoiceType.FiscalReturn;
}
