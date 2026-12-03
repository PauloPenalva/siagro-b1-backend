using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>GAC-1226 fatia 4: retenção (SAP) da contra-nota — normalização e travas no Create/Update.</summary>
public class PurchaseInvoiceSapWithholdingTests
{
    [Fact]
    public void Normalize_trims_uppercases_dedups_and_sorts() =>
        Assert.Equal("E008,E009,E010", PurchaseInvoiceSapWithholding.Normalize(" e009, E008 ,e010,E008"));

    [Fact]
    public void Normalize_accepts_none_alone() => Assert.Equal("NONE", PurchaseInvoiceSapWithholding.Normalize("none"));

    [Fact]
    public void Normalize_refuses_none_with_another_code()
    {
        var e = Assert.Throws<DefaultException>(() => PurchaseInvoiceSapWithholding.Normalize("NONE,E009"));
        Assert.Equal(PurchaseInvoiceSapWithholding.InvalidMessage, e.Message);
    }

    [Fact]
    public void Normalize_blank_is_null() => Assert.Null(PurchaseInvoiceSapWithholding.Normalize("  "));

    [Fact]
    public void Normalize_refuses_a_code_longer_than_four() =>
        Assert.Throws<DefaultException>(() => PurchaseInvoiceSapWithholding.Normalize("E0090"));

    [Fact]
    public void Helpers_read_the_stored_value()
    {
        Assert.True(PurchaseInvoiceSapWithholding.IsChosen("NONE"));
        Assert.False(PurchaseInvoiceSapWithholding.IsChosen(null));
        Assert.True(PurchaseInvoiceSapWithholding.IsNone("NONE"));
        Assert.Empty(PurchaseInvoiceSapWithholding.Codes("NONE"));
        Assert.Empty(PurchaseInvoiceSapWithholding.Codes(null));
        Assert.Equal(["E008", "E009"], PurchaseInvoiceSapWithholding.Codes("E008,E009"));
    }

    private static async Task<PurchaseInvoice> CreateAsync(UnitOfWork db, bool counterNote)
    {
        var invoice = new PurchaseInvoice { CardCode = "F-SP", SapWithholdingCodes = "E009", SapWithheldAmount = 5m };
        invoice.AddItem(new PurchaseInvoiceItem { UnitOfMeasureCode = "KG", ItemCode = "TRIGO", Quantity = 1m, UnitPrice = 1m });
        await new PurchaseInvoicesCreateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
            TaxTestServices.InactivePurchaseApply(db), new FakeDocNumberSequenceService())
            .ExecuteAsync(invoice, "tester", counterNote: counterNote);
        return await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == invoice.Key);
    }

    [Fact]
    public async Task Create_common_clears_codes_and_amount()
    {
        var saved = await CreateAsync(TestDb.CreateUnitOfWork(), counterNote: false);

        Assert.Null(saved.SapWithholdingCodes);
        Assert.Null(saved.SapWithheldAmount);
    }

    [Fact]
    public async Task Create_counter_note_keeps_codes_and_clears_amount()
    {
        var saved = await CreateAsync(TestDb.CreateUnitOfWork(), counterNote: true);

        Assert.Equal("E009", saved.SapWithholdingCodes);
        Assert.Null(saved.SapWithheldAmount);
    }

    private static async Task<(UnitOfWork Db, Guid Key)> SeedAsync(int? docEntry, InvoiceStatus status = InvoiceStatus.Pending)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F-SP", InvoiceStatus = status, IssuerType = DocumentIssuerType.ThirdParty,
            SapDocEntry = docEntry, SapWithholdingCodes = "E001", SapWithheldAmount = 7m,
        };
        invoice.AddItem(new PurchaseInvoiceItem { Key = Guid.NewGuid(), ItemCode = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m });
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return (db, invoice.Key);
    }

    private static async Task<PurchaseInvoice> UpdateAsync(UnitOfWork db, Guid key, string? codes)
    {
        var body = await db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
        body.SapWithholdingCodes = codes;
        body.SapWithheldAmount = 99m;
        await new PurchaseInvoicesUpdateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
            TaxTestServices.InactivePurchaseApply(db)).ExecuteAsync(key, body, "tester");
        db.Context.ChangeTracker.Clear();
        return await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    [Fact]
    public async Task Update_pending_without_sap_doc_stores_the_normalized_codes()
    {
        var (db, key) = await SeedAsync(docEntry: null);

        var saved = await UpdateAsync(db, key, "e009, E008");

        Assert.Equal("E008,E009", saved.SapWithholdingCodes);
        Assert.Equal(7m, saved.SapWithheldAmount);
    }

    [Fact]
    public async Task Update_with_sap_doc_restores_the_stored_codes()
    {
        var (db, key) = await SeedAsync(docEntry: 12);

        var saved = await UpdateAsync(db, key, "E008");

        Assert.Equal("E001", saved.SapWithholdingCodes);
        Assert.Equal(7m, saved.SapWithheldAmount);
    }
}
