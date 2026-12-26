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
/// documento, em SAPB1: documento de carga, NF-e, Normal — ou a devolução marcada para nota; o documento só fiscal (complemento e devolução fiscal) não precisa de carga.
/// </summary>
public class NfeIssuanceGate(IUnitOfWork db, IConfiguration configuration, ICompanyContext company, ICompanyCatalog catalog)
{
    public bool IsSapB1 => ErpMode.IsSapB1(configuration);

    /// <summary>A empresa da execução é a padrão do deploy? As conexões com o SAP e com o add-on são uma por deploy.</summary>
    public bool IsDefaultCompany =>
        string.Equals(company.CompanyCode, catalog.DefaultCompanyCode, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> IsActiveAsync(string? branchCode)
    {
        if (string.IsNullOrWhiteSpace(branchCode))
            return false;

        if (IsSapB1 && !IsDefaultCompany)
            return false;

        if (!IsSapB1 && !ErpMode.IsStandalone(configuration))
            return false;

        var query = db.Context.Branchs.AsNoTracking().Where(b => b.Code == branchCode && b.IssuesNfe);

        if (IsSapB1)
            query = query.Where(b => b.SapNfSequenceCode != null && b.SapWarehouseCode != null && b.SapWarehouseCode != "");

        return await query.AnyAsync();
    }

    /// <summary>
    /// GAC-1226 fatia 3: a filial lança no SAP a NF-e de terceiro do Documento de Entrada? Só em SAPB1, na empresa padrão
    /// do deploy, com a filial emitindo NF-e e o depósito do SAP preenchido. A sequência de NF (<c>SapNfSequenceCode</c>)
    /// não é exigida: ela numera a emissão própria, e a nota de terceiro leva o número do fornecedor.
    /// </summary>
    public async Task<bool> IsThirdPartyEntryActiveAsync(string? branchCode)
    {
        if (string.IsNullOrWhiteSpace(branchCode) || !IsSapB1)
            return false;

        if (!IsDefaultCompany)
            return false;

        return await ThirdPartyEntryBranches(db.Context.Branchs.AsNoTracking(), branchCode).AnyAsync();
    }

    /// <summary>Filial ligada para a entrada de terceiro no SAP. Separada para o teste de tradução para SQL Server.</summary>
    internal static IQueryable<Branch> ThirdPartyEntryBranches(IQueryable<Branch> branches, string branchCode) =>
        branches.Where(b => b.Code == branchCode && b.IssuesNfe && b.SapWarehouseCode != null && b.SapWarehouseCode != "");

    public async Task<bool> IsActiveForDocumentAsync(
        string? branchCode, Guid? shipmentLoadKey, SalesInvoiceType type, TaxDocumentKind kind, bool isNfeReturn)
    {
        if (!await IsActiveAsync(branchCode))
            return false;

        if (!IsSapB1)
            return true;

        if (kind != TaxDocumentKind.Nfe)
            return false;

        // A devolução marcada para nota (GAC-1226 fatia 2) também entra: a marca só nasce quando a origem foi emitida
        // pelo Siagro no SAP, e quem confere isso na criação é o RefusalTaxDocumentRule. A devolução sem marca, não.
        // Documento só fiscal (parte A): complemento de valor e devolução fiscal entram com ou sem carga — nascem da NF
        // citada, não de uma carga; a devolução fiscal só com a marca (sem ela não vira nota de crédito).
        return type switch
        {
            SalesInvoiceType.Normal => shipmentLoadKey != null && !isNfeReturn,
            SalesInvoiceType.Return => shipmentLoadKey != null && isNfeReturn,
            SalesInvoiceType.Complement => !isNfeReturn,
            SalesInvoiceType.FiscalReturn => isNfeReturn,
            _ => false,
        };
    }

    public Task<bool> IsActiveForDocumentAsync(SalesInvoice invoice) =>
        IsActiveForDocumentAsync(invoice.BranchCode, invoice.ShipmentLoadKey, invoice.InvoiceType,
            invoice.TaxDocumentKind, invoice.IsNfeReturn);
}
