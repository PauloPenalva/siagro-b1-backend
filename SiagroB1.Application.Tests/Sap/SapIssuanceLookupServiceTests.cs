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
}
