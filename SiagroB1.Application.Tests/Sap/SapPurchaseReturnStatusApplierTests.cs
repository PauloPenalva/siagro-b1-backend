using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Situação da NF-e da devolução de compra emitida pelo SAP (GAC-1226 fatia 5, Task 8, spec §6.5): o aplicador da
/// contra-nota (<see cref="SapCounterNoteStatusApplier"/>) com a ORPC e a fonte fiscal da nota de crédito de fornecedor.
/// A devolução já está no SAP (ORPC 140010, NF 26 série 1), Pendente com a NF-e em processamento; a trava
/// <c>nfe:{Key}</c> é tomada pelo teste (como a rodada) e NÃO é reentrante.
/// </summary>
public sealed class SapPurchaseReturnStatusApplierTests
{
    private const int ReturnDocEntry = 140010;
    private const int ReturnSerial = 26;
    private const string Protocol = "135260011017999";
    private const string AuthorizedText = "Cód. 100 - Autorizado o uso da NF-e";
    private static readonly string AccessKey = SapPurchaseInvoiceTestData.Key("12345678000195", "1", "26");
    private static readonly DateTime AuthorizedOn = new(2026, 12, 3, 9, 30, 0);

    private sealed class Harness(PurchaseReturnSapScenario s, Guid key)
    {
        public PurchaseReturnSapScenario S { get; } = s;
        public PurchaseInvoiceSapScenario B => S.CounterNote.Base;
        public Guid Key { get; } = key;
        public FakeSapFiscalDocumentSource Fiscal { get; } = new();

        public SapCounterNoteStatusApplier Applier()
        {
            var db = S.Db;
            var erp = new SapPurchaseInvoicePostService(db, TaxTestServices.IssuanceGate(db, "SAPB1"), B.Sap, B.Log, B.Options,
                new SapPurchaseInvoiceReader(S.SapDb), PurchaseNfeTestSeed.Partners(), B.Lock, B.Clock,
                NullLogger<SapPurchaseInvoicePostService>.Instance, new SapInvoiceDraftKeyLookup(S.SapDb));
            var confirm = TaxTestServices.PurchaseConfirm(db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: erp,
                issuanceGate: TaxTestServices.IssuanceGate(db, "SAPB1"));
            var handler = new PurchaseInvoiceNfeResultHandler(db, confirm, NullLogger<PurchaseInvoiceNfeResultHandler>.Instance);
            var cancel = new PurchaseInvoicesCancelService(db,
                FinancialDocumentTestServices.OtherPurchase(db, null, "SAPB1", new FakeBusinessPartnerService()), erp: erp);
            return new SapCounterNoteStatusApplier(db, new SapPurchaseInvoiceReader(S.SapDb), Fiscal, B.Log, handler, cancel,
                B.Clock, NullLogger<SapCounterNoteStatusApplier>.Instance);
        }

        /// <summary>Como a rodada: toma <c>nfe:{Key}</c> uma vez e aplica com ela tomada.</summary>
        public async Task ApplyAsync()
        {
            B.Lock.NonReentrant = true;
            S.Db.Context.ChangeTracker.Clear();
            await using (await B.Lock.AcquireEmissionLockAsync(Key))
                await Applier().ApplyAsync(await S.LoadAsync(Key), heldLock: true);
            S.Db.Context.ChangeTracker.Clear();
        }

        public Task<PurchaseInvoice> ReturnAsync() => S.LoadAsync(Key);

        public void Answer(SapFiscalDocumentInfo info) => Fiscal.PurchaseCreditNoteInfos[ReturnDocEntry] = info;

        public async Task CancelInSapAsync(DateTime? updateDate)
        {
            var orpc = await S.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == ReturnDocEntry);
            orpc.Canceled = "Y";
            orpc.UpdateDate = updateDate;
            await S.SapDb.SaveChangesAsync();
        }
    }

    private static async Task<Harness> SeedAsync(NfeStatus nfe = NfeStatus.Processing,
        InvoiceStatus status = InvoiceStatus.Pending)
    {
        var s = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await s.LoadAsync(s.ThirdPartyKey);
        var created = await s.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester");
        s.Db.Context.ChangeTracker.Clear();

        await s.UpdateAsync(created.Key, r =>
        {
            r.SapDocEntry = ReturnDocEntry;
            r.SapDocNum = ReturnDocEntry;
            r.TaxDocumentNumber = SapTaxDocumentFormat.Number(ReturnSerial);
            r.TaxDocumentSeries = SapTaxDocumentFormat.Series("1");
            r.NfeStatus = nfe;
            r.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
            r.InvoiceStatus = status;
            r.SapWithholdingCodes = "E009";
            r.SapWithheldAmount = 0.06m;
            if (nfe == NfeStatus.Authorized)
            {
                r.ChaveNFe = AccessKey;
                r.NfeProtocol = Protocol;
                r.NfeAuthorizedAt = new DateTime(2026, 12, 2, 10, 0, 0);
                r.NfeStatusReason = AuthorizedText;
            }
        });

        var at = s.CounterNote.Base.Clock.GetLocalNow().DateTime.AddHours(-1);
        s.Db.Context.SapDocumentRequests.AddRange(
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseReturn, DocumentKey = created.Key,
                Operation = SapRequestOperation.CreateDraft, Reference = "R0A1B2C3D4E5", Status = SapRequestStatus.Succeeded,
                SapDraftEntry = 131900, CreatedBy = "tester", CreatedAt = at, UpdatedAt = at,
            },
            new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.PurchaseReturn, DocumentKey = created.Key,
                Operation = SapRequestOperation.ConvertDraft, Reference = "R0A1B2C3D4E5", Status = SapRequestStatus.Succeeded,
                SapDraftEntry = 131900, SapDocEntry = ReturnDocEntry, CreatedBy = "tester", CreatedAt = at.AddSeconds(1),
                UpdatedAt = at.AddSeconds(1),
            });
        await s.Db.Context.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await s.AddSapReturnAsync(ReturnDocEntry, 40m);
        var orpc = await s.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == ReturnDocEntry);
        orpc.Serial = ReturnSerial;
        orpc.SeriesStr = "1";
        orpc.Model = SapPurchaseInvoiceReader.NfeModel;
        await s.SapDb.SaveChangesAsync();
        return new Harness(s, created.Key);
    }

    private static SapFiscalDocumentInfo Authorized(string? accessKey = null) =>
        new(ReturnDocEntry, accessKey ?? AccessKey, true, false, Protocol, StatusReason: AuthorizedText, AuthorizedAt: AuthorizedOn,
            CompanyScoped: true);

    private static SapFiscalDocumentInfo Rejected(string reason) =>
        new(ReturnDocEntry, AccessKey, false, false, null, Rejected: true, StatusReason: reason, CompanyScoped: true);

    private static SapFiscalDocumentInfo CancelledInAddon() =>
        new(ReturnDocEntry, AccessKey, false, true, Protocol, AuthorizedAt: AuthorizedOn, CompanyScoped: true);

    [Fact]
    public async Task Authorized_return_fills_the_nfe_and_confirms_without_taking_the_lock_twice()
    {
        var h = await SeedAsync();
        h.Answer(Authorized());

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Equal((AccessKey, Protocol, AuthorizedOn), (saved.ChaveNFe, saved.NfeProtocol, saved.NfeAuthorizedAt));
        Assert.Null(saved.NfeConfirmationError);
        Assert.Equal((0, 0), (h.B.Lock.ReentrantRefusals, h.B.Lock.LocksHeld));
        Assert.Equal((1, 0), (h.Fiscal.PurchaseCreditNoteCalls, h.Fiscal.PurchaseInvoiceCalls));
    }

    [Fact]
    public async Task Refused_confirmation_keeps_authorized_pending_with_the_error()
    {
        var h = await SeedAsync();
        var note = await h.ReturnAsync();
        var date = FiscalStockPeriodGuard.StockDate(note)!.Value;
        var context = h.S.Db.Context;
        context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = note.BranchCode!, Year = date.Year, Month = date.Month, Status = FiscalStockPeriodStatus.Closed });
        foreach (var line in await context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == note.Key).ToListAsync())
            line.MovesFiscalInventory = true;
        await h.S.Db.SaveChangesAsync();
        h.Answer(Authorized());

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.Authorized), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.False(string.IsNullOrWhiteSpace(saved.NfeConfirmationError));
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    [Fact]
    public async Task Rejected_return_records_the_reason()
    {
        var h = await SeedAsync();
        h.Answer(Rejected("Rejeição 539: duplicidade"));

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.Rejected, "Rejeição 539: duplicidade"), (saved.NfeStatus, saved.NfeStatusReason));
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Rejected_return_cancelled_in_sap_goes_back_to_clean_pending_and_closes_the_cycle()
    {
        var h = await SeedAsync(NfeStatus.Rejected);
        await h.CancelInSapAsync(new DateTime(2026, 12, 3));

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal("A devolução foi cancelada no SAP em 03/12/2026.", saved.SapPendingReason);
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SapCounterNoteStatusApplier.ReturnCancelledInSapMessage,
            new DateTime(2026, 12, 3)), saved.SapPendingReason);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Null(saved.TaxDocumentSeries);
        Assert.Null(saved.SapWithheldAmount);
        Assert.Null(saved.SapWithholdingCodes);
        Assert.NotEqual(NfeStatus.Rejected, saved.NfeStatus);
        // Ciclo fechado no tipo da devolução: a sonda da próxima emissão não acha tentativa anterior.
        Assert.Null(await h.B.Log.LastOpenCreateAsync(h.Key, SapRequestDocumentType.PurchaseReturn));
        Assert.Empty(await h.S.Db.Context.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentKey == h.Key && r.DocumentType == SapRequestDocumentType.PurchaseInvoice).ToListAsync());
    }

    [Fact]
    public async Task Authorized_return_cancelled_outside_cancels_the_document()
    {
        var h = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        h.Answer(CancelledInAddon());

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((NfeStatus.Cancelled, InvoiceStatus.Cancelled), (saved.NfeStatus, saved.InvoiceStatus));
        Assert.Equal(0, h.B.Lock.ReentrantRefusals);
    }

    [Fact]
    public async Task Source_without_purchase_credit_notes_warns_once()
    {
        var h = await SeedAsync();
        h.Fiscal.KnowsPurchaseCreditNotes = false;

        await h.ApplyAsync();
        var first = await h.ReturnAsync();
        await h.ApplyAsync();
        var second = await h.ReturnAsync();

        Assert.Equal(SapCounterNoteStatusApplier.ReturnStatusUnavailableMessage, first.SapPendingReason);
        Assert.Equal(first.SapPendingAt, second.SapPendingAt);
        Assert.Equal(NfeStatus.Processing, second.NfeStatus);
        Assert.Equal(0, h.Fiscal.PurchaseCreditNoteCalls);
    }

    [Fact]
    public async Task Addon_line_of_another_key_is_ignored()
    {
        var h = await SeedAsync();
        h.Answer(Authorized(SapPurchaseInvoiceTestData.Key("12345678000195", "1", "999")));

        await h.ApplyAsync();

        var saved = await h.ReturnAsync();
        Assert.Equal((InvoiceStatus.Pending, NfeStatus.Processing), (saved.InvoiceStatus, saved.NfeStatus));
        Assert.Null(saved.ChaveNFe);
    }

    /// <summary>Revisão final, item 1: a ORPC sumida avisa com o texto da devolução (nunca "nota de entrada") e sai quando volta.</summary>
    [Fact]
    public async Task Missing_orpc_warns_with_the_return_text_and_the_warning_leaves_when_found_again()
    {
        var h = await SeedAsync();
        var orpc = await h.S.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == ReturnDocEntry);
        orpc.CardCode = "OUTRO";
        await h.S.SapDb.SaveChangesAsync();

        await h.ApplyAsync();
        var warned = await h.ReturnAsync();

        Assert.Equal("A devolução 140010 não foi localizada no SAP: confira no SAP.", warned.SapPendingReason);
        Assert.Equal(string.Format(SapPurchaseInvoiceSyncService.ReturnNotFoundMessage, ReturnDocEntry), warned.SapPendingReason);

        orpc.CardCode = PurchaseReturnSapScenario.Cerealist;
        await h.S.SapDb.SaveChangesAsync();
        await h.ApplyAsync();

        Assert.Null((await h.ReturnAsync()).SapPendingReason);
    }
}
