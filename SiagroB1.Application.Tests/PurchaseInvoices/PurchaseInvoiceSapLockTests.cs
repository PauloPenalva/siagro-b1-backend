using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// GAC-1226 fatia 3: os campos da nota de entrada do SAP no Documento de Entrada são do servidor — o corpo do POST e do
/// PATCH/PUT nunca os escreve, no cabeçalho nem na linha. O estorno/cancelamento limpa a nota e o imposto lido do SAP.
/// </summary>
public class PurchaseInvoiceSapLockTests
{
    private static readonly DateTime PendingAt = new(2026, 12, 1, 9, 30, 0);

    private static async Task<(UnitOfWork Db, Guid InvoiceKey, Guid LineKey)> SeedAsync()
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F-SP", InvoiceStatus = InvoiceStatus.Pending,
            SapDraftEntry = 11, SapDocEntry = 12, SapDocNum = 13, SapPendingReason = "aviso gravado", SapPendingAt = PendingAt,
        };
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1000m, UnitPrice = 1.5m, SapTaxCode = "C01",
        };
        invoice.AddItem(line);
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return (db, invoice.Key, line.Key!.Value);
    }

    private static async Task<PurchaseInvoice> LoadAsync(UnitOfWork db, Guid key) =>
        await db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);

    private static void AssertStoredSapFields(PurchaseInvoice saved)
    {
        Assert.Equal(11, saved.SapDraftEntry);
        Assert.Equal(12, saved.SapDocEntry);
        Assert.Equal(13, saved.SapDocNum);
        Assert.Equal("aviso gravado", saved.SapPendingReason);
        Assert.Equal(PendingAt, saved.SapPendingAt);
        Assert.Equal("C01", saved.Items.Single().SapTaxCode);
    }

    private static void ScribbleSapFields(PurchaseInvoice invoice)
    {
        invoice.SapDraftEntry = 91;
        invoice.SapDocEntry = 92;
        invoice.SapDocNum = 93;
        invoice.SapPendingReason = "escrito pela API";
        invoice.SapPendingAt = null;
        foreach (var item in invoice.Items)
            item.SapTaxCode = "X";
    }

    private static PurchaseInvoicesUpdateService Update(UnitOfWork db) =>
        new(db, new FakeBusinessPartnerService(), new FakeItemService(), TaxTestServices.InactivePurchaseApply(db));

    private static PurchaseInvoicesItemsUpdateService ItemUpdate(UnitOfWork db) =>
        new(db, new FakeItemService(), TaxTestServices.InactivePurchaseApply(db));

    [Fact]
    public async Task Create_never_stores_sap_fields_from_the_body()
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new PurchaseInvoice
        {
            CardCode = "F-SP", SapDocEntry = 9, SapDocNum = 8, SapDraftEntry = 7, SapPendingReason = "x", SapPendingAt = PendingAt,
        };
        invoice.AddItem(new PurchaseInvoiceItem { UnitOfMeasureCode = "KG", ItemCode = "TRIGO", Quantity = 1m, UnitPrice = 1m, SapTaxCode = "X" });

        await new PurchaseInvoicesCreateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
            TaxTestServices.InactivePurchaseApply(db), new FakeDocNumberSequenceService()).ExecuteAsync(invoice, "tester");

        var saved = await LoadAsync(db, invoice.Key);
        Assert.Null(saved.SapDocEntry);
        Assert.Null(saved.SapDocNum);
        Assert.Null(saved.SapDraftEntry);
        Assert.Null(saved.SapPendingReason);
        Assert.Null(saved.SapPendingAt);
        Assert.Null(saved.Items.Single().SapTaxCode);
    }

    /// <summary>PUT: o corpo chega solto, com os cinco campos e o imposto da linha diferentes.</summary>
    [Fact]
    public async Task Update_restores_sap_fields()
    {
        var (db, key, _) = await SeedAsync();
        var changed = await LoadAsync(db, key);
        ScribbleSapFields(changed);
        changed.Comments = "ok";

        await Update(db).ExecuteAsync(key, changed, "tester");

        var saved = await LoadAsync(db, key);
        AssertStoredSapFields(saved);
        Assert.Equal("ok", saved.Comments);
    }

    /// <summary>
    /// PATCH com a entidade já rastreada (o Delta aplicado sobre a própria instância que o serviço lê): a cópia do corpo
    /// vira no-op e só a restauração pelos valores originais segura os campos.
    /// </summary>
    [Fact]
    public async Task Update_restores_sap_fields_when_the_patched_entity_is_the_tracked_one()
    {
        var (db, key, _) = await SeedAsync();
        var tracked = await db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == key);
        ScribbleSapFields(tracked);
        tracked.Comments = "ok";

        await Update(db).ExecuteAsync(key, tracked, "tester");

        db.Context.ChangeTracker.Clear();
        var saved = await LoadAsync(db, key);
        AssertStoredSapFields(saved);
        Assert.Equal("ok", saved.Comments);
    }

    [Fact]
    public async Task Item_post_and_patch_never_write_SapTaxCode()
    {
        var (db, key, lineKey) = await SeedAsync();

        var posted = new PurchaseInvoiceItem
        {
            PurchaseInvoiceKey = key, UnitOfMeasureCode = "KG", ItemCode = "TRIGO", Quantity = 1m, UnitPrice = 1m, SapTaxCode = "X",
        };
        await new PurchaseInvoicesItemsCreateService(db, new FakeItemService(), TaxTestServices.InactivePurchaseApply(db))
            .ExecuteAsync(posted, "tester");

        // PATCH da linha pela entidade rastreada: só a restauração segura o código.
        var tracked = await db.Context.PurchaseInvoicesItems.SingleAsync(i => i.Key == lineKey);
        tracked.SapTaxCode = "X";
        tracked.Quantity = 900m;
        await ItemUpdate(db).ExecuteAsync(lineKey, tracked, "tester");

        db.Context.ChangeTracker.Clear();
        var lines = await db.Context.PurchaseInvoicesItems.AsNoTracking().Where(i => i.PurchaseInvoiceKey == key).ToListAsync();
        Assert.Null(lines.Single(i => i.Key == posted.Key).SapTaxCode);
        var patched = lines.Single(i => i.Key == lineKey);
        Assert.Equal("C01", patched.SapTaxCode);
        Assert.Equal(900m, patched.Quantity);
    }

    /// <summary>P9: a linha nova perde o código de imposto do SAP pela classe da trava (o POST da linha a usa).</summary>
    [Fact]
    public void ResetSapLineFields_clears_the_line_tax_code()
    {
        var item = new PurchaseInvoiceItem { SapTaxCode = "X" };

        PurchaseInvoiceSapLock.ResetSapLineFields(item);

        Assert.Null(item.SapTaxCode);
    }

    [Fact]
    public void ResetSapFields_clears_header_and_lines()
    {
        var invoice = new PurchaseInvoice
        {
            CardCode = "F-SP", SapDocEntry = 9, SapDocNum = 8, SapDraftEntry = 7, SapPendingReason = "x", SapPendingAt = PendingAt,
        };
        invoice.AddItem(new PurchaseInvoiceItem { SapTaxCode = "X" });

        PurchaseInvoiceSapLock.ResetSapFields(invoice);

        Assert.Equal((null, null, null, null, null),
            (invoice.SapDocEntry, invoice.SapDocNum, invoice.SapDraftEntry, invoice.SapPendingReason, invoice.SapPendingAt));
        Assert.Null(invoice.Items.Single().SapTaxCode);
    }

    [Fact]
    public void ClearSapDocument_clears_header_and_line_taxes()
    {
        var invoice = new PurchaseInvoice
        {
            CardCode = "F-SP", SapDocEntry = 9, SapDocNum = 8, SapDraftEntry = 7, SapPendingReason = "x", SapPendingAt = PendingAt,
        };
        var line = new PurchaseInvoiceItem
        {
            ItemCode = "TRIGO", Quantity = 1000m, UnitPrice = 1.5m, SapTaxCode = "C01", Cfop = "1102",
            CstIcms = "000", IcmsBase = 1500m, IcmsRate = 12m, IcmsValue = 180m,
            CstPis = "50", PisBase = 1500m, PisRate = 1.65m, PisValue = 24.75m,
            CstCofins = "50", CofinsBase = 1500m, CofinsRate = 7.6m, CofinsValue = 114m,
        };
        invoice.AddItem(line);

        PurchaseInvoiceSapLock.ClearSapDocument(invoice, invoice.Items);

        Assert.Equal((null, null, null, null, null),
            (invoice.SapDocEntry, invoice.SapDocNum, invoice.SapDraftEntry, invoice.SapPendingReason, invoice.SapPendingAt));
        Assert.Null(line.SapTaxCode);
        Assert.Null(line.Cfop);
        Assert.Equal((null, null, null), (line.CstIcms, line.CstPis, line.CstCofins));
        Assert.Equal((0m, 0m, 0m), (line.IcmsBase, line.IcmsRate, line.IcmsValue));
        Assert.Equal((0m, 0m, 0m), (line.PisBase, line.PisRate, line.PisValue));
        Assert.Equal((0m, 0m, 0m), (line.CofinsBase, line.CofinsRate, line.CofinsValue));
        // Quantidade e preço são do Siagro: o estorno não mexe.
        Assert.Equal((1000m, 1.5m), (line.Quantity, line.UnitPrice));
    }

    [Fact]
    public void ResetSapFields_clears_SapAdopted()
    {
        var invoice = new PurchaseInvoice { CardCode = "F-SP", SapAdopted = true };

        PurchaseInvoiceSapLock.ResetSapFields(invoice);

        Assert.False(invoice.SapAdopted);
    }

    /// <summary>PATCH pela entidade rastreada: o <c>SapAdopted</c> do cliente não grava.</summary>
    [Fact]
    public async Task RestoreSapFields_keeps_SapAdopted_from_database()
    {
        var (db, key, _) = await SeedAsync();
        var tracked = await db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == key);
        tracked.SapAdopted = true;

        await Update(db).ExecuteAsync(key, tracked, "tester");

        db.Context.ChangeTracker.Clear();
        Assert.False((await LoadAsync(db, key)).SapAdopted);
    }

    [Fact]
    public void ClearSapDocument_clears_SapAdopted()
    {
        var invoice = new PurchaseInvoice { CardCode = "F-SP", SapDocEntry = 9, SapAdopted = true };

        PurchaseInvoiceSapLock.ClearSapDocument(invoice, invoice.Items);

        Assert.False(invoice.SapAdopted);
    }
}
