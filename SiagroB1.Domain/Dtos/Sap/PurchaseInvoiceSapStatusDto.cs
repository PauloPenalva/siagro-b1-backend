namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>
/// Situação do Documento de Entrada depois do "Atualizar situação" (GAC-1226 fatia 3): a situação do documento, a nota de
/// entrada do SAP que ele aponta e o aviso exibido nele.
/// </summary>
/// <param name="InvoiceStatus">Nome da situação (<c>Pending</c>, <c>Confirmed</c>...).</param>
public sealed record PurchaseInvoiceSapStatusDto(string InvoiceStatus, int? SapDocEntry, int? SapDocNum, string? SapPendingReason);
