using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.PaymentConditions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.Security;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesContracts;

/// <summary>Condição de pagamento do complemento fiscal por fonte: tabela local (STANDALONE) ou OCTG do SAP (SAPB1).</summary>
public class SalesContractFiscalComplementSapTests
{
    private readonly UnitOfWork _db = TestDb.CreateUnitOfWork();

    private SalesContractFiscalComplementService Service(IPaymentConditionLookup lookup) =>
        new(_db, new Application.Services.UsageService(_db, NullLogger<Application.Services.UsageService>.Instance),
            new FakeUserPermissions(PermissionCodes.SalesContractFiscalEdit), lookup);

    private async Task<Guid> SeedContractAsync()
    {
        var contract = new SalesContract
        {
            Key = Guid.NewGuid(), Code = "SC-000001", BranchCode = "01", CardCode = "C0001", ItemCode = "SOJA",
            UnitOfMeasureCode = "KG", HarvestSeasonCode = "24/25", Volume = 500m, Price = 3m, Type = ContractType.Fixed,
            Status = ContractStatus.Approved, DeliveryStartDate = new DateTime(2026, 10, 1), DeliveryEndDate = new DateTime(2026, 10, 31),
        };
        _db.Context.SalesContracts.Add(contract);
        await _db.Context.SaveChangesAsync();
        return contract.Key;
    }

    private static SapPaymentConditionLookup SapLookup(params SapPaymentTerm[] terms) =>
        new(SapLookupTestContext.Create(paymentTerms: terms));

    private static SalesContractFiscalComplementInput Input(int condition) => new(null, condition, null, null, null);

    private async Task<int> SeedLocalConditionAsync()
    {
        var condition = new PaymentCondition { Name = "30 dias", Days = "30", PaymentMeans = "15" };
        _db.Context.PaymentConditions.Add(condition);
        await _db.Context.SaveChangesAsync();
        return condition.Code;
    }

    [Fact]
    public async Task Sapb1_accepts_a_payment_condition_of_the_sap()
    {
        var key = await SeedContractAsync();
        var service = Service(SapLookup(new SapPaymentTerm { GroupNum = -1, PymntGroup = "À Vista" }));

        var saved = await service.SetAsync(key, Input(-1), "ana");

        Assert.Equal(-1, saved.PaymentConditionCode);
        Assert.Equal("À Vista", saved.PaymentConditionName);
        Assert.Equal("À Vista", (await service.GetAsync(key))!.PaymentConditionName);
    }

    [Fact]
    public async Task Sapb1_refuses_a_code_that_only_exists_in_the_local_table()
    {
        var key = await SeedContractAsync();
        var localCode = await SeedLocalConditionAsync();
        var service = Service(SapLookup(new SapPaymentTerm { GroupNum = -1, PymntGroup = "À Vista" }));

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SetAsync(key, Input(localCode), "ana"));

        Assert.Equal($"Condição de pagamento {localCode} não encontrada.", e.Message);
    }

    [Fact]
    public async Task Standalone_keeps_validating_against_the_local_table()
    {
        var key = await SeedContractAsync();
        var localCode = await SeedLocalConditionAsync();
        var service = Service(new LocalPaymentConditionLookup(_db));

        var saved = await service.SetAsync(key, Input(localCode), "ana");
        Assert.Equal("30 dias", saved.PaymentConditionName);

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SetAsync(key, Input(localCode + 100), "ana"));
        Assert.Equal($"Condição de pagamento {localCode + 100} não encontrada.", e.Message);
    }

    [Fact]
    public async Task Local_list_skips_inactive_but_find_still_resolves_them()
    {
        _db.Context.PaymentConditions.AddRange(
            new PaymentCondition { Name = "B ativa", Days = "30", PaymentMeans = "15" },
            new PaymentCondition { Name = "A ativa", Days = "0", PaymentMeans = "15" },
            new PaymentCondition { Name = "Velha", Days = "10", PaymentMeans = "15", Inactive = true });
        await _db.Context.SaveChangesAsync();
        var lookup = new LocalPaymentConditionLookup(_db);

        var list = await lookup.ListActiveAsync();
        Assert.Equal(["A ativa", "B ativa"], list.Select(x => x.Name));

        // Hoje a validação do complemento não olha Inactive; mantido.
        var oldCode = (await _db.Context.PaymentConditions.SingleAsync(x => x.Name == "Velha")).Code;
        Assert.NotNull(await lookup.FindAsync(oldCode));
    }

    [Fact]
    public async Task Sap_list_returns_every_term_ordered_by_name_including_negative_codes()
    {
        var lookup = SapLookup(
            new SapPaymentTerm { GroupNum = 5, PymntGroup = "30 dias" },
            new SapPaymentTerm { GroupNum = -1, PymntGroup = "À Vista" },
            new SapPaymentTerm { GroupNum = 7, PymntGroup = null });

        var list = await lookup.ListActiveAsync();

        Assert.Equal([7, 5, -1], list.Select(x => x.Code));
        Assert.Equal(string.Empty, list[0].Name);
        Assert.Null(await lookup.FindAsync(99));
        Assert.Equal("À Vista", (await lookup.FindAsync(-1))!.Name);
    }
}
