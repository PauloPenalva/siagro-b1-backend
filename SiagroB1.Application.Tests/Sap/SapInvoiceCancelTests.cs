using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

public class SapInvoiceCancelTests
{
    [Theory]
    [InlineData("-5002", "tYES", true)]
    [InlineData(" -5002 ", " tYES ", true)]
    [InlineData("-5002", "tNO", false)]
    [InlineData("-5002", "tyes", false)]
    [InlineData("-5002", null, false)]
    [InlineData("-2028", "tYES", false)]
    [InlineData(null, "tYES", false)]
    [InlineData("", "tYES", false)]
    public void IsAlreadyCancelled_only_for_5002_with_tYES(string? errorCode, string? flag, bool expected) =>
        Assert.Equal(expected, B1SLayerServiceLayerClient.IsAlreadyCancelled(errorCode, flag));

    [Fact]
    public async Task Fake_records_cancelled_doc_entries()
    {
        var fake = new FakeSapServiceLayerClient();

        await fake.CancelInvoiceAsync(310027);

        Assert.Equal([310027], fake.CancelledInvoices);
    }

    [Fact]
    public async Task Fake_throws_the_configured_failure_without_recording()
    {
        var fake = new FakeSapServiceLayerClient { FailCancelWith = new DefaultException("O SAP recusou: x") };

        await Assert.ThrowsAsync<DefaultException>(() => fake.CancelInvoiceAsync(310027));

        Assert.Empty(fake.CancelledInvoices);
    }
}
