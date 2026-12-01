using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Nfe;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using static SiagroB1.Application.Tests.Accounting.Postings.AccountingPostingServiceTests;

namespace SiagroB1.Application.Tests.Accounting.Postings;

/// <summary>
/// Contabilização da devolução de venda marcada para nota (GAC-1226; decisão do cliente em 30/11/2026): o 610/620 só
/// nasce quando a nota existe — NF-e própria autorizada ou nota do cliente informada —, pela data da nota. A devolução
/// confirmada sem nota não aparece no contábil; o estorno (630/635) só existe se algo foi lançado.
/// </summary>
public class SalesReturnPostingTests
{
    private const string InformedKey = "35261111735975000265550010001982381138560012";

    private sealed class FixedClock(DateTime today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(today.Date.AddHours(15), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    internal static async Task SeedAccountingAsync(IUnitOfWork db, bool brokenLp610 = false)
    {
        db.Context.LedgerAccounts.AddRange(
            new LedgerAccount { Code = "1.1.02", Name = "Clientes", Type = LedgerAccountType.Asset },
            new LedgerAccount { Code = "3.1.01", Name = "Receita", Type = LedgerAccountType.Revenue },
            new LedgerAccount { Code = "3.2.01", Name = "ICMS s/ vendas", Type = LedgerAccountType.Expense },
            new LedgerAccount { Code = "2.1.05", Name = "ICMS a recolher", Type = LedgerAccountType.Liability });
        db.Context.AccountingSettings.Add(new AccountingSettings { CutoverDate = new DateTime(2026, 1, 1), UpdatedBy = "t" });
        db.Context.StandardPostings.AddRange(
            brokenLp610
                ? Lp("610", Seq("001", "Line.LedgerAccount", null, "Fixed", "1.1.02", "Line.GrandTotal", "Devolução NF {DocNumber}"))
                : Lp("610", Seq("001", "Fixed", "3.1.01", "Fixed", "1.1.02", "Line.GrandTotal", "Devolução NF {DocNumber}")),
            Lp("620", Seq("001", "Fixed", "2.1.05", "Fixed", "3.2.01", "Document.GrandTotal", "Total NF {DocNumber}")),
            Lp("630", Seq("001", "Fixed", "1.1.02", "Fixed", "3.1.01", "Line.GrandTotal", "Estorno NF {DocNumber}")));
        await db.SaveChangesAsync();
    }

    private static SalesInvoicesConfirmService Confirm(IUnitOfWork db) => new(db,
        new SalesShipmentReleasesRecalculateShippedService(db.Context),
        new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
        new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
        new SalesInvoicesUsageGuardService(new UsageService(db, NullLogger<UsageService>.Instance)),
        new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
        new FakeStringLocalizer<Resource>(),
        TaxTestServices.Gate(db, "STANDALONE"),
        accounting: Service(db));

    private static SalesInvoiceNfeResultHandler Handler(UnitOfWork db) =>
        new(db, Confirm(db), NullLogger<SalesInvoiceNfeResultHandler>.Instance, accounting: Service(db));

    private static SalesInvoicesNfeIssueService Issue(UnitOfWork db, FakeNfeSefazClient sefaz)
    {
        var config = NfeTestSeed.Config();
        var options = new NfeOptions(config);
        return new SalesInvoicesNfeIssueService(
            db, new TaxCalculationGate(db, config), new NfeReadinessValidator(db, options),
            new BranchNfeSettingsService(db, options, sefaz), new FakeNfeNumberReservationService(), sefaz,
            Handler(db), options, NullLogger<SalesInvoicesNfeIssueService>.Instance, NfeTestSeed.Clock,
            NfeIssueInputAssembler.BrasiliaZone);
    }

    private static FakeNfeSefazClient AuthorizingSefaz()
    {
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(key => FakeNfeSefazClient.Authorized(key));
        return sefaz;
    }

    private static SalesReturnInformTaxDocumentService Inform(UnitOfWork db) =>
        new(db, new NullSalesReturnErpTaxDocument(), new FakeBusinessPartnerService(), new FixedClock(new DateTime(2026, 11, 20)),
            accounting: Service(db));

    private static SalesInvoicesCancelService Cancel(UnitOfWork db) => new(db,
        new SalesShipmentReleasesRecalculateShippedService(db.Context),
        new SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesCancelService>.Instance,
        accounting: Service(db));

    private static async Task<(UnitOfWork Db, Guid ReturnKey)> ReturnAsync(bool confirm = true, bool brokenLp610 = false)
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await SeedAccountingAsync(s.Sale.Db, brokenLp610);
        if (confirm)
            await Confirm(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        return (s.Sale.Db, created.Key);
    }

    private static Task<List<JournalEntry>> EntriesAsync(IUnitOfWork db, Guid key) =>
        db.Context.JournalEntries.AsNoTracking().Include(e => e.Lines)
            .Where(e => e.SourceDocumentKey == key.ToString()).OrderBy(e => e.DocEntry).ToListAsync();

    [Fact]
    public async Task Confirming_a_return_waiting_for_its_note_posts_nothing()
    {
        var (db, key) = await ReturnAsync();

        Assert.Empty(await EntriesAsync(db, key));
    }

    [Fact]
    public async Task Authorizing_the_nfe_of_a_confirmed_return_posts_once_on_the_nfe_date()
    {
        var (db, key) = await ReturnAsync();

        await Issue(db, AuthorizingSefaz()).ExecuteAsync(key, "tester");

        // Retorno repetido pela consulta (a NF-e já autorizada): não lança de novo.
        db.Context.ChangeTracker.Clear();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == key);
        var signed = await new SalesInvoiceNfeStore(db).SignedXmlsAsync(key);
        await Handler(db).ApplyConsultAsync(invoice, signed,
            FakeNfeSefazClient.Authorized(invoice.ChaveNFe!, digVal: SiagroB1.Fiscal.Nfe.NfeProcComposer.SignedDigest(signed[0])), "tester");

        var entries = await EntriesAsync(db, key);
        Assert.Equal(["610", "620"], entries.Select(e => e.StandardPostingCode));
        Assert.All(entries, e => Assert.Equal(new DateTime(2026, 10, 2), e.PostingDate));
        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized, (string?)null),
            (saved.InvoiceStatus!.Value, saved.NfeStatus, saved.NfeConfirmationError));
    }

    [Fact]
    public async Task Return_transmitted_while_pending_posts_once_when_the_authorization_confirms_it()
    {
        var (db, key) = await ReturnAsync(confirm: false);

        await Issue(db, AuthorizingSefaz()).ExecuteAsync(key, "tester");

        var entries = await EntriesAsync(db, key);
        Assert.Equal(["610", "620"], entries.Select(e => e.StandardPostingCode));
        Assert.All(entries, e => Assert.Equal(new DateTime(2026, 10, 2), e.PostingDate));
    }

    [Fact]
    public async Task Posting_failure_after_authorization_is_recorded_and_completed_later()
    {
        var (db, key) = await ReturnAsync(brokenLp610: true);

        await Issue(db, AuthorizingSefaz()).ExecuteAsync(key, "tester");

        var failed = await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
        Assert.Equal(NfeStatus.Authorized, failed.NfeStatus);
        Assert.Contains("LP 610", failed.NfeConfirmationError);
        Assert.Empty(await EntriesAsync(db, key));

        db.Context.ChangeTracker.Clear();
        var lp = await db.Context.StandardPostings.Include(p => p.Lines).SingleAsync(p => p.Code == "610");
        lp.Lines.Single().DebitAccountSource = "Fixed";
        lp.Lines.Single().DebitAccountCode = "3.1.01";
        await db.SaveChangesAsync();

        await new SalesInvoicesNfeCompleteConfirmationService(db, Handler(db)).ExecuteAsync(key, "tester");

        Assert.Equal(["610", "620"], (await EntriesAsync(db, key)).Select(e => e.StandardPostingCode));
        Assert.Null((await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).NfeConfirmationError);
    }

    [Fact]
    public async Task Informing_the_customer_note_posts_on_its_issue_date_and_removing_it_reverses()
    {
        var (db, key) = await ReturnAsync();

        await Inform(db).InformAsync(new InformTaxDocumentRequest(key, "198238", "1", InformedKey, new DateTime(2026, 11, 10)), "tester");

        var posted = await EntriesAsync(db, key);
        Assert.Equal(["610", "620"], posted.Select(e => e.StandardPostingCode));
        Assert.All(posted, e => Assert.Equal(new DateTime(2026, 11, 10), e.PostingDate));

        db.Context.ChangeTracker.Clear();
        await Inform(db).RemoveAsync(key, "tester");

        var after = await EntriesAsync(db, key);
        Assert.Equal(["610", "620", "630", "620"], after.Select(e => e.StandardPostingCode));
        Assert.All(after.Take(2), e => Assert.NotNull(e.ReversedByDocEntry));
    }

    [Fact]
    public async Task Completing_a_confirmed_return_without_a_failed_posting_is_refused_with_both_cases_in_the_message()
    {
        var (db, key) = await ReturnAsync();
        await Issue(db, AuthorizingSefaz()).ExecuteAsync(key, "tester");

        var ex = await Assert.ThrowsAsync<SiagroB1.Domain.Exceptions.DefaultException>(() =>
            new SalesInvoicesNfeCompleteConfirmationService(db, Handler(db)).ExecuteAsync(key, "tester"));

        Assert.Equal(
            "Só documento com NF-e autorizada ainda Pendente, ou devolução Confirmada com a contabilização da NF-e por " +
            "concluir, tem confirmação a concluir.", ex.Message);
    }

    [Fact]
    public async Task Informing_and_removing_twice_leaves_at_most_one_live_posting_each_reversed_once()
    {
        var (db, key) = await ReturnAsync();
        var request = new InformTaxDocumentRequest(key, "198238", "1", InformedKey, new DateTime(2026, 11, 10));

        for (var round = 0; round < 2; round++)
        {
            db.Context.ChangeTracker.Clear();
            await Inform(db).InformAsync(request, "tester");
            var live = (await EntriesAsync(db, key))
                .Where(e => e.ReversalOfDocEntry == null && e.ReversedByDocEntry == null).ToList();
            Assert.Equal(["610", "620"], live.Select(e => e.StandardPostingCode));

            db.Context.ChangeTracker.Clear();
            await Inform(db).RemoveAsync(key, "tester");
        }

        var entries = await EntriesAsync(db, key);
        Assert.Equal(["610", "620", "630", "620", "610", "620", "630", "620"], entries.Select(e => e.StandardPostingCode));
        var originals = entries.Where(e => e.ReversalOfDocEntry == null).ToList();
        Assert.Equal(4, originals.Count);
        Assert.All(originals, o => Assert.Single(entries, r => r.ReversalOfDocEntry == o.DocEntry));
    }

    /// <summary>
    /// Fluxo novo: confirmada, NF-e autorizada (610/620) e depois cancelada na SEFAZ. O documento é cancelado (2b) e o
    /// estorno sai uma vez só.
    /// </summary>
    [Fact]
    public async Task Cancelling_the_authorized_nfe_of_a_confirmed_return_cancels_it_and_reverses_once()
    {
        var (db, key) = await ReturnAsync();
        await Issue(db, AuthorizingSefaz()).ExecuteAsync(key, "tester");
        db.Context.ChangeTracker.Clear();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == key);
        var handler = new SalesInvoiceNfeCancellationHandler(db, Cancel(db), NullLogger<SalesInvoiceNfeCancellationHandler>.Instance);

        await handler.ApplyRegisteredAsync(invoice, FakeNfeSefazClient.CancellationRegistered(invoice.ChaveNFe!), "Erro de digitação", "tester");
        db.Context.ChangeTracker.Clear();

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
        Assert.Equal((InvoiceStatus.Cancelled, NfeStatus.Cancelled, (string?)null),
            (saved.InvoiceStatus!.Value, saved.NfeStatus, saved.NfeCancellationError));
        var entries = await EntriesAsync(db, key);
        Assert.Equal(["610", "620", "630", "620"], entries.Select(e => e.StandardPostingCode));
        Assert.All(entries.Take(2), e => Assert.NotNull(e.ReversedByDocEntry));
    }

    [Fact]
    public async Task Cancelling_a_return_that_never_had_a_note_posts_nothing()
    {
        var (db, key) = await ReturnAsync();

        await Cancel(db).ExecuteAsync(key, "tester");

        Assert.Equal(InvoiceStatus.Cancelled,
            (await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus);
        Assert.Empty(await EntriesAsync(db, key));
    }
}
