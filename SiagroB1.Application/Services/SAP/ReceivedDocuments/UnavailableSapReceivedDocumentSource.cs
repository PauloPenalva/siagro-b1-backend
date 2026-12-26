using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>Instalação sem a connection string do banco do add-on fiscal: nada é lido.</summary>
public sealed class UnavailableSapReceivedDocumentSource : ISapReceivedDocumentSource
{
    public const string NotConfiguredMessage = "O banco do add-on fiscal (SapFiscalAddonDB) não está configurado.";

    public bool IsAvailable => false;

    public Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct) =>
        Refuse<IReadOnlySet<int>>();

    public Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct) => Refuse<long>();

    public Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct) => Refuse<long>();

    public Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct) => Refuse<long>();

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct) =>
        Refuse<IReadOnlyList<SapReceivedDocumentRow>>();

    public Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct) =>
        Refuse<IReadOnlyList<SapReceivedEventRow>>();

    public Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct) =>
        Refuse<IReadOnlyList<SapReceivedStatusRow>>();

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        Refuse<IReadOnlyList<SapReceivedDocumentRow>>();

    public Task<byte[]?> XmlAsync(long id, CancellationToken ct) => Refuse<byte[]?>();

    private static Task<T> Refuse<T>() => Task.FromException<T>(
        new DefaultException(NotConfiguredMessage));
}
