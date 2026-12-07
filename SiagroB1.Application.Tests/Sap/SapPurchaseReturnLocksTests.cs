using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 5 (Task 5): a devolução de compra (Own + Return + IsNfeReturn + Nfe) com <c>SapDocEntry</c> (a ORPC)
/// não é editada, excluída, cancelada nem estornada no Siagro; sem <c>SapDocEntry</c> segue editável. No Confirmar, a
/// devolução cuja origem está no SAP só confirma pela emissão da NF-e.
/// </summary>
public class SapPurchaseReturnLocksTests
{
    private const int ReturnInSap = 4521;

    public static TheoryData<NfeStatus> InSapStatuses => new() { NfeStatus.Processing, NfeStatus.Rejected, NfeStatus.Authorized };

    private static async Task<(UnitOfWork Db, Guid Key, Guid LineKey)> SeedAsync(
        InvoiceStatus status = InvoiceStatus.Pending, NfeStatus nfe = NfeStatus.Processing, int? docEntry = ReturnInSap)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F-SP", InvoiceStatus = status,
            IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Return, IsNfeReturn = true,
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
        Assert.Equal(PurchaseInvoiceSapLock.PurchaseReturnInSapMessage, e.Message);
    }

    private static Task PatchHeaderAsync(UnitOfWork db, Guid key) => Task.Run(async () =>
    {
        var body = await db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);
        body.SapDocEntry = null;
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
    public async Task Reverse_of_a_confirmed_return_is_refused(NfeStatus nfe)
    {
        var (db, key, _) = await SeedAsync(status: InvoiceStatus.Confirmed, nfe: nfe);

        await AssertLockedAsync(() => new PurchaseInvoicesReverseConfirmService(db,
            FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()))
            .ExecuteAsync(key, "tester"));
    }

    [Fact]
    public async Task Cancel_after_nfe_still_cancels_the_return()
    {
        var (db, key, _) = await SeedAsync(nfe: NfeStatus.Cancelled);

        await Cancel(db).CancelAfterNfeAsync(key, "tester");

        db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Cancelled, (await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus);
    }

    [Fact]
    public async Task Return_without_sap_doc_is_still_deletable()
    {
        // A edição de uma devolução exige a origem (saldo da devolução); aqui só se prova que a trava não age sem SapDocEntry.
        var (db, key, _) = await SeedAsync(nfe: NfeStatus.None, docEntry: null);

        await new PurchaseInvoicesDeleteService(db).ExecuteAsync(key);

        Assert.False(await db.Context.PurchaseInvoices.AnyAsync(i => i.Key == key));
    }

    // Confirmar ------------------------------------------------------------------------------------------------

    private static async Task<(CounterNoteSapScenario S, Guid ReturnKey)> ConfirmScenarioAsync(int? originDocEntry,
        bool standalone = false)
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var origin = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == s.ProducerKey);
        origin.SapDocEntry = originDocEntry;
        var ret = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = origin.CardCode, InvoiceStatus = InvoiceStatus.Pending,
            IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Return, IsNfeReturn = true,
            TaxDocumentKind = TaxDocumentKind.Nfe, PurchaseInvoiceOriginKey = origin.Key, NfeStatus = NfeStatus.None,
            IssueDate = new DateTime(2026, 12, 1), PostingDate = new DateTime(2026, 12, 1),
        };
        ret.AddItem(new PurchaseInvoiceItem
            { Key = Guid.NewGuid(), ItemCode = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m });
        s.Db.Context.PurchaseInvoices.Add(ret);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return (s, ret.Key);
    }

    private static Task ConfirmAsync(CounterNoteSapScenario s, Guid key, string erp = "SAPB1", bool afterNfe = false)
    {
        var confirm = TaxTestServices.PurchaseConfirm(s.Db, erp, PurchaseNfeTestSeed.Partners(),
            issuanceGate: TaxTestServices.IssuanceGate(s.Db, erp));
        return afterNfe ? confirm.ConfirmAfterNfeAsync(key, "tester") : confirm.ExecuteAsync(key, "tester");
    }

    [Fact]
    public async Task Confirm_of_a_return_whose_origin_is_in_sap_without_authorized_nfe_is_refused()
    {
        var (s, key) = await ConfirmScenarioAsync(originDocEntry: 777);

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmAsync(s, key));

        Assert.Equal(PurchaseInvoicesConfirmService.SapCounterNoteIssueFirstMessage, e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Confirm_of_a_return_in_sapb1_with_an_inactive_branch_confirms_as_before()
    {
        var (s, key) = await ConfirmScenarioAsync(originDocEntry: 777);
        (await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01")).IssuesNfe = false;
        await s.Db.SaveChangesAsync();

        await ConfirmAsync(s, key);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Confirm_after_nfe_guard_does_not_block_an_authorized_return()
    {
        var (s, key) = await ConfirmScenarioAsync(originDocEntry: 777);
        var ret = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == key);
        ret.NfeStatus = NfeStatus.Authorized;
        await s.Db.SaveChangesAsync();

        await ConfirmAsync(s, key, afterNfe: true);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Confirm_of_a_return_whose_origin_has_no_sap_doc_confirms_as_before()
    {
        var (s, key) = await ConfirmScenarioAsync(originDocEntry: null);

        await ConfirmAsync(s, key);

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }

    [Fact]
    public async Task Confirm_of_a_return_in_standalone_confirms_as_before()
    {
        var (s, key) = await ConfirmScenarioAsync(originDocEntry: 777);
        (await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01")).IssuesNfe = false;
        await s.Db.SaveChangesAsync();

        await ConfirmAsync(s, key, erp: "STANDALONE");

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync(key)).InvoiceStatus);
    }
}
