using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;

namespace SiagroB1.Application.Tests.BusinessPartners;

public class BusinessPartnerIntegrationKeyTests
{
    private sealed class PassthroughLocalizer : IStringLocalizer<Resource>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private static BusinessPartnerService NewService() =>
        new(Support.TestDb.CreateUnitOfWork(), NullLogger<BusinessPartnerService>.Instance, new PassthroughLocalizer(), new Support.FakeDocNumberSequenceService());

    private static BusinessPartnerModel Model(string code, string? key) => new()
    {
        CardCode = code,
        CardName = "PARCEIRO " + code,
        CardType = "S",
        TaxId = "11222333000181",
        IntegrationKey = key,
    };

    [Fact]
    public async Task Create_stores_the_trimmed_key_and_reads_it_back()
    {
        var svc = NewService();
        await svc.CreateAsync(Model("F0001", " 201000002 "));

        Assert.Equal("201000002", (await svc.GetByIdAsync("F0001"))!.IntegrationKey);
        Assert.Equal("201000002", svc.QueryAll().Single(x => x.CardCode == "F0001").IntegrationKey);
    }

    [Fact]
    public async Task Key_is_optional_and_blank_becomes_null()
    {
        var svc = NewService();
        await svc.CreateAsync(Model("F0001", null));
        await svc.CreateAsync(Model("F0002", "   "));

        Assert.Null((await svc.GetByIdAsync("F0001"))!.IntegrationKey);
        Assert.Null((await svc.GetByIdAsync("F0002"))!.IntegrationKey);
    }

    [Fact]
    public async Task Update_changes_and_clears_the_key()
    {
        var svc = NewService();
        await svc.CreateAsync(Model("F0001", "201000002"));

        await svc.UpdateAsync("F0001", Model("F0001", "201000099"));
        Assert.Equal("201000099", (await svc.GetByIdAsync("F0001"))!.IntegrationKey);

        await svc.UpdateAsync("F0001", Model("F0001", ""));
        Assert.Null((await svc.GetByIdAsync("F0001"))!.IntegrationKey);
    }

    [Fact]
    public async Task Create_refuses_a_key_used_by_another_partner()
    {
        var svc = NewService();
        await svc.CreateAsync(Model("F0001", "201000002"));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => svc.CreateAsync(Model("F0002", "201000002")));
        Assert.Equal("A chave de integração 201000002 já está em uso pelo parceiro F0001.", ex.Message);
    }

    [Fact]
    public async Task Update_refuses_a_key_used_by_another_partner_but_accepts_its_own()
    {
        var svc = NewService();
        await svc.CreateAsync(Model("F0001", "201000002"));
        await svc.CreateAsync(Model("F0002", "201000003"));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => svc.UpdateAsync("F0002", Model("F0002", "201000002")));
        Assert.Equal("A chave de integração 201000002 já está em uso pelo parceiro F0001.", ex.Message);

        await svc.UpdateAsync("F0002", Model("F0002", "201000003"));
        Assert.Equal("201000003", (await svc.GetByIdAsync("F0002"))!.IntegrationKey);
    }

    [Fact]
    public async Task Key_longer_than_twenty_characters_is_refused()
    {
        var ex = await Assert.ThrowsAsync<DefaultException>(() => NewService().CreateAsync(Model("F0001", new string('9', 21))));
        Assert.Equal("A chave de integração aceita no máximo 20 caracteres.", ex.Message);
    }
}
