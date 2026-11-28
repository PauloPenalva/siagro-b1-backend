using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Branches;

/// <summary>Filial que emite NF-e pelo Siagro em SAPB1 precisa de sequência de NF e depósito válidos do SAP.</summary>
public class BranchServiceSapIssuanceTests
{
    private const string Required =
        "Para emitir NF-e pelo Siagro com o SAP, informe a sequência de nota fiscal e o depósito do SAP.";

    private static SapServiceLayerOptions Writable() => SapServiceLayerOptions.From(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SAPB1:ServiceLayerUrl"] = "https://sap.local:50000/b1s/v2",
            ["SAPB1:CompanyDB"] = "SBO_TEST",
            ["SAPB1:UserName"] = "manager",
            ["SAPB1:Password"] = "x",
            ["ConnectionStrings:SapDB"] = "Server=x;Database=SBO_TEST;",
        }).Build());

    private static SapServiceLayerOptions NotConfigured() => SapServiceLayerOptions.From(new ConfigurationBuilder().Build());

    private static async Task<SapIssuanceLookupService> LookupsAsync()
    {
        var sap = SapLookupTestContext.Create([new SapNfSequence { SeqCode = 44, SeqName = "NF-e Saida" }]);
        sap.StockWarehouses.Add(new SapStockWarehouse { WhsCode = "02", WhsName = "DEPOSITO", BPLId = 3, Inactive = "N" });
        await sap.SaveChangesAsync();
        return new SapIssuanceLookupService(sap);
    }

    private static Branch NewBranch(bool issuesNfe, int? sequence = null, string? warehouse = null) => new()
    {
        Code = "3", BranchName = "FILIAL", ShortName = "FIL", TaxId = "68583898000101",
        IssuesNfe = issuesNfe, SapNfSequenceCode = sequence, SapWarehouseCode = warehouse,
    };

    private static BranchService Service(UnitOfWork db, string erp, SapServiceLayerOptions? options, SapIssuanceLookupService? lookups) =>
        new(db.Context, TaxTestServices.Config(erp), options, lookups);

    [Fact]
    public async Task Sapb1_switch_without_sequence_or_warehouse_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = Service(db, "SAPB1", Writable(), await LookupsAsync());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true)));
        Assert.Equal(Required, ex.Message);

        ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, 44)));
        Assert.Equal(Required, ex.Message);

        ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, null, "02")));
        Assert.Equal(Required, ex.Message);
    }

    [Fact]
    public async Task Sapb1_switch_without_service_layer_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        var options = NotConfigured();
        var service = Service(db, "SAPB1", options, await LookupsAsync());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, 44, "02")));

        Assert.Equal(options.WriteBlockReason, ex.Message);
    }

    [Fact]
    public async Task Sapb1_switch_with_unregistered_sap_services_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db, "SAPB1", null, null).CreateAsync(NewBranch(true, 44, "02")));
    }

    [Fact]
    public async Task Sapb1_sequence_that_is_not_in_the_sap_list_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = Service(db, "SAPB1", Writable(), await LookupsAsync());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, 999, "02")));
        Assert.Contains("999", ex.Message);
    }

    [Fact]
    public async Task Sapb1_warehouse_that_is_not_in_the_branch_list_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = Service(db, "SAPB1", Writable(), await LookupsAsync());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, 44, "77")));
        Assert.Contains("77", ex.Message);
    }

    [Fact]
    public async Task Sapb1_switch_with_both_fields_is_saved()
    {
        var db = TestDb.CreateUnitOfWork();

        var created = await Service(db, "SAPB1", Writable(), await LookupsAsync()).CreateAsync(NewBranch(true, 44, "02"));

        Assert.Equal(44, created.SapNfSequenceCode);
        Assert.Equal("02", created.SapWarehouseCode);
    }

    [Fact]
    public async Task Sapb1_update_is_validated_too()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = Service(db, "SAPB1", Writable(), await LookupsAsync());
        var created = await service.CreateAsync(NewBranch(true, 44, "02"));

        created.SapNfSequenceCode = 999;

        await Assert.ThrowsAsync<DefaultException>(() => service.UpdateAsync("3", created));
    }

    [Fact]
    public async Task Sapb1_switch_off_accepts_empty_fields()
    {
        var db = TestDb.CreateUnitOfWork();

        var created = await Service(db, "SAPB1", NotConfigured(), null).CreateAsync(NewBranch(false));

        Assert.Null(created.SapNfSequenceCode);
    }

    private static async Task<Branch> StoredAsync(UnitOfWork db, bool issuesNfe, int? sequence, string? warehouse)
    {
        var branch = NewBranch(issuesNfe, sequence, warehouse);
        db.Context.Branchs.Add(branch);
        await db.Context.SaveChangesAsync();
        return branch; // segue rastreada, como a entidade do PATCH
    }

    [Fact]
    public async Task Sapb1_existing_branch_with_switch_on_and_empty_sap_fields_still_saves_unrelated_changes()
    {
        var db = TestDb.CreateUnitOfWork();
        var branch = await StoredAsync(db, true, null, null);
        branch.BranchName = "NOVO NOME";

        // Sem serviços do SAP: qualquer validação ou consulta ao SAP estouraria.
        var updated = await Service(db, "SAPB1", null, null).UpdateAsync("3", branch);

        Assert.Equal("NOVO NOME", updated!.BranchName);
    }

    [Fact]
    public async Task Sapb1_configured_branch_unrelated_update_does_not_need_the_service_layer()
    {
        var db = TestDb.CreateUnitOfWork();
        var branch = await StoredAsync(db, true, 44, "02");
        branch.BranchName = "NOVO NOME";

        var updated = await Service(db, "SAPB1", NotConfigured(), await LookupsAsync()).UpdateAsync("3", branch);

        Assert.Equal("NOVO NOME", updated!.BranchName);
    }

    [Fact]
    public async Task Sapb1_clearing_the_sequence_of_a_configured_branch_with_switch_on_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        var branch = await StoredAsync(db, true, 44, "02");
        branch.SapNfSequenceCode = null;

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db, "SAPB1", Writable(), LookupsAsync().Result).UpdateAsync("3", branch));

        Assert.Equal(Required, ex.Message);
    }

    [Fact]
    public async Task Sapb1_turning_the_switch_on_in_an_existing_branch_is_validated()
    {
        var db = TestDb.CreateUnitOfWork();
        var branch = await StoredAsync(db, false, null, null);
        branch.IssuesNfe = true;

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db, "SAPB1", Writable(), LookupsAsync().Result).UpdateAsync("3", branch));

        Assert.Equal(Required, ex.Message);
    }

    [Fact]
    public async Task Standalone_ignores_the_sap_fields()
    {
        var db = TestDb.CreateUnitOfWork();
        var branch = NewBranch(true, 999, "XX");
        branch.TaxRegime = TaxRegime.Normal;
        branch.StateCode = "SP";

        var created = await Service(db, "STANDALONE", null, null).CreateAsync(branch);

        Assert.True(created.IssuesNfe);
    }

    [Fact]
    public async Task Sapb1_sequence_of_another_branch_is_refused_and_company_wide_is_accepted()
    {
        var sap = SapLookupTestContext.Create(
        [
            new SapNfSequence { SeqCode = 50, SeqName = "NFe-AR", BPLId = 7 },
            new SapNfSequence { SeqCode = 1, SeqName = "Geral", BPLId = null },
        ]);
        sap.StockWarehouses.Add(new SapStockWarehouse { WhsCode = "02", WhsName = "DEPOSITO", BPLId = 3, Inactive = "N" });
        await sap.SaveChangesAsync();
        var service = Service(TestDb.CreateUnitOfWork(), "SAPB1", Writable(), new SapIssuanceLookupService(sap));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.CreateAsync(NewBranch(true, 50, "02")));
        Assert.Equal("A sequência de nota fiscal 50 não existe no SAP para a filial 3.", ex.Message);

        var created = await service.CreateAsync(NewBranch(true, 1, "02"));
        Assert.Equal(1, created.SapNfSequenceCode);
    }
}
