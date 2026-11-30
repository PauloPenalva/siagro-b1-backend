using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// XML autorizado e DANFE da nota de saída lidos da API do TaxPlus (SAPB1), só para NF-e autorizada. O lote é
/// resolvido pela nota do SAP (<c>SapDocEntry</c>); a mensagem de <see cref="TaxPlusApiException"/> já é própria
/// para o usuário.
/// </summary>
public class SapSalesInvoiceFiscalFilesService(AppDbContext app, ITaxPlusApiClient api, TaxPlusBatchResolver resolver,
    TaxPlusInvoiceProbeBuilder probes)
{
    public const string OnlyAuthorizedMessage = "XML e DANFE só estão disponíveis para NF-e autorizada.";
    public const string NotFoundInTaxPlusMessage = "A nota não foi localizada no TaxPlus.";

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
        if (invoice.NfeStatus != NfeStatus.Authorized || string.IsNullOrWhiteSpace(invoice.ChaveNFe))
            throw new DefaultException(OnlyAuthorizedMessage);

        // OINV.BPLId é o Branch.Code em texto.
        int? branchId = int.TryParse(invoice.BranchCode?.Trim(), out var branch) ? branch : null;
        try
        {
            var probe = (await probes.BuildAsync([new SapInvoiceRef(docEntry, branchId)], ct))[docEntry]
                with { AccessKey = invoice.ChaveNFe };
            var resolved = await resolver.ResolveAsync(api, probe, ct)
                           ?? throw new DefaultException(NotFoundInTaxPlusMessage);
            return (resolved.BatchId, invoice.ChaveNFe.Trim());
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }
    }
}
