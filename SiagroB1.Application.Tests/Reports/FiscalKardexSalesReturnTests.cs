using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Services;
using static SiagroB1.Application.Tests.Support.InvoiceReportSeed;

namespace SiagroB1.Application.Tests.Reports;

/// <summary>
/// Devolução de venda marcada para nota no estoque fiscal (GAC-1226, spec 2026-11-30 §6.6): o kardex só recebe a
/// entrada com a nota, na data da nota — NF-e própria pela data da NF-e, nota do cliente pela data de emissão informada.
/// </summary>
public class FiscalKardexSalesReturnTests
{
    private static SalesInvoice Sell(string number, DateTime date, decimal qty, string cfop = "5101")
    {
        var item = SaleItem(quantity: qty, unitPrice: 200m);
        item.Cfop = cfop;
        item.MovesFiscalInventory = true;
        var sale = Sale(number, date, items: item);
        sale.NfeStatus = NfeStatus.Authorized;
        return sale;
    }

    private static async Task<(IUnitOfWork Db, SalesInvoice Return)> SeedAsync(Action<SalesInvoice> adjust)
    {
        var db = TestDb.CreateUnitOfWork();
        var buy = PurchaseItem(quantity: 10m, unitPrice: 100m);
        buy.Cfop = "1101";
        buy.MovesFiscalInventory = true;
        db.Context.PurchaseInvoices.Add(Purchase("C1", new DateTime(2026, 9, 2), items: [buy]));
        var sale = Sell("V1", new DateTime(2026, 9, 10), 4m);
        var ret = Sell("DV1", new DateTime(2026, 9, 28), 1m, cfop: "1202");
        ret.InvoiceType = SalesInvoiceType.Return;
        ret.IsNfeReturn = true;
        ret.NfeStatus = NfeStatus.None;
        ret.Items.First().SalesInvoiceItemOriginKey = sale.Items.First().Key;
        adjust(ret);
        db.Context.SalesInvoices.AddRange(sale, ret);
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return (db, ret);
    }

    private static Task<FiscalKardexData> BuildAsync(IUnitOfWork db, int month) =>
        new FiscalKardexService(new FiscalStockLedgerLoader(db)).BuildAsync(new FiscalKardexRequest
        {
            BranchCode = "01", FromDate = new DateTime(2026, month, 1), ToDate = new DateTime(2026, month, 1).AddMonths(1).AddDays(-1),
        });

    [Fact]
    public async Task Return_without_note_does_not_enter_the_fiscal_stock()
    {
        var (db, _) = await SeedAsync(_ => { });

        var september = await BuildAsync(db, 9);

        var item = Assert.Single(september.Items);
        Assert.DoesNotContain(item.Lines, l => l.InternalNumber == "DV1");
        Assert.Equal(6m, item.ClosingQuantity);
    }

    [Fact]
    public async Task Issued_return_enters_on_the_nfe_date()
    {
        var (db, _) = await SeedAsync(r =>
        {
            r.NfeStatus = NfeStatus.Authorized;
            r.NfeAuthorizedAt = new DateTime(2026, 10, 2, 16, 0, 0);
        });

        var september = await BuildAsync(db, 9);
        var october = await BuildAsync(db, 10);

        Assert.DoesNotContain(Assert.Single(september.Items).Lines, l => l.InternalNumber == "DV1");
        var line = Assert.Single(october.Items).Lines.Single(l => l.InternalNumber == "DV1");
        Assert.Equal(("Devolução de venda", new DateTime(2026, 10, 2), 1m), (line.Kind, line.Date, line.QuantityIn));
    }

    [Fact]
    public async Task Informed_return_enters_on_the_informed_issue_date()
    {
        var (db, _) = await SeedAsync(r =>
        {
            r.TaxDocumentIssuedByThirdParty = true;
            r.TaxDocumentIssueDate = new DateTime(2026, 10, 1);
            r.ChaveNFe = "35261111735975000265550010001982381138560012";
            r.TaxDocumentNumber = "198238";
            r.TaxDocumentSeries = "1";
        });

        var october = await BuildAsync(db, 10);

        var line = Assert.Single(october.Items).Lines.Single(l => l.InternalNumber == "DV1");
        Assert.Equal(("Devolução de venda", new DateTime(2026, 10, 1), 100m), (line.Kind, line.Date, line.ValueIn));
    }
}
