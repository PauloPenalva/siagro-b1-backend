using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// O banco do add-on fiscal não respondeu à leitura. A mensagem vai para a tela; servidor, banco e login ficam só no log.
/// </summary>
public sealed class SapAddonUnavailableException()
    : DefaultException("Não foi possível consultar o banco do add-on fiscal. Tente novamente em instantes.");

/// <summary>
/// Põe toda falha de acesso ao add-on em <see cref="SapAddonUnavailableException"/>, num lugar só para todos os leitores. A
/// recusa de negócio da própria leitura (XML corrompido) e o cancelamento de quem chamou passam como estão.
/// </summary>
public sealed class SapAddonFailureTranslatingSource(ISapReceivedDocumentSource inner,
    ILogger<SapAddonFailureTranslatingSource> logger) : ISapReceivedDocumentSource
{
    public bool IsAvailable => inner.IsAvailable;

    public Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct) =>
        ReadAsync(() => inner.CompanyIdsAsync(sapDatabase, ct), ct);

    public Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        ReadAsync(() => inner.FirstDocumentIdSinceAsync(startDate, ct), ct);

    public Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        ReadAsync(() => inner.FirstEventIdSinceAsync(startDate, ct), ct);

    public Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        ReadAsync(() => inner.FirstStatusHistoryIdSinceAsync(startDate, ct), ct);

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct) =>
        ReadAsync(() => inner.DocumentsAfterAsync(afterId, take, ct), ct);

    public Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct) =>
        ReadAsync(() => inner.EventsAfterAsync(afterId, take, ct), ct);

    public Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct) =>
        ReadAsync(() => inner.StatusHistoryAfterAsync(afterId, take, ct), ct);

    public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        ReadAsync(() => inner.DocumentsByIdAsync(ids, ct), ct);

    public Task<byte[]?> XmlAsync(long id, CancellationToken ct) => ReadAsync(() => inner.XmlAsync(id, ct), ct);

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        try
        {
            return await read();
        }
        // Quem lê só recebe recusa de negócio do próprio leitor: todo o resto veio do banco do add-on (conexão, comando, tipo
        // de coluna mudado).
        catch (Exception e) when (e is not DefaultException && !ct.IsCancellationRequested)
        {
            logger.LogError(e, "Falha ao ler o banco do add-on fiscal.");
            throw new SapAddonUnavailableException();
        }
    }
}
