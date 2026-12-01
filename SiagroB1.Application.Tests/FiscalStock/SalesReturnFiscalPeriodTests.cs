using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalStock;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Nfe;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Tests.FiscalStock;

/// <summary>
/// Mês fechado do estoque fiscal × devolução de venda marcada para nota (GAC-1226, spec 2026-11-30 §6.6): o efeito fiscal
/// da devolução é o da NOTA. Confirmar sem nota não esbarra no mês fechado da confirmação (não há efeito fiscal); a
/// transmissão confere o mês de hoje (a data da NF-e); a nota informada confere o mês da data de emissão informada.
/// </summary>
public class SalesReturnFiscalPeriodTests
{
    private static string ClosedMessage(string month, string firstOpen) =>
        $"O estoque fiscal de {month} da filial 01 está fechado. Use uma data de entrada no estoque a partir de {firstOpen} ou peça a reabertura do mês.";

    private static async Task CloseAsync(IUnitOfWork db, int year, int month)
    {
        db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = year, Month = month, Status = FiscalStockPeriodStatus.Closed });
        await db.SaveChangesAsync();
    }

    private static async Task<(UnitOfWork Db, SalesInvoice Return)> SeedReturnAsync(Action<SalesInvoice> adjust)
    {
        var db = TestDb.CreateUnitOfWork();
        var ret = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C0001", InvoiceNumber = "D1",
            InvoiceDate = new DateTime(2026, 9, 28), InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceType = SalesInvoiceType.Return, IsNfeReturn = true,
        };
        ret.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "SC", Quantity = 1m, UnitPrice = 1m, MovesFiscalInventory = true,
        });
        adjust(ret);
        db.Context.SalesInvoices.Add(ret);
        await db.SaveChangesAsync();
        await CloseAsync(db, 2026, 9);
        return (db, ret);
    }

    [Theory]
    [InlineData(NfeStatus.None)]
    [InlineData(NfeStatus.Rejected)]
    public async Task Return_without_note_has_no_fiscal_stock_effect_in_the_closed_month(NfeStatus nfe)
    {
        var (db, ret) = await SeedReturnAsync(r => r.NfeStatus = nfe);

        await new FiscalStockPeriodGuard(db).EnsureOpenAsync(ret);
    }

    [Fact]
    public async Task Informed_note_counts_on_its_issue_date()
    {
        var (closed, inClosed) = await SeedReturnAsync(r =>
        {
            r.InvoiceDate = new DateTime(2026, 10, 1);
            r.TaxDocumentIssuedByThirdParty = true;
            r.TaxDocumentIssueDate = new DateTime(2026, 9, 30);
        });
        var (open, inOpen) = await SeedReturnAsync(r =>
        {
            r.TaxDocumentIssuedByThirdParty = true;
            r.TaxDocumentIssueDate = new DateTime(2026, 10, 1);
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => new FiscalStockPeriodGuard(closed).EnsureOpenAsync(inClosed));
        Assert.Equal(ClosedMessage("09/2026", "01/10/2026"), ex.Message);
        await new FiscalStockPeriodGuard(open).EnsureOpenAsync(inOpen);
    }

    [Fact]
    public async Task Issued_nfe_counts_on_its_authorization_date()
    {
        var (db, ret) = await SeedReturnAsync(r =>
        {
            r.NfeStatus = NfeStatus.Authorized;
            r.NfeAuthorizedAt = new DateTime(2026, 10, 1, 8, 0, 0);
        });

        await new FiscalStockPeriodGuard(db).EnsureOpenAsync(ret);
    }

    [Fact]
    public async Task Closing_the_month_is_not_blocked_by_a_return_waiting_for_its_note()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.FiscalInventoryOpeningBalances.Add(new FiscalInventoryOpeningBalance
        {
            Key = Guid.NewGuid(), BranchCode = "01", ItemCode = "SOJA", ItemName = "SOJA", BalanceDate = new DateTime(2026, 9, 1),
            Quantity = 10m, TotalValue = 100m, UnitOfMeasureCode = "SC",
        });
        var ret = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C0001", InvoiceNumber = "D1",
            InvoiceDate = new DateTime(2026, 9, 28), InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceType = SalesInvoiceType.Return, IsNfeReturn = true, NfeStatus = NfeStatus.Rejected,
        };
        ret.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "SC", Quantity = 1m, UnitPrice = 1m, MovesFiscalInventory = true,
            Cfop = "1202",
        });
        db.Context.SalesInvoices.Add(ret);
        await db.SaveChangesAsync();

        var period = await new FiscalStockPeriodsService(db).CloseAsync("01", 2026, 9, "paulo");

        Assert.Equal(FiscalStockPeriodStatus.Closed, period.Status);
    }

    /// <summary>
    /// NF-e da devolução em processamento (T6 F1): a autorização grava a data dela, que pode cair no mês em fechamento —
    /// fechar agora deixaria a devolução entrar num mês fechado. Vale para a confirmada neste mês ou antes.
    /// </summary>
    [Theory]
    [InlineData(9, 28)]
    [InlineData(8, 20)]
    public async Task Closing_the_month_is_refused_while_a_return_nfe_is_processing(int month, int day)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.FiscalInventoryOpeningBalances.Add(new FiscalInventoryOpeningBalance
        {
            Key = Guid.NewGuid(), BranchCode = "01", ItemCode = "SOJA", ItemName = "SOJA", BalanceDate = new DateTime(2026, 9, 1),
            Quantity = 10m, TotalValue = 100m, UnitOfMeasureCode = "SC",
        });
        var ret = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C0001", InvoiceNumber = "D1",
            InvoiceDate = new DateTime(2026, month, day), InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceType = SalesInvoiceType.Return, IsNfeReturn = true, NfeStatus = NfeStatus.Processing,
        };
        ret.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "SC", Quantity = 1m, UnitPrice = 1m, MovesFiscalInventory = true,
            Cfop = "1202",
        });
        db.Context.SalesInvoices.Add(ret);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => new FiscalStockPeriodsService(db).CloseAsync("01", 2026, 9, "paulo"));

        Assert.Equal("Há NF-e confirmadas ainda não autorizadas no mês: D1. Transmita ou cancele antes de fechar.", ex.Message);
    }

    // ---- nota informada ----

    private sealed class FixedClock(DateTime today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(today.Date.AddHours(15), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private const string InformedKey = "35261111735975000265550010001982381138560012";

    private static SalesReturnInformTaxDocumentService Inform(UnitOfWork db) =>
        new(db, new NullSalesReturnErpTaxDocument(), new FakeBusinessPartnerService(), new FixedClock(new DateTime(2026, 11, 20)));

    [Fact]
    public async Task Informing_a_note_issued_in_a_closed_month_is_refused()
    {
        var (db, ret) = await SeedReturnAsync(_ => { });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Inform(db).InformAsync(
            new InformTaxDocumentRequest(ret.Key, "198238", "1", InformedKey, new DateTime(2026, 9, 30)), "tester"));

        Assert.Equal(ClosedMessage("09/2026", "01/10/2026"), ex.Message);
        await Inform(db).InformAsync(new InformTaxDocumentRequest(ret.Key, "198238", "1", InformedKey, new DateTime(2026, 10, 1)), "tester");
    }

    [Fact]
    public async Task Removing_a_note_informed_in_a_closed_month_is_refused()
    {
        var (db, ret) = await SeedReturnAsync(r =>
        {
            r.TaxDocumentIssuedByThirdParty = true;
            r.TaxDocumentIssueDate = new DateTime(2026, 9, 30);
            r.ChaveNFe = InformedKey;
            r.TaxDocumentNumber = "198238";
            r.TaxDocumentSeries = "1";
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Inform(db).RemoveAsync(ret.Key, "tester"));

        Assert.Equal(ClosedMessage("09/2026", "01/10/2026"), ex.Message);
    }

    // ---- transmissão (relógio dos testes: 02/10/2026) ----

    private static SalesInvoicesNfeIssueService Issue(UnitOfWork db, FakeNfeSefazClient sefaz)
    {
        var config = NfeTestSeed.Config();
        var options = new NfeOptions(config);
        return new SalesInvoicesNfeIssueService(
            db, new TaxCalculationGate(db, config), new NfeReadinessValidator(db, options),
            new BranchNfeSettingsService(db, options, sefaz), new FakeNfeNumberReservationService(), sefaz,
            new SalesInvoiceNfeResultHandler(db, NfeLoadRefusalTestSeed.ConfirmService(db),
                NullLogger<SalesInvoiceNfeResultHandler>.Instance),
            options, NullLogger<SalesInvoicesNfeIssueService>.Instance, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone);
    }

    private static async Task<(NfeReturnScenario Scenario, Guid ReturnKey)> ConfirmedReturnAsync(DateTime invoiceDate)
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var db = s.Sale.Db;
        var tracked = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == created.Key);
        tracked.InvoiceDate = invoiceDate;
        foreach (var line in tracked.Items) line.MovesFiscalInventory = true;
        await db.SaveChangesAsync();
        return (s, created.Key);
    }

    [Fact]
    public async Task Return_confirmed_in_a_month_closed_afterwards_is_transmitted_in_the_open_month()
    {
        var (s, key) = await ConfirmedReturnAsync(new DateTime(2026, 9, 29));
        await CloseAsync(s.Sale.Db, 2026, 9);
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(k => FakeNfeSefazClient.Authorized(k));

        await Issue(s.Sale.Db, sefaz).ExecuteAsync(key, "tester");

        var saved = await s.Sale.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
    }

    [Fact]
    public async Task Return_transmitted_when_todays_month_is_closed_is_refused_before_sefaz()
    {
        var (s, key) = await ConfirmedReturnAsync(new DateTime(2026, 10, 2));
        await CloseAsync(s.Sale.Db, 2026, 10);
        var sefaz = new FakeNfeSefazClient();
        var sent = false;
        sefaz.BeforeAuthorize = () => { sent = true; return Task.CompletedTask; };

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Issue(s.Sale.Db, sefaz).ExecuteAsync(key, "tester"));

        Assert.Equal(ClosedMessage("10/2026", "01/11/2026"), ex.Message);
        Assert.False(sent);
    }

    [Fact]
    public async Task Confirming_a_return_in_a_closed_month_is_allowed_because_it_waits_for_the_note()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        var db = s.Sale.Db;
        foreach (var line in await db.Context.SalesInvoicesItems.Where(l => l.SalesInvoiceKey == created.Key).ToListAsync())
            line.MovesFiscalInventory = true;
        await db.SaveChangesAsync();
        await CloseAsync(db, 2026, 10);

        await NfeLoadRefusalTestSeed.ConfirmService(db).ExecuteAsync(created.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed,
            (await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == created.Key)).InvoiceStatus);
    }
}
