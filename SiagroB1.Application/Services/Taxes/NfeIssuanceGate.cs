using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;

namespace SiagroB1.Application.Services.Taxes;

/// <summary>
/// Responde "esta filial/documento emite NF-e pelo fluxo do Siagro?", valendo nos dois modos. É uma
/// pergunta diferente da do <see cref="TaxCalculationGate"/> ("o Siagro calcula os tributos?"), que
/// continua só STANDALONE. Em SAPB1 a emissão exige também a sequência de NF e o depósito do SAP na
/// filial, e só vale para a empresa padrão do deploy (a conexão com o SAP é por deploy, não por empresa). Por
/// documento, em SAPB1: documento de carga, NF-e, Normal — ou a devolução marcada para nota.
/// </summary>
public class NfeIssuanceGate(IUnitOfWork db, IConfiguration configuration, ICompanyContext company, ICompanyCatalog catalog)
{
    public bool IsSapB1 => ErpMode.IsSapB1(configuration);

    public async Task<bool> IsActiveAsync(string? branchCode)
    {
        if (string.IsNullOrWhiteSpace(branchCode))
            return false;

        if (IsSapB1 && !string.Equals(company.CompanyCode, catalog.DefaultCompanyCode, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IsSapB1 && !ErpMode.IsStandalone(configuration))
            return false;

        var query = db.Context.Branchs.AsNoTracking().Where(b => b.Code == branchCode && b.IssuesNfe);

        if (IsSapB1)
            query = query.Where(b => b.SapNfSequenceCode != null && b.SapWarehouseCode != null && b.SapWarehouseCode != "");

        return await query.AnyAsync();
    }

    public async Task<bool> IsActiveForDocumentAsync(
        string? branchCode, Guid? shipmentLoadKey, SalesInvoiceType type, TaxDocumentKind kind, bool isNfeReturn)
    {
        if (!await IsActiveAsync(branchCode))
            return false;

        if (!IsSapB1)
            return true;

        // A devolução marcada para nota (GAC-1226 fatia 2) também entra: a marca só nasce quando a origem foi emitida
        // pelo Siagro no SAP, e quem confere isso na criação é o RefusalTaxDocumentRule. A devolução sem marca, não.
        return shipmentLoadKey != null && kind == TaxDocumentKind.Nfe &&
               (isNfeReturn ? type == SalesInvoiceType.Return : type == SalesInvoiceType.Normal);
    }

    public Task<bool> IsActiveForDocumentAsync(SalesInvoice invoice) =>
        IsActiveForDocumentAsync(invoice.BranchCode, invoice.ShipmentLoadKey, invoice.InvoiceType,
            invoice.TaxDocumentKind, invoice.IsNfeReturn);
}
