using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>Nota que o CLIENTE emitiu para a devolução: número, série, chave de acesso e data de emissão.</summary>
public sealed record InformTaxDocumentRequest(
    Guid SalesInvoiceKey, string Number, string Series, string AccessKey, DateTime IssueDate);

/// <summary>
/// Registro, no ERP, da nota que o cliente emitiu para a devolução (GAC-1226 §6.4). Chamado ANTES de gravar os campos
/// no Siagro: se lançar, nada é gravado. Em STANDALONE o registrado é <see cref="NullSalesReturnErpTaxDocument"/>.
/// </summary>
public interface ISalesReturnErpTaxDocument
{
    Task RegisterAsync(SalesInvoice returnInvoice, InformTaxDocumentRequest request, string userName);

    /// <summary>Falso quando o ERP já tem a nota (SAPB1): ela só sai cancelando-a lá.</summary>
    bool AllowsRemoval { get; }
}

/// <summary>STANDALONE: não há ERP onde registrar a nota.</summary>
public sealed class NullSalesReturnErpTaxDocument : ISalesReturnErpTaxDocument
{
    public Task RegisterAsync(SalesInvoice returnInvoice, InformTaxDocumentRequest request, string userName) =>
        Task.CompletedTask;

    public bool AllowsRemoval => true;
}
