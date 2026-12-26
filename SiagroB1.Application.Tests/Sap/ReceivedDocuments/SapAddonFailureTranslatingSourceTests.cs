using System.Data;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>GAC-1226 A2: a falha do banco do add-on chega aos leitores como recusa legível; o detalhe fica no log.</summary>
public class SapAddonFailureTranslatingSourceTests
{
    private const string Message = "Não foi possível consultar o banco do add-on fiscal. Tente novamente em instantes.";

    private readonly FakeSapReceivedDocumentSource _inner = new();
    private readonly TestLogger<SapAddonFailureTranslatingSource> _logger = new();

    private SapAddonFailureTranslatingSource Source() => new(_inner, _logger);

    public static TheoryData<Exception> Failures() =>
    [
        SqlExceptions.Create(4060, "Cannot open database \"DBInvOne\" requested by the login."),
        new TimeoutException("timeout"),
        new InvalidOperationException("The timeout period elapsed prior to obtaining a connection from the pool."),
        new DataException("Error parsing column 3"),
    ];

    [Theory]
    [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
    public async Task Every_read_translates_the_failure_and_logs_the_detail(Exception failure)
    {
        _inner.Failure = failure;
        var source = Source();
        var since = new DateTime(2026, 1, 1);
        Func<Task>[] reads =
        [
            () => source.CompanyIdsAsync("SBO_X", default),
            () => source.FirstDocumentIdSinceAsync(since, default),
            () => source.FirstEventIdSinceAsync(since, default),
            () => source.FirstStatusHistoryIdSinceAsync(since, default),
            () => source.DocumentsAfterAsync(0, 10, default),
            () => source.EventsAfterAsync(0, 10, default),
            () => source.StatusHistoryAfterAsync(0, 10, default),
            () => source.DocumentsByIdAsync([1L], default),
            () => source.XmlAsync(1, default),
        ];

        foreach (var read in reads)
            Assert.Equal(Message, (await Assert.ThrowsAsync<SapAddonUnavailableException>(read)).Message);

        Assert.Equal(reads.Length, _logger.Exceptions.Count);
        Assert.All(_logger.Exceptions, e => Assert.Same(failure, e));
    }

    [Fact]
    public async Task Business_refusal_passes_untouched()
    {
        _inner.Failure = new DefaultException("O XML guardado no add-on fiscal está corrompido.");

        Assert.Same(_inner.Failure, await Assert.ThrowsAsync<DefaultException>(() => Source().XmlAsync(1, default)));
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Cancellation_by_the_caller_passes_untouched()
    {
        // O SqlClient responde ao cancelamento com SqlException.
        _inner.Failure = SqlExceptions.Create(0, "Operation cancelled by user.");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Source().XmlAsync(1, cancelled.Token));
    }

    [Fact]
    public async Task Success_passes_through()
    {
        _inner.Xmls[1] = [1, 2];

        Assert.Equal([1, 2], await Source().XmlAsync(1, default));
        Assert.True(Source().IsAvailable);
        _inner.IsAvailable = false;
        Assert.False(Source().IsAvailable);
    }
}
