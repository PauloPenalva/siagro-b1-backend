using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// XML autorizado e DANFE da nota de saída lidos da API do TaxPlus (SAPB1), só para NF-e autorizada. O lote é
/// resolvido pela nota do SAP (<c>SapDocEntry</c>); a mensagem de <see cref="TaxPlusApiException"/> já é própria
/// para o usuário. Devolução de nota própria autorizada: o lote da nota de crédito (tipo 14); devolução com a nota do
/// cliente: recusa, sem perguntar ao TaxPlus.
/// </summary>
public class SapSalesInvoiceFiscalFilesService(AppDbContext app, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator)
{
    public const string OnlyAuthorizedMessage = "XML e DANFE só estão disponíveis para NF-e autorizada.";
    public const string NotFoundInTaxPlusMessage = "A nota não foi localizada no TaxPlus.";

    /// <summary>Devolução com a nota do cliente (GAC-1226 §7.5): não há NF-e nossa no TaxPlus.</summary>
    public const string CustomerNoteMessage = "XML e DANFE não estão disponíveis para nota emitida pelo cliente.";

    /// <summary>XML (nfeProc) com o nome <c>&lt;chave&gt;-procNFe.xml</c>.</summary>
    public async Task<(byte[] Bytes, string FileName)> GetXmlAsync(Guid invoiceKey, CancellationToken ct = default)
    {
        var (batchId, accessKey) = await ResolveBatchAsync(invoiceKey, ct);
        return await CallAsync(() => api.GetXmlAsync(batchId, ct), $"{accessKey}-procNFe.xml");
    }

    /// <summary>DANFE em PDF com o nome <c>&lt;chave&gt;.pdf</c>.</summary>
    public async Task<(byte[] Bytes, string FileName)> GetDanfeAsync(Guid invoiceKey, CancellationToken ct = default)
    {
        var (batchId, accessKey) = await ResolveBatchAsync(invoiceKey, ct);
        return await CallAsync(() => api.GetPdfAsync(batchId, ct), $"{accessKey}.pdf");
    }

    private static async Task<(byte[] Bytes, string FileName)> CallAsync(Func<Task<byte[]>> download, string fileName)
    {
        try
        {
            return (await download(), fileName);
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }
    }

    private async Task<(string BatchId, string AccessKey)> ResolveBatchAsync(Guid invoiceKey, CancellationToken ct)
    {
        var invoice = await app.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey, ct)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");
        if (invoice.SapDocEntry is not int docEntry)
            throw new DefaultException("O documento de saída não está vinculado a uma nota do SAP.");
        if (invoice.IsNfeReturn && invoice.TaxDocumentIssuedByThirdParty)
            throw new DefaultException(CustomerNoteMessage);
        if (invoice.NfeStatus != NfeStatus.Authorized || string.IsNullOrWhiteSpace(invoice.ChaveNFe))
            throw new DefaultException(OnlyAuthorizedMessage);

        try
        {
            // Devolução marcada: a nota de crédito (lote tipo 14, dados do ORIN); senão, a nota de saída.
            var resolved = await locator.LocateAsync(docEntry, invoice.BranchCode, invoice.ChaveNFe,
                               SapDocumentRequestLog.DocumentKindOf(invoice), ct)
                           ?? throw new DefaultException(NotFoundInTaxPlusMessage);
            return (resolved.BatchId, invoice.ChaveNFe.Trim());
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }
    }
}
