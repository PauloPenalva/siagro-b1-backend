namespace SiagroB1.Domain.Enums;

/// <summary>Tipo do documento de origem de uma escrita no SAP (GAC-1226 parte B).</summary>
public enum SapRequestDocumentType
{
    SalesInvoice = 0,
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

    /// <summary>Cancelamento da nota no SAP (<c>Invoices(DocEntry)/Cancel</c>).</summary>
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
