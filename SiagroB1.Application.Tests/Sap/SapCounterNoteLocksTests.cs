using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.CounterNoteIssueHarness;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Bloqueios com a contra-nota no SAP (GAC-1226 fatia 4, Task 12, spec §6.6): a contra-nota (Own) com <c>SapDocEntry</c>
/// não é editada, excluída, cancelada nem estornada no Siagro; o SAP é quem corrige e a sincronização acompanha. Sem
/// <c>SapDocEntry</c> continua editável e excluível.
/// </summary>
public class SapCounterNoteLocksTests
{
    private const int NoteInSap = 139138;

    public static TheoryData<NfeStatus> InSapStatuses => new() { NfeStatus.Processing, NfeStatus.Rejected, NfeStatus.Authorized };

    private static async Task<(UnitOfWork Db, Guid Key, Guid LineKey)> SeedAsync(DocumentIssuerType issuer = DocumentIssuerType.Own,
        InvoiceStatus status = InvoiceStatus.Pending, NfeStatus nfe = NfeStatus.Processing, int? docEntry = NoteInSap)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F-SP", InvoiceStatus = status, IssuerType = issuer,
            NfeStatus = nfe, SapDocEntry = docEntry, TaxDocumentKind = TaxDocumentKind.Nfe,
        };
        var line = new PurchaseInvoiceItem
            { Key = Guid.NewGuid(), ItemCode = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m };
        invoice.AddItem(line);
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return (db, invoice.Key, line.Key!.Value);
    }

    private static async Task AssertLockedAsync(Func<Task> act)
    {
        var e = await Assert.ThrowsAsync<DefaultException>(act);
        Assert.Equal(PurchaseInvoiceSapLock.CounterNoteInSapMessage, e.Message);
    }

    private static Task PatchHeaderAsync(UnitOfWork db, Guid key) => Task.Run(async () =>
    {
        var body = await db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
        body.SapDocEntry = null; // o corpo não solta a nota
        body.Comments = "alterada";
        await new PurchaseInvoicesUpdateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
            TaxTestServices.InactivePurchaseApply(db)).ExecuteAsync(key, body, "tester");
    });

    private static PurchaseInvoicesCancelService Cancel(UnitOfWork db) =>
        new(db, FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()));

    [Theory]
    [MemberData(nameof(InSapStatuses))]
    public async Task Header_patch_is_refused(NfeStatus nfe)
    {
        var (db, key, _) = await SeedAsync(nfe: nfe);

        await AssertLockedAsync(() => PatchHeaderAsync(db, key));

        db.Context.ChangeTracker.Clear();
        Assert.Equal(NoteInSap, (await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).SapDocEntry);
    }

    [Theory]
    [MemberData(nameof(InSapStatuses))]
    public async Task Line_patch_create_and_delete_are_refused(NfeStatus nfe)
    {
        var (db, key, lineKey) = await SeedAsync(nfe: nfe);
        var apply = TaxTestServices.InactivePurchaseApply(db);

        var patch = await db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == lineKey);
        patch.Quantity = 2m;
        await AssertLockedAsync(() => new PurchaseInvoicesItemsUpdateService(db, new FakeItemService(), apply)
            .ExecuteAsync(lineKey, patch, "tester"));

        db.Context.ChangeTracker.Clear();
        var added = new PurchaseInvoiceItem
            { PurchaseInvoiceKey = key, ItemCode = "MILHO", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m };
        await AssertLockedAsync(() => new PurchaseInvoicesItemsCreateService(db, new FakeItemService(), apply)
            .ExecuteAsync(added, "tester"));

        db.Context.ChangeTracker.Clear();
        await AssertLockedAsync(() => new PurchaseInvoicesItemsDeleteService(db, apply).ExecuteAsync(lineKey));
    }

    [Theory]
    [MemberData(nameof(InSapStatuses))]
    public async Task Delete_is_refused(NfeStatus nfe)
    {
        var (db, key, _) = await SeedAsync(nfe: nfe);

        await AssertLockedAsync(() => new PurchaseInvoicesDeleteService(db).ExecuteAsync(key));

        db.Context.ChangeTracker.Clear();
        Assert.True(await db.Context.PurchaseInvoices.AnyAsync(i => i.Key == key));
    }

    [Theory]
    [MemberData(nameof(InSapStatuses))]
    public async Task Cancel_is_refused(NfeStatus nfe)
    {
        var (db, key, _) = await SeedAsync(nfe: nfe);

        await AssertLockedAsync(() => Cancel(db).ExecuteAsync(key, "tester"));
    }

    [Theory]
    [MemberData(nameof(InSapStatuses))]
    public async Task Reverse_of_a_confirmed_note_is_refused(NfeStatus nfe)
    {
        var (db, key, _) = await SeedAsync(status: InvoiceStatus.Confirmed, nfe: nfe);

        await AssertLockedAsync(() => new PurchaseInvoicesReverseConfirmService(db,
            FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()))
            .ExecuteAsync(key, "tester"));
    }

    [Fact]
    public async Task Cancel_after_nfe_still_cancels_the_note()
    {
        var (db, key, _) = await SeedAsync(nfe: NfeStatus.Cancelled);

        await Cancel(db).CancelAfterNfeAsync(key, "tester");

        db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Cancelled, (await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus);
    }

    [Fact]
    public async Task Counter_note_without_sap_doc_is_still_editable_and_deletable()
    {
        var (db, key, lineKey) = await SeedAsync(nfe: NfeStatus.None, docEntry: null);

        await PatchHeaderAsync(db, key);
        db.Context.ChangeTracker.Clear();
        var patch = await db.Context.PurchaseInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == lineKey);
        patch.Quantity = 2m;
        await new PurchaseInvoicesItemsUpdateService(db, new FakeItemService(), TaxTestServices.InactivePurchaseApply(db))
            .ExecuteAsync(lineKey, patch, "tester");
        db.Context.ChangeTracker.Clear();
        await new PurchaseInvoicesDeleteService(db).ExecuteAsync(key);

        Assert.False(await db.Context.PurchaseInvoices.AnyAsync(i => i.Key == key));
    }

    [Fact]
    public async Task Third_party_with_sap_doc_is_not_affected()
    {
        var (db, key, _) = await SeedAsync(DocumentIssuerType.ThirdParty, InvoiceStatus.Confirmed, NfeStatus.None);

        // A guarda da fatia 4 não se aplica ao Terceiro: o estorno passa por ela (a nota do SAP, sem ERP aqui, segue como hoje).
        await new PurchaseInvoicesReverseConfirmService(db,
            FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()))
            .ExecuteAsync(key, "tester");

        db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Pending, (await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus);
    }

    [Fact]
    public async Task Leftover_draft_of_a_previous_attempt_is_deleted_with_the_counter_note()
    {
        var h = await CreateAsync(realClock: true);
        var create = await h.B.Log.OpenAsync(h.NoteKey, SapRequestOperation.CreateDraft, "A1B2C3D4E5F6", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await h.B.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        h.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
        h.NewRequest();

        await new PurchaseInvoicesDeleteService(h.B.Counting, h.B.Service()).ExecuteAsync(h.NoteKey, "tester");

        Assert.Equal([DraftEntry], h.Sap.DeletedDrafts);
        h.S.Db.Context.ChangeTracker.Clear();
        Assert.False(await h.S.Db.Context.PurchaseInvoices.AnyAsync(i => i.Key == h.NoteKey));
    }
}
