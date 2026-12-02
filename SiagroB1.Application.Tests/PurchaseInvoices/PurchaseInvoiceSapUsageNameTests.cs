using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Revisão final BE-X1: em SAPB1 o motor fiscal (que grava o nome da natureza) não roda, e a tela agora deixa escolher a
/// natureza da linha. Trocada a natureza, o nome é resolvido pelo serviço de naturezas do modo (o mesmo da entidade
/// <c>Usages</c>); código desconhecido recusa; código limpo limpa o nome.
/// </summary>
public class PurchaseInvoiceSapUsageNameTests
{
    private static FakeItemService Items() => new(new Dictionary<string, string> { ["TRIGO"] = "TRIGO EM GRAOS", ["MILHO"] = "MILHO EM GRAOS" });

    private static PurchaseInvoicesTaxApplyService Apply(PurchaseInvoiceSapScenario s, string erp = "SAPB1") =>
        TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), erp);

    private static async Task<(int Code, string Name)> OtherUsageAsync(PurchaseInvoiceSapScenario s) =>
        await s.Db.Context.Usages.AsNoTracking().Where(u => u.Code != s.PurchaseUsage && u.Name != null)
            .OrderBy(u => u.Code).Select(u => new ValueTuple<int, string>(u.Code, u.Name!)).FirstAsync();

    private static async Task<PurchaseInvoiceItem> LineAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(l => l.PurchaseInvoiceKey == s.Key);
    }

    private static Task UpdateLineAsync(PurchaseInvoiceSapScenario s, PurchaseInvoiceItem line) =>
        new PurchaseInvoicesItemsUpdateService(s.Db, Items(), Apply(s)).ExecuteAsync(line.Key!.Value, line, "tester");

    [Fact]
    public async Task Changing_the_line_usage_through_the_item_endpoint_stores_the_new_name()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var other = await OtherUsageAsync(s);
        var line = await LineAsync(s);
        line.UsageCode = other.Code;
        line.UsageName = "NOME VELHO";

        await UpdateLineAsync(s, line);

        var saved = await LineAsync(s);
        Assert.Equal((other.Code, other.Name), (saved.UsageCode!.Value, saved.UsageName));
    }

    [Fact]
    public async Task Unknown_usage_code_is_refused_instead_of_saving_a_nameless_usage()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var line = await LineAsync(s);
        line.UsageCode = 987654;

        var e = await Assert.ThrowsAsync<DefaultException>(() => UpdateLineAsync(s, line));

        Assert.Equal(string.Format(PurchaseInvoicesTaxApplyService.UnknownUsageMessage, 987654), e.Message);
        Assert.Equal(s.PurchaseUsage, (await LineAsync(s)).UsageCode);
    }

    [Fact]
    public async Task Clearing_the_usage_clears_the_name()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        await s.UpdateAsync(d => d.Items.Single().UsageName = "COMPRA DE MERCADORIA");
        var line = await LineAsync(s);
        line.UsageCode = null;

        await UpdateLineAsync(s, line);

        var saved = await LineAsync(s);
        Assert.Equal(((int?)null, (string?)null), (saved.UsageCode, saved.UsageName));
    }

    [Fact]
    public async Task Changing_the_usage_through_the_header_with_items_stores_the_new_name()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var other = await OtherUsageAsync(s);
        s.Db.Context.ChangeTracker.Clear();
        var document = await s.Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == s.Key);
        document.Items.Single().UsageCode = other.Code;
        document.Items.Single().UsageName = null;

        await new PurchaseInvoicesUpdateService(s.Db, PurchaseNfeTestSeed.Partners(), Items(), Apply(s))
            .ExecuteAsync(s.Key, document, "tester");

        var saved = await LineAsync(s);
        Assert.Equal((other.Code, other.Name), (saved.UsageCode!.Value, saved.UsageName));
    }

    [Fact]
    public async Task New_line_through_the_item_endpoint_gets_the_usage_name()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = s.Key, ItemCode = "MILHO", Quantity = 10m, UnitPrice = 2m,
            UnitOfMeasureCode = "KG", UsageCode = s.PurchaseUsage, UsageName = "QUALQUER",
        };

        await new PurchaseInvoicesItemsCreateService(s.Db, Items(), Apply(s)).ExecuteAsync(line, "tester");

        s.Db.Context.ChangeTracker.Clear();
        var saved = await s.Db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(l => l.Key == line.Key);
        Assert.Equal("COMPRA DE MERCADORIA", saved.UsageName);
    }
}
