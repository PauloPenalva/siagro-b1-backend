using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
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
}
