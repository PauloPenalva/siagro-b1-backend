using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SapItem = SiagroB1.Domain.Entities.SAP.Item;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Unidade de venda do item no SAP (<c>OITM.SalUnitMsr</c>), lida pelo banco da empresa para a devolução do cliente (S-4 da
/// conferência real no SAP de teste): a linha da nota de crédito vai sem unidade e o SAP lê a quantidade na unidade de
/// venda do item.
/// </summary>
public class SapItemSalesUnitReaderTests
{
    [Fact]
    public void Sales_unit_lookup_reads_oitm_sal_unit_msr_in_sql()
    {
        using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseSqlServer("Server=localhost;Database=SBO_TEST;Trusted_Connection=True;TrustServerCertificate=True;").Options);

        var sql = SapItemSalesUnitReader.SalesUnitQuery(sap, "SOJA").ToQueryString();

        Assert.Contains("[OITM]", sql);
        Assert.Contains("[SalUnitMsr]", sql);
        Assert.Contains("[ItemCode] = @", sql);
    }

    [Fact]
    public async Task Returns_the_sales_unit_as_stored_or_null_when_the_item_does_not_exist()
    {
        await using var sap = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseInMemoryDatabase("sap-uom-" + Guid.NewGuid()).Options);
        sap.Items.Add(new SapItem { ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", SalesUom = "kg ", InventoryUom = "SC" });
        await sap.SaveChangesAsync();

        Assert.Equal("kg ", await new SapItemSalesUnitReader(sap).SalesUnitAsync("SOJA"));
        Assert.Null(await new SapItemSalesUnitReader(sap).SalesUnitAsync("MILHO"));
    }

    private sealed class FailingReader(Exception failure, ILogger<SapItemSalesUnitReader>? logger)
        : SapItemSalesUnitReader(null!, logger)
    {
        internal override Task<string?> ReadAsync(string itemCode, CancellationToken ct) => throw failure;
    }

    private sealed class FakeDbException(string message) : DbException(message);

    public static TheoryData<Exception> SapDown => new()
    {
        new FakeDbException("A network-related error occurred"),
        new TimeoutException("Execution Timeout Expired"),
    };

    [Theory]
    [MemberData(nameof(SapDown))]
    public async Task Connection_or_timeout_failure_becomes_the_friendly_business_error_and_is_logged(Exception failure)
    {
        var log = new TestLogger<SapItemSalesUnitReader>();

        var e = await Assert.ThrowsAsync<DefaultException>(() => new FailingReader(failure, log).SalesUnitAsync("SOJA"));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Contains(log.Entries, x => x.Level == LogLevel.Error);
        Assert.Same(failure, Assert.Single(log.Exceptions, x => x is not null));
    }

    [Fact]
    public async Task Cancellation_of_the_request_is_not_swallowed()
    {
        var cancelled = new OperationCanceledException();

        var e = await Assert.ThrowsAsync<OperationCanceledException>(
            () => new FailingReader(cancelled, new TestLogger<SapItemSalesUnitReader>()).SalesUnitAsync("SOJA"));

        Assert.Same(cancelled, e);
    }
}
