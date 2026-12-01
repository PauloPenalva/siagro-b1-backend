using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// Recusa de carga na filial que emite NF-e pelo Siagro: as validações antes de gravar e a escolha entre devolução
/// marcada para nota e devolução sem marca. O que a recusa grava (concluída na hora, GAC-1226 fatia 2) está em
/// <see cref="ShipmentLoadsRefuseConfirmFirstTests"/>.
/// </summary>
public class ShipmentLoadsDeferredRefusalTests
{
    private static RefusalRequest Request(NfeLoadRefusalScenario s, decimal quantity,
        RefusalDestination destination = RefusalDestination.Rebilling, string? warehouse = null) =>
        new(s.Load.Key, s.SaleKeys.Select(k => new RefusalLine(k, quantity)).ToList(), destination, warehouse,
            "Recusado por umidade");

    [Fact]
    public async Task Document_confirmed_but_not_transmitted_is_refused()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        (await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == s.SaleKeys[0])).NfeStatus = NfeStatus.None;
        await s.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1m), "tester"));

        Assert.Equal("O documento 000002388 não tem NF-e autorizada: transmita a NF-e ou cancele o documento.", ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
    }

    [Fact]
    public async Task Document_with_cancelled_nfe_keeps_the_lock_message()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        (await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == s.SaleKeys[0])).NfeStatus = NfeStatus.Cancelled;
        await s.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1m), "tester"));

        Assert.Equal("A NF-e deste documento foi cancelada na SEFAZ: o documento não pode mudar.", ex.Message);
    }

    [Fact]
    public async Task Sale_usage_without_return_usage_is_refused_without_writing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        (await s.Db.Context.Usages.SingleAsync(u => u.Name == "Venda de grãos")).ReturnUsageCode = null;
        await s.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1m), "tester"));

        Assert.Contains("não tem natureza de devolução cadastrada", ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.False(await s.Db.Context.SalesInvoices.AnyAsync(i => i.InvoiceType == SalesInvoiceType.Return));
    }

    [Fact]
    public async Task Sale_item_without_nfe_item_number_is_refused_without_writing()
    {
        // Spec §9: venda autorizada antes da numeração dos itens. Com um item só ele é o 1 (NfeItemNumbering.OriginNumber);
        // com dois sem número não há como referenciar o nItem da venda.
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var sale = await s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == s.SaleKeys[0]);
        var item = sale.Items.Single();
        item.NfeItemNumber = null;
        var second = new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG",
            Quantity = 1_000m, UnitPrice = 2m, UsageCode = item.UsageCode, UsageName = item.UsageName,
            Cfop = item.Cfop, Ncm = item.Ncm, NfeItemNumber = null,
        };
        sale.AddItem(second);
        s.Db.Context.Entry(second).State = EntityState.Added; // chave já preenchida: sem isso o EF a trata como Modified
        await s.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1_000m), "tester"));

        Assert.Equal(
            "A NF-e de venda foi emitida antes da numeração dos itens; a devolução com NF-e não está disponível para ela.",
            ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.False(await s.Db.Context.SalesInvoices.AnyAsync(i => i.InvoiceType == SalesInvoiceType.Return));
        Assert.Equal(ShipmentLoadStatus.Invoiced, (await s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
    }

    private static async Task MarkAsOtherDocumentAsync(NfeLoadRefusalScenario s, Guid saleKey)
    {
        // Documento de papel/talão: termina no Confirmar, nunca teve NF-e pelo Siagro.
        var sale = await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == saleKey);
        sale.TaxDocumentKind = TaxDocumentKind.Other;
        sale.NfeStatus = NfeStatus.None;
        sale.ChaveNFe = null;
        await s.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Paper_billed_load_on_the_nfe_branch_refuses_synchronously()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await MarkAsOtherDocumentAsync(s, s.SaleKeys[0]);

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 10_000m), "tester");

        Assert.Null(result.RefusalKey);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        var load = await s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.NotEqual(ShipmentLoadStatus.RefusalPending, load.Status);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, load.Status);
        // A devolução síncrona não é NF-e própria: passa pela guarda da confirmação na filial com a regra ativa.
        var returned = await s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.InvoiceType == SalesInvoiceType.Return);
        Assert.False(returned.IsNfeReturn);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Null(returned.ShipmentLoadRefusalKey);
    }

    [Fact]
    public async Task Mixing_nfe_and_other_documents_is_refused_without_writing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);
        await MarkAsOtherDocumentAsync(s, s.SaleKeys[1]);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(Request(s, 1_000m), "tester"));

        Assert.Equal("Recuse separadamente os documentos com NF-e e os documentos de outro tipo.", ex.Message);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.False(await s.Db.Context.SalesInvoices.AnyAsync(i => i.InvoiceType == SalesInvoiceType.Return));
    }

    [Fact]
    public async Task Outside_the_rule_the_refusal_stays_synchronous()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        var result = await NfeLoadRefusalTestSeed.RefuseService(s.Db, erp: "SAPB1").ExecuteAsync(Request(s, 10_000m), "tester");

        Assert.Null(result.RefusalKey);
        Assert.False(await s.Db.Context.ShipmentLoadRefusals.AnyAsync());
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, (await s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
    }
}
