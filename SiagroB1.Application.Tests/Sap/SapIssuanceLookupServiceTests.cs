using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Application.Tests.Sap;

public class SapIssuanceLookupServiceTests
{
    [Fact]
    public async Task Warehouses_are_filtered_by_branch_and_skip_inactive()
    {
        var sap = SapLookupTestContext.Create();
        sap.StockWarehouses.AddRange(
            new SapStockWarehouse { WhsCode = "02", WhsName = "DEPOSITO 02", BPLId = 3, Inactive = "N" },
            new SapStockWarehouse { WhsCode = "01", WhsName = "DEPOSITO 01", BPLId = 3, Inactive = null },
            new SapStockWarehouse { WhsCode = "03", WhsName = "INATIVO", BPLId = 3, Inactive = "Y" },
            new SapStockWarehouse { WhsCode = "09", WhsName = "OUTRA FILIAL", BPLId = 4, Inactive = "N" },
            new SapStockWarehouse { WhsCode = "10", WhsName = "SEM FILIAL", BPLId = null, Inactive = "N" });
        await sap.SaveChangesAsync();

        var result = await new SapIssuanceLookupService(sap).WarehousesAsync("3");

        Assert.Equal(["01", "02"], result.Select(w => w.Code));
        Assert.Equal("DEPOSITO 01", result[0].Name);
    }

    [Fact]
    public async Task Warehouses_of_a_non_numeric_branch_code_is_empty()
    {
        var sap = SapLookupTestContext.Create();
        sap.StockWarehouses.Add(new SapStockWarehouse { WhsCode = "01", BPLId = 0, Inactive = "N" });
        await sap.SaveChangesAsync();

        Assert.Empty(await new SapIssuanceLookupService(sap).WarehousesAsync("MTZ"));
    }

    [Fact]
    public async Task Nf_sequences_are_distinct_and_ordered_by_code()
    {
        var sap = SapLookupTestContext.Create(
        [
            new SapNfSequence { SeqCode = 44, SeqName = "NF-e Saida" },
            new SapNfSequence { SeqCode = 7, SeqName = "NF-e Entrada" },
            new SapNfSequence { SeqCode = 44, SeqName = "NF-e Saida" },
        ]);

        var result = await new SapIssuanceLookupService(sap).NfSequencesAsync();

        Assert.Equal(["7", "44"], result.Select(s => s.Code));
        Assert.Equal("NF-e Saida", result[1].Name);
    }

    // Teste real (B17): a lista trazia as sequências de TODAS as filiais (24 linhas). NFN1.BPLId conferido no banco.
    private static SapLookupTestContext SequencesOfSeveralBranches() => SapLookupTestContext.Create(
    [
        new SapNfSequence { SeqCode = 44, SeqName = "NFe-P2", BPLId = 3 },
        new SapNfSequence { SeqCode = 44, SeqName = "NFe-P2", BPLId = 3 },
        new SapNfSequence { SeqCode = 50, SeqName = "NFe-AR", BPLId = 7 },
        new SapNfSequence { SeqCode = 1, SeqName = "Geral", BPLId = null },
    ]);

    [Fact]
    public async Task Nf_sequences_of_a_numeric_branch_are_its_own_and_the_company_wide_ones()
    {
        var result = await new SapIssuanceLookupService(SequencesOfSeveralBranches()).NfSequencesAsync("3");

        Assert.Equal(["1", "44"], result.Select(s => s.Code));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("MTZ")]
    public async Task Nf_sequences_without_a_numeric_branch_are_all_of_them(string? branchCode)
    {
        var result = await new SapIssuanceLookupService(SequencesOfSeveralBranches()).NfSequencesAsync(branchCode);

        Assert.Equal(["1", "44", "50"], result.Select(s => s.Code));
    }

    [Fact]
    public async Task Supplier_groups_keep_only_supplier_type_ordered_by_code()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapPartnerGroups.AddRange(
            new SapPartnerGroup { GroupCode = 112, GroupName = "PRODUTOR RURAL", GroupType = "S" },
            new SapPartnerGroup { GroupCode = 101, GroupName = "FORNECEDOR", GroupType = "S" },
            new SapPartnerGroup { GroupCode = 100, GroupName = "CLIENTE", GroupType = "C" });
        await sap.SaveChangesAsync();

        var result = await new SapIssuanceLookupService(sap).SupplierGroupsAsync();

        Assert.Equal(["101", "112"], result.Select(g => g.Code));
        Assert.Equal("PRODUTOR RURAL", result[1].Name);
    }

    [Fact]
    public async Task Withholding_codes_keep_only_active_ones_with_the_rate()
    {
        var sap = SapLookupTestContext.Create();
        sap.SapWithholdingTaxCodes.AddRange(
            new SapWithholdingTaxCode { WTCode = "E009", WTName = "SENAR", Rate = 0.2m, Inactive = "N" },
            new SapWithholdingTaxCode { WTCode = "E008", WTName = "FUNRURAL", Rate = 1.32m, Inactive = null },
            new SapWithholdingTaxCode { WTCode = "E026", WTName = "VELHO", Rate = 1m, Inactive = "Y" });
        await sap.SaveChangesAsync();

        var result = await new SapIssuanceLookupService(sap).WithholdingCodesAsync();

        Assert.Equal(["E008", "E009"], result.Select(w => w.Code));
        Assert.Equal(1.32m, result[0].Rate);
        Assert.Equal("FUNRURAL", result[0].Name);
    }
}
