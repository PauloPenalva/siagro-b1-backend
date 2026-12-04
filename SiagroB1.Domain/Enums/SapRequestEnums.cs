namespace SiagroB1.Domain.Enums;

/// <summary>
/// Tipo do documento de origem de uma escrita no SAP (GAC-1226 parte B). Diz em que entidade do SAP o documento nasce:
/// nota de saída (<c>Invoices</c>/<c>OINV</c>), nota de crédito (<c>CreditNotes</c>/<c>ORIN</c>) ou nota de entrada de
/// terceiro (<c>PurchaseInvoices</c>/<c>OPCH</c>). A coluna é inteira:
/// valor novo não exige migration.
/// </summary>
public enum SapRequestDocumentType
{
    SalesInvoice = 0,

    /// <summary>Devolução de venda marcada para nota (GAC-1226 fatia 2): o esboço é de nota de crédito.</summary>
    SalesReturn = 1,

    /// <summary>
    /// Documento de entrada de terceiro confirmado em SAPB1 (GAC-1226 fatia 3): o esboço é de nota de entrada (OPCH).
    /// <c>DocumentKey</c> é a chave do <c>PurchaseInvoice</c>, não do <c>SalesInvoice</c>.
    /// </summary>
    PurchaseInvoice = 2,

    /// <summary>
    /// Devolução de compra (GAC-1226 fatia 5): o esboço é de nota de crédito de fornecedor (ORPC). <c>DocumentKey</c> é a
    /// chave do <c>PurchaseInvoice</c> da devolução.
    /// </summary>
    PurchaseReturn = 3,
}

/// <summary>
/// Operação enviada ao SAP pela Service Layer ou, no cancelamento pelo Siagro (GAC-1226), ao add-on fiscal. A coluna é
/// inteira: valor novo não exige migration.
/// </summary>
public enum SapRequestOperation
{
    CreateDraft = 0,
    ConvertDraft = 1,
    DeleteDraft = 2,

    /// <summary>Pedido de cancelamento da NF-e à API do TaxPlus.</summary>
    CancelNfe = 3,

    /// <summary>
    /// Cancelamento da nota no SAP (<c>Invoices(DocEntry)/Cancel</c>, <c>CreditNotes(DocEntry)/Cancel</c> ou
    /// <c>PurchaseInvoices(DocEntry)/Cancel</c>, conforme o <see cref="SapRequestDocumentType"/> do pedido).
    /// </summary>
    CancelInvoice = 4,
}

/// <summary>Situação da requisição: Unknown = a resposta não chegou e o resultado no SAP é incerto.</summary>
public enum SapRequestStatus
{
    Pending = 0,
    Succeeded = 1,
    Failed = 2,
    Unknown = 3,
}
