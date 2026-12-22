using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Taxes;

/// <summary>
/// O portão de emissão de NF-e (GAC-1226 Parte B): STANDALONE segue a chave da filial; SAPB1 exige
/// também sequência, depósito, empresa padrão e, por documento, carga + Normal + NF-e.
/// </summary>
public class NfeIssuanceGateTests
{
    private static async Task<UnitOfWork> DbWithBranch(bool issues, int? sequence = null, string? warehouse = null)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = issues,
            SapNfSequenceCode = sequence, SapWarehouseCode = warehouse,
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static NfeIssuanceGate Gate(UnitOfWork db, string erp, string companyCode = "0001") =>
        new(db, TaxTestServices.Config(erp), new FakeCompanyContext(companyCode), new FakeCompanyCatalog { DefaultCompanyCode = "0001" });

    [Fact]
    public async Task Standalone_branch_that_issues_is_active() =>
        Assert.True(await Gate(await DbWithBranch(true), "STANDALONE").IsActiveAsync("01"));

    [Theory]
    [InlineData(true, 44, "02", true)]
    [InlineData(true, null, "02", false)]
    [InlineData(true, 44, null, false)]
    [InlineData(false, 44, "02", false)]
    public async Task Sapb1_branch_needs_switch_sequence_and_warehouse(bool issues, int? sequence, string? warehouse, bool expected) =>
        Assert.Equal(expected, await Gate(await DbWithBranch(issues, sequence, warehouse), "SAPB1").IsActiveAsync("01"));

    [Fact]
    public async Task Sapb1_company_other_than_the_default_is_inactive() =>
        Assert.False(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1", "0002").IsActiveAsync("01"));

    [Fact]
    public async Task Sapb1_loose_document_is_out_of_scope() =>
        Assert.False(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", null, SalesInvoiceType.Normal, TaxDocumentKind.Nfe, false));

    [Fact]
    public async Task Sapb1_other_kind_document_is_out_of_scope() =>
        Assert.False(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", Guid.NewGuid(), SalesInvoiceType.Normal, TaxDocumentKind.Other, false));

    [Fact]
    public async Task Sapb1_load_nfe_document_is_in_scope() =>
        Assert.True(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", Guid.NewGuid(), SalesInvoiceType.Normal, TaxDocumentKind.Nfe, false));

    /// <summary>GAC-1226 fatia 2: a devolução marcada para nota (origem emitida pelo Siagro no SAP) entra no fluxo.</summary>
    [Fact]
    public async Task Sapb1_marked_return_of_a_load_is_in_scope() =>
        Assert.True(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", Guid.NewGuid(), SalesInvoiceType.Return, TaxDocumentKind.Nfe, true));

    [Fact]
    public async Task Sapb1_unmarked_return_is_out_of_scope() =>
        Assert.False(await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", Guid.NewGuid(), SalesInvoiceType.Return, TaxDocumentKind.Nfe, false));

    [Fact]
    public async Task Sapb1_marked_return_on_an_inactive_branch_is_out_of_scope() =>
        Assert.False(await Gate(await DbWithBranch(true, null, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", Guid.NewGuid(), SalesInvoiceType.Return, TaxDocumentKind.Nfe, true));

    /// <summary>GAC-1226 parte A: documento só fiscal entra com ou sem carga; o resto da condição segue valendo.</summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement, TaxDocumentKind.Nfe, false, true, true)]
    [InlineData(SalesInvoiceType.Complement, TaxDocumentKind.Nfe, false, false, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, TaxDocumentKind.Nfe, true, true, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, TaxDocumentKind.Nfe, true, false, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, TaxDocumentKind.Nfe, false, true, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, TaxDocumentKind.Nfe, false, false, false)]
    [InlineData(SalesInvoiceType.Complement, TaxDocumentKind.Other, false, false, false)]
    [InlineData(SalesInvoiceType.Complement, TaxDocumentKind.Nfe, true, false, false)]
    [InlineData(SalesInvoiceType.Normal, TaxDocumentKind.Nfe, false, false, false)]
    public async Task Sapb1_fiscal_only_documents_do_not_need_a_load(
        SalesInvoiceType type, TaxDocumentKind kind, bool isNfeReturn, bool withLoad, bool expected) =>
        Assert.Equal(expected, await Gate(await DbWithBranch(true, 44, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", withLoad ? Guid.NewGuid() : null, type, kind, isNfeReturn));

    [Fact]
    public async Task Sapb1_fiscal_only_document_on_an_inactive_branch_is_out_of_scope() =>
        Assert.False(await Gate(await DbWithBranch(true, null, "02"), "SAPB1")
            .IsActiveForDocumentAsync("01", null, SalesInvoiceType.Complement, TaxDocumentKind.Nfe, false));

    [Fact]
    public async Task Standalone_fiscal_only_scope_equals_the_branch_rule() =>
        Assert.True(await Gate(await DbWithBranch(true), "STANDALONE")
            .IsActiveForDocumentAsync("01", null, SalesInvoiceType.Complement, TaxDocumentKind.Nfe, false));

    [Fact]
    public async Task Standalone_document_scope_equals_the_branch_rule() =>
        Assert.True(await Gate(await DbWithBranch(true), "STANDALONE")
            .IsActiveForDocumentAsync("01", null, SalesInvoiceType.Normal, TaxDocumentKind.Nfe, false));
}
