using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// XML autorizado e DANFE da contra-nota do produtor (GAC-1226 fatia 4) e da devolução de compra (fatia 5) emitidas pelo
/// SAP, lidos da API do TaxPlus no lote tipo 18 (nota de entrada, OPCH) ou 19 (nota de crédito, ORPC). Só esses documentos
/// com <c>SapDocEntry</c> e chave; autorizados ou já cancelados
/// (a tela continua oferecendo os arquivos). O documento sem <c>SapDocEntry</c> segue o fluxo STANDALONE, decidido pelo
/// controller.
/// </summary>
public class SapPurchaseInvoiceFiscalFilesService(AppDbContext app, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator)
{
    private readonly SapFiscalFilesCore _core = new(api, locator);

    /// <summary>Contra-nota ou devolução com nota no SAP: os arquivos vêm do TaxPlus; qualquer outra segue o fluxo STANDALONE.</summary>
    public Task<bool> AppliesToAsync(Guid invoiceKey, CancellationToken ct = default) =>
        AppliesToQuery(app.PurchaseInvoices, invoiceKey).AnyAsync(ct);

    /// <summary>
    /// O filtro de <see cref="AppliesToAsync"/>: as regras de <see cref="PurchaseInvoiceSapTracking.IsCounterNoteKind"/> e
    /// <see cref="PurchaseInvoiceSapTracking.IsPurchaseReturnKind"/> com <c>SapDocEntry</c>. Estática para o teste de tradução.
    /// </summary>
    internal static IQueryable<PurchaseInvoice> AppliesToQuery(IQueryable<PurchaseInvoice> invoices, Guid invoiceKey) =>
        invoices.AsNoTracking().Where(i => i.Key == invoiceKey && i.SapDocEntry != null
            && i.IssuerType == DocumentIssuerType.Own && i.TaxDocumentKind == TaxDocumentKind.Nfe
            && ((i.InvoiceType == PurchaseInvoiceType.Normal && i.ProducerInvoiceKey != null)
                || (i.InvoiceType == PurchaseInvoiceType.Return && i.IsNfeReturn)));

    /// <summary>XML (nfeProc) com o nome <c>&lt;chave&gt;-procNFe.xml</c>.</summary>
    public async Task<(byte[] Bytes, string FileName)> GetXmlAsync(Guid invoiceKey, CancellationToken ct = default)
    {
        var (docEntry, invoice) = await ResolveAsync(invoiceKey, ct);
        return await _core.XmlAsync(docEntry, invoice.BranchCode, invoice.ChaveNFe!, KindOf(invoice), ct);
    }

    /// <summary>DANFE em PDF com o nome <c>&lt;chave&gt;.pdf</c>.</summary>
    public async Task<(byte[] Bytes, string FileName)> GetDanfeAsync(Guid invoiceKey, CancellationToken ct = default)
    {
        var (docEntry, invoice) = await ResolveAsync(invoiceKey, ct);
        return await _core.DanfeAsync(docEntry, invoice.BranchCode, invoice.ChaveNFe!, KindOf(invoice), ct);
    }

    private async Task<(int DocEntry, PurchaseInvoice Invoice)> ResolveAsync(Guid invoiceKey, CancellationToken ct)
    {
        var invoice = await app.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey, ct)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");
        if (!(PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice) || PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice))
            || invoice.SapDocEntry is not int docEntry
            || invoice.NfeStatus is not (NfeStatus.Authorized or NfeStatus.Cancelled)
            || string.IsNullOrWhiteSpace(invoice.ChaveNFe))
            throw new DefaultException(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage);
        return (docEntry, invoice);
    }

    /// <summary>Lote 19 (ORPC) para a devolução; 18 (OPCH) para a contra-nota.</summary>
    private static SapMarketingDocument KindOf(PurchaseInvoice invoice) => PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice)
        ? SapMarketingDocument.PurchaseCreditNote
        : SapMarketingDocument.PurchaseInvoice;
}
