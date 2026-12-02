using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 3: qual Documento de Entrada é acompanhado no SAP (terceiro, Normal, NF-e) e quando a filial está
/// ligada (SAPB1, empresa padrão, emite NF-e, depósito do SAP — sem exigir a sequência de NF, que é da emissão própria).
/// </summary>
public class PurchaseInvoiceSapTrackingTests
{
    private static PurchaseInvoice Invoice(
        DocumentIssuerType issuer = DocumentIssuerType.ThirdParty, PurchaseInvoiceType type = PurchaseInvoiceType.Normal,
        TaxDocumentKind kind = TaxDocumentKind.Nfe) =>
        new() { CardCode = "F-SP", IssuerType = issuer, InvoiceType = type, TaxDocumentKind = kind };

    [Fact]
    public void Third_party_normal_nfe_is_tracked() => Assert.True(PurchaseInvoiceSapTracking.IsTrackedKind(Invoice()));

    [Theory]
    [InlineData(DocumentIssuerType.Own, PurchaseInvoiceType.Normal, TaxDocumentKind.Nfe)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Return, TaxDocumentKind.Nfe)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.ValueComplement, TaxDocumentKind.Nfe)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.IcmsComplement, TaxDocumentKind.Nfe)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Normal, TaxDocumentKind.Cte)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Normal, TaxDocumentKind.Nfse)]
    [InlineData(DocumentIssuerType.ThirdParty, PurchaseInvoiceType.Normal, TaxDocumentKind.Other)]
    public void Other_kinds_are_not_tracked(DocumentIssuerType issuer, PurchaseInvoiceType type, TaxDocumentKind kind) =>
        Assert.False(PurchaseInvoiceSapTracking.IsTrackedKind(Invoice(issuer, type, kind)));

    [Fact]
    public void SetPending_cuts_the_reason_and_keeps_the_first_detection()
    {
        var invoice = Invoice();
        var first = new DateTime(2026, 12, 1, 8, 0, 0);

        PurchaseInvoiceSapTracking.SetPending(invoice, "primeiro", first);
        PurchaseInvoiceSapTracking.SetPending(invoice, new string('a', 600), first.AddHours(1));

        Assert.Equal(PurchaseInvoiceSapTracking.PendingReasonMaxLength, invoice.SapPendingReason!.Length);
        Assert.Equal(500, PurchaseInvoiceSapTracking.PendingReasonMaxLength);
        Assert.Equal(first, invoice.SapPendingAt);
    }

    [Fact]
    public void ClearPending_clears_reason_and_time()
    {
        var invoice = Invoice();
        PurchaseInvoiceSapTracking.SetPending(invoice, "aviso", DateTime.Now);

        PurchaseInvoiceSapTracking.ClearPending(invoice);

        Assert.Null(invoice.SapPendingReason);
        Assert.Null(invoice.SapPendingAt);
    }

    private static async Task<UnitOfWork> DbWithBranch(bool issues = true, int? sequence = null, string? warehouse = "02")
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

    private static NfeIssuanceGate Gate(UnitOfWork db, string erp = "SAPB1", string companyCode = "0001") =>
        new(db, TaxTestServices.Config(erp), new FakeCompanyContext(companyCode), new FakeCompanyCatalog { DefaultCompanyCode = "0001" });

    [Fact]
    public async Task Third_party_entry_is_active_without_the_nf_sequence() =>
        Assert.True(await Gate(await DbWithBranch()).IsThirdPartyEntryActiveAsync("01"));

    [Fact]
    public async Task Third_party_entry_is_active_with_the_nf_sequence_too() =>
        Assert.True(await Gate(await DbWithBranch(sequence: 44)).IsThirdPartyEntryActiveAsync("01"));

    [Fact]
    public async Task Third_party_entry_is_inactive_in_standalone() =>
        Assert.False(await Gate(await DbWithBranch(), "STANDALONE").IsThirdPartyEntryActiveAsync("01"));

    [Fact]
    public async Task Third_party_entry_is_inactive_for_a_company_other_than_the_default() =>
        Assert.False(await Gate(await DbWithBranch(), companyCode: "0002").IsThirdPartyEntryActiveAsync("01"));

    [Fact]
    public async Task Third_party_entry_is_inactive_when_the_branch_does_not_issue_nfe() =>
        Assert.False(await Gate(await DbWithBranch(issues: false)).IsThirdPartyEntryActiveAsync("01"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Third_party_entry_is_inactive_without_the_sap_warehouse(string? warehouse) =>
        Assert.False(await Gate(await DbWithBranch(warehouse: warehouse)).IsThirdPartyEntryActiveAsync("01"));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Third_party_entry_is_inactive_without_a_branch(string? branch) =>
        Assert.False(await Gate(await DbWithBranch()).IsThirdPartyEntryActiveAsync(branch));

    /// <summary>A consulta da filial roda em SQL Server: o provedor real monta o SQL sem abrir conexão.</summary>
    [Fact]
    public void Third_party_entry_branch_query_translates_to_sql_server()
    {
        using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var sql = NfeIssuanceGate.ThirdPartyEntryBranches(ctx.Branchs.AsNoTracking(), "01").ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

        Assert.Contains("[IssuesNfe]", where);
        Assert.Contains("[SapWarehouseCode]", where);
        Assert.DoesNotContain("[SapNfSequenceCode]", where);
    }
}
