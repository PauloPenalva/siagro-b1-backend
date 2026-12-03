using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Parte comum do XML autorizado e do DANFE lidos da API do TaxPlus: resolve o lote do documento do SAP
/// (<paramref name="locator"/>, no tipo de documento pedido) e baixa o arquivo. A decisão de "pode baixar" (só NF-e
/// autorizada, documento vinculado ao SAP) fica com cada serviço; a mensagem de <see cref="TaxPlusApiException"/> já é
/// própria para o usuário e sai como <see cref="DefaultException"/>.
/// </summary>
internal sealed class SapFiscalFilesCore(ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator)
{
    public const string NotFoundInTaxPlusMessage = "A nota não foi localizada no TaxPlus.";

    /// <summary>XML (nfeProc) com o nome <c>&lt;chave&gt;-procNFe.xml</c>.</summary>
    public Task<(byte[] Bytes, string FileName)> XmlAsync(int docEntry, string? branchCode, string accessKey,
        SapMarketingDocument kind, CancellationToken ct) =>
        DownloadAsync(docEntry, branchCode, accessKey, kind, api.GetXmlAsync, "-procNFe.xml", ct);

    /// <summary>DANFE em PDF com o nome <c>&lt;chave&gt;.pdf</c>.</summary>
    public Task<(byte[] Bytes, string FileName)> DanfeAsync(int docEntry, string? branchCode, string accessKey,
        SapMarketingDocument kind, CancellationToken ct) =>
        DownloadAsync(docEntry, branchCode, accessKey, kind, api.GetPdfAsync, ".pdf", ct);

    private async Task<(byte[] Bytes, string FileName)> DownloadAsync(int docEntry, string? branchCode, string accessKey,
        SapMarketingDocument kind, Func<string, CancellationToken, Task<byte[]>> download, string suffix, CancellationToken ct)
    {
        try
        {
            var resolved = await locator.LocateAsync(docEntry, branchCode, accessKey, kind, ct)
                           ?? throw new DefaultException(NotFoundInTaxPlusMessage);
            return (await download(resolved.BatchId, ct), accessKey.Trim() + suffix);
        }
        catch (TaxPlusApiException ex)
        {
            throw new DefaultException(ex.Message);
        }
    }
}
