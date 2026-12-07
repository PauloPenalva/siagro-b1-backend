using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Dados da nota no SAP e CNPJ da filial para confirmar a entidade emissora do TaxPlus (GAC-1226).</summary>
public class TaxPlusInvoiceProbeBuilderTests
{
    private static (TaxPlusInvoiceProbeBuilder Builder, SapErpDbContext Sap, AppDbContext App) Create()
    {
        var sap = SapLookupTestContext.Create();
        var app = new AppDbContext(TestDb.Options($"probe-{Guid.NewGuid()}"));
        return (new TaxPlusInvoiceProbeBuilder(sap, app), sap, app);
    }

    [Fact]
    public async Task Build_reads_card_code_serial_and_branch_tax_id()
    {
        var (builder, sap, app) = Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 310027, CardCode = "C004587", Serial = 198236, BPLId = 7 });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "11735975000265" });
        await app.SaveChangesAsync();

        var result = await builder.BuildAsync([new SapInvoiceRef(310027, 7)]);

        var probe = Assert.Single(result).Value;
        Assert.Equal(new TaxPlusInvoiceProbe(310027, 7, "C004587", "198236", null, "11735975000265"), probe);
    }

    [Fact]
    public async Task Build_leaves_tax_id_empty_without_branch_and_card_data_empty_without_invoice()
    {
        var (builder, sap, _) = Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 1, CardCode = "C1", Serial = null, BPLId = 9 });
        await sap.SaveChangesAsync();

        var result = await builder.BuildAsync([new SapInvoiceRef(1, 9), new SapInvoiceRef(2, null)]);

        Assert.Equal(new TaxPlusInvoiceProbe(1, 9, "C1", null, null, null), result[1]);
        Assert.Equal(new TaxPlusInvoiceProbe(2, null, null, null, null, null), result[2]);
    }

    [Fact]
    public async Task Build_with_no_invoices_returns_empty()
    {
        var (builder, _, _) = Create();

        Assert.Empty(await builder.BuildAsync([]));
    }

    /// <summary>GAC-1226 fatia 2: a nota de crédito tem DocEntry próprio; os dados vêm do ORIN, nunca do OINV.</summary>
    [Fact]
    public async Task Build_for_a_credit_memo_reads_orin_and_never_the_oinv_with_the_same_doc_entry()
    {
        var (builder, sap, app) = Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 18785, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        sap.SapCreditMemos.Add(new SapCreditMemo { DocEntry = 18785, CardCode = "C004587", Serial = 198240, BPLId = 7 });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "11735975000265" });
        await app.SaveChangesAsync();

        var result = await builder.BuildAsync([new SapInvoiceRef(18785, 7)], SapMarketingDocument.CreditMemo);

        Assert.Equal(new TaxPlusInvoiceProbe(18785, 7, "C004587", "198240", null, "11735975000265",
            SapMarketingDocument.CreditMemo), Assert.Single(result).Value);
    }

    /// <summary>GAC-1226 fatia 4: a nota de entrada lê o OPCH, nunca o OINV com o mesmo DocEntry.</summary>
    [Fact]
    public async Task Build_for_a_purchase_invoice_reads_opch_and_never_the_oinv_with_the_same_doc_entry()
    {
        var (builder, sap, app) = Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 139138, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 139138, CardCode = "F000123", Serial = 198247, BPLId = 7 });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "11735975000265" });
        await app.SaveChangesAsync();

        var result = await builder.BuildAsync([new SapInvoiceRef(139138, 7)], SapMarketingDocument.PurchaseInvoice);

        Assert.Equal(new TaxPlusInvoiceProbe(139138, 7, "F000123", "198247", null, "11735975000265",
            SapMarketingDocument.PurchaseInvoice), Assert.Single(result).Value);
    }

    [Fact]
    public void Purchase_invoice_probe_query_translates_against_opch()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=x;User Id=x;Password=x;TrustServerCertificate=True;").Options);

        var sql = TaxPlusInvoiceProbeBuilder
            .BuildRowsQuery(sap, SapMarketingDocument.PurchaseInvoice, [139138]).ToQueryString();

        Assert.Contains("OPCH", sql);
    }

    /// <summary>GAC-1226 fatia 5: a nota de crédito de fornecedor lê o ORPC, nunca o OPCH nem o OINV com o mesmo DocEntry.</summary>
    [Fact]
    public async Task Build_for_a_purchase_credit_note_reads_orpc_and_never_the_opch_or_oinv_with_the_same_doc_entry()
    {
        var (builder, sap, app) = Create();
        sap.SapInvoices.Add(new SapInvoice { DocEntry = 1687, CardCode = "OUTRO", Serial = 1, BPLId = 7 });
        sap.SapPurchaseInvoices.Add(new SapPurchaseInvoice { DocEntry = 1687, CardCode = "OUTRO2", Serial = 2, BPLId = 7 });
        sap.SapPurchaseCreditNotes.Add(new SapPurchaseCreditNote { DocEntry = 1687, CardCode = "F000123", Serial = 500, BPLId = 7 });
        await sap.SaveChangesAsync();
        app.Branchs.Add(new Branch { Code = "7", BranchName = "Pilar", TaxId = "11735975000265" });
        await app.SaveChangesAsync();

        var result = await builder.BuildAsync([new SapInvoiceRef(1687, 7)], SapMarketingDocument.PurchaseCreditNote);

        Assert.Equal(new TaxPlusInvoiceProbe(1687, 7, "F000123", "500", null, "11735975000265",
            SapMarketingDocument.PurchaseCreditNote), Assert.Single(result).Value);
    }

    [Fact]
    public void Purchase_credit_note_probe_query_translates_against_orpc()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=x;User Id=x;Password=x;TrustServerCertificate=True;").Options);

        var sql = TaxPlusInvoiceProbeBuilder
            .BuildRowsQuery(sap, SapMarketingDocument.PurchaseCreditNote, [1687]).ToQueryString();

        Assert.Contains("ORPC", sql);
    }

    [Fact]
    public void Probe_query_for_an_unknown_document_kind_throws_instead_of_reading_the_oinv()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=x;User Id=x;Password=x;TrustServerCertificate=True;").Options);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TaxPlusInvoiceProbeBuilder.BuildRowsQuery(sap, (SapMarketingDocument)999, [1]));
    }

    [Fact]
    public void Probe_query_for_invoice_and_credit_memo_still_read_oinv_and_orin()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=x;User Id=x;Password=x;TrustServerCertificate=True;").Options);

        Assert.Contains("OINV", TaxPlusInvoiceProbeBuilder.BuildRowsQuery(sap, SapMarketingDocument.Invoice, [1]).ToQueryString());
        Assert.Contains("ORIN", TaxPlusInvoiceProbeBuilder.BuildRowsQuery(sap, SapMarketingDocument.CreditMemo, [1]).ToQueryString());
    }
}
