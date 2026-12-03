using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Reports.Services.Sped;

namespace SiagroB1.Application.Tests.Infra;

/// <summary>
/// As consultas fiscais da devolução marcada para nota (GAC-1226 T6) traduzem para SQL Server. O InMemory avalia LINQ que
/// o SQL Server recusaria; aqui o provedor real monta o SQL (<c>ToQueryString</c>) sem abrir conexão.
/// </summary>
public class SalesReturnFiscalQueriesSqlTranslationTests
{
    private static readonly DateTime From = new(2026, 9, 1);
    private static readonly DateTime To = new(2026, 10, 1);

    private static AppDbContext SqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    [Fact]
    public void Conference_sales_of_period_translate_without_case_on_the_common_document_date()
    {
        using var ctx = SqlServer();

        var sql = BookableInvoiceLines.Sales(SalesInvoiceFiscalDate.Between(
            ctx.SalesInvoicesItems.AsNoTracking().Include(i => i.SalesInvoice), From, To)).ToQueryString();

        Assert.Contains("[IsNfeReturn]", sql);
        Assert.Contains("[TaxDocumentIssueDate]", sql);
        Assert.Contains("[NfeAuthorizedAt]", sql);
        // Documento comum: InvoiceDate comparada direto com os parâmetros (sargável).
        Assert.Matches(@"\[InvoiceDate\] >= @", sql);
    }

    [Fact]
    public void Kardex_sales_translate()
    {
        using var ctx = SqlServer();

        var sql = SalesInvoiceFiscalDate.Between(BookableInvoiceLines.Sales(
                ctx.SalesInvoicesItems.AsNoTracking().Include(i => i.SalesInvoice)), From, To)
            .Where(i => i.SalesInvoice!.BranchCode == "01")
            .Where(i => i.MovesFiscalInventory)
            .ToQueryString();

        Assert.Contains("[MovesFiscalInventory]", sql);
    }

    [Fact]
    public void Unauthorized_and_processing_return_lines_translate()
    {
        using var ctx = SqlServer();

        var unauthorized = BookableInvoiceLines.UnauthorizedOwnSales(ctx.SalesInvoicesItems.AsNoTracking()).ToQueryString();
        var processing = BookableInvoiceLines.ProcessingOwnReturns(ctx.SalesInvoicesItems.AsNoTracking())
            .Where(i => i.SalesInvoice!.InvoiceDate < To).Select(i => i.SalesInvoice!.InvoiceNumber).Distinct().ToQueryString();

        Assert.Contains("[IsNfeReturn]", unauthorized);
        Assert.Contains("[IsNfeReturn]", processing);
    }

    [Fact]
    public void Offline_tracked_returns_of_period_translate()
    {
        using var ctx = SqlServer();

        var sql = SalesInvoiceFiscalDate.Between(ctx.SalesInvoices.AsNoTracking()
            .Where(i => i.InvoiceStatus == InvoiceStatus.Confirmed || i.InvoiceStatus == InvoiceStatus.Returned)
            .Where(i => i.IsNfeReturn && i.InvoiceStatus != InvoiceStatus.Cancelled), From, To).ToQueryString();

        Assert.Contains("[TaxDocumentIssueDate]", sql);
    }

    [Fact]
    public void Void_sales_of_period_translate()
    {
        using var ctx = SqlServer();

        var sql = SpedVoidDocumentLoader.VoidSalesOfPeriod(ctx.SalesInvoices.AsNoTracking(), "01", From, To)
            .Select(s => new { s.NfeStatus, Cfop = s.Items.OrderBy(i => i.NfeItemNumber).Select(i => i.Cfop).FirstOrDefault() })
            .ToQueryString();

        Assert.Contains("[NfeAuthorizedAt]", sql);
        Assert.Matches(@"\[InvoiceDate\] >= @", sql);
    }
}
