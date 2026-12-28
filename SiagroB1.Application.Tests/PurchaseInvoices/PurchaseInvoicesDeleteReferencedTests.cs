using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Excluir o documento de entrada que outro referencia recusa com mensagem de negócio. As FKs são Restrict (547 no SQL
/// Server), e o InMemory não as aplica: sem a guarda, aqui a exclusão passaria.
/// </summary>
public class PurchaseInvoicesDeleteReferencedTests
{
    private static async Task AssertRefusedAsync(PurchaseFutureDeliverySeed seed, Guid key, string? number)
    {
        seed.Db.Context.ChangeTracker.Clear();
        var error = await Assert.ThrowsAsync<DefaultException>(() => new PurchaseInvoicesDeleteService(seed.Db).ExecuteAsync(key));

        Assert.Equal($"Este documento é referenciado por outro documento de entrada (nº {number}). "
                     + "Exclua ou desvincule o documento que o referencia antes de excluir.", error.Message);
        Assert.NotEmpty((await seed.LoadAsync(key)).Items);
    }

    [Theory]
    [InlineData(InvoiceStatus.Pending)]
    [InlineData(InvoiceStatus.Confirmed)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task Mother_with_a_remittance_in_any_status_is_refused(InvoiceStatus status)
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var mother = await seed.AddMotherAsync(InvoiceStatus.Pending);
        var remittance = await seed.AddRemittanceAsync(mother.Key, status);

        await AssertRefusedAsync(seed, mother.Key, remittance.InvoiceNumber);
    }

    [Fact]
    public async Task Origin_of_a_cancelled_return_is_refused()
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var origin = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Pending);
        var back = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Cancelled, mother: origin.Key,
            type: PurchaseInvoiceType.Return);

        await AssertRefusedAsync(seed, origin.Key, back.InvoiceNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Line_referenced_by_a_line_of_another_document_is_refused(bool complement)
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var origin = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Pending);
        var other = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Cancelled);
        var originLine = (await seed.LoadAsync(origin.Key)).Items.Single().Key;
        var line = await seed.Db.Context.PurchaseInvoicesItems.SingleAsync(l => l.PurchaseInvoiceKey == other.Key);
        if (complement)
            line.ComplementedItemKey = originLine;
        else
            line.PurchaseInvoiceItemOriginKey = originLine;
        await seed.Db.SaveChangesAsync();

        await AssertRefusedAsync(seed, origin.Key, other.InvoiceNumber);
    }

    [Fact]
    public async Task Remittance_and_the_mother_left_without_it_are_deleted()
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var mother = await seed.AddMotherAsync(InvoiceStatus.Pending);
        var remittance = await seed.AddRemittanceAsync(mother.Key);

        await new PurchaseInvoicesDeleteService(seed.Db).ExecuteAsync(remittance.Key);
        await new PurchaseInvoicesDeleteService(seed.Db).ExecuteAsync(mother.Key);

        Assert.False(await seed.Db.Context.PurchaseInvoices.AnyAsync(i => i.Key == mother.Key || i.Key == remittance.Key));
    }

    // ---------- só a linha ----------

    private static async Task<(PurchaseInvoice Origin, Guid Line, PurchaseInvoice Other)> ReferencedLineAsync(
        PurchaseFutureDeliverySeed seed, bool complement)
    {
        var origin = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Pending);
        seed.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = origin.Key, ItemCode = PurchaseFutureDeliverySeed.Product,
            UnitOfMeasureCode = "KG", Quantity = 5m, UnitPrice = 2m,
        });
        var other = await seed.AddAsync(PurchaseFutureDeliveryRole.None, InvoiceStatus.Cancelled);
        var key = (await seed.LoadAsync(origin.Key)).Items.First(l => l.Quantity != 5m).Key!.Value;
        var line = await seed.Db.Context.PurchaseInvoicesItems.SingleAsync(l => l.PurchaseInvoiceKey == other.Key);
        if (complement)
            line.ComplementedItemKey = key;
        else
            line.PurchaseInvoiceItemOriginKey = key;
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
        return (origin, key, other);
    }

    private static string LineMessage(string? number) =>
        $"Esta linha é referenciada por outro documento de entrada (nº {number}). "
        + "Exclua ou desvincule o documento que a referencia antes de excluir.";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_referenced_line_is_refused(bool complement)
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var (origin, key, other) = await ReferencedLineAsync(seed, complement);
        var service = new PurchaseInvoicesItemsDeleteService(seed.Db, TaxTestServices.InactivePurchaseApply(seed.Db));

        var error = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(key));

        Assert.Equal(LineMessage(other.InvoiceNumber), error.Message);
        Assert.Equal(2, (await seed.LoadAsync(origin.Key)).Items.Count);

        await service.ExecuteAsync((await seed.LoadAsync(origin.Key)).Items.Single(l => l.Key != key).Key!.Value);
        Assert.Equal(key, (await seed.LoadAsync(origin.Key)).Items.Single().Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saving_the_document_without_a_referenced_line_is_refused(bool complement)
    {
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        var (origin, key, other) = await ReferencedLineAsync(seed, complement);

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            seed.PatchAsync(origin.Key, body => body.Items.Remove(body.Items.Single(l => l.Key == key))));

        Assert.Equal(LineMessage(other.InvoiceNumber), error.Message);
        Assert.Equal(2, (await seed.LoadAsync(origin.Key)).Items.Count);

        await seed.PatchAsync(origin.Key, body => body.Items.Remove(body.Items.Single(l => l.Key != key)));
        Assert.Equal(key, (await seed.LoadAsync(origin.Key)).Items.Single().Key);
    }
}
