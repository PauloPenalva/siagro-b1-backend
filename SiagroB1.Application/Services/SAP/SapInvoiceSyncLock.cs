using System.Collections.Concurrent;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Trava da sincronização das invoices do SAP por empresa (GAC-1226): o "Sincronizar agora" e o job agendado não
/// podem tratar os mesmos documentos ao mesmo tempo. Devolve <c>null</c> quando outra execução já segura a trava
/// (sem esperar). Mesmo desenho da trava do DF-e (<c>IDfeSyncLock</c>).
/// </summary>
public interface ISapInvoiceSyncLock
{
    Task<IAsyncDisposable?> TryAcquireAsync(string companyCode, CancellationToken ct = default);
}

/// <summary>Trava em memória do processo: usada nos testes (EF InMemory não tem sp_getapplock).</summary>
public sealed class InMemorySapInvoiceSyncLock : ISapInvoiceSyncLock
{
    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.OrdinalIgnoreCase);

    public Task<IAsyncDisposable?> TryAcquireAsync(string companyCode, CancellationToken ct = default) =>
        Task.FromResult<IAsyncDisposable?>(_held.TryAdd(companyCode, 0)
            ? new Releaser(() => _held.TryRemove(companyCode, out _))
            : null);

    private sealed class Releaser(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            release();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// <see cref="SqlServerSessionLock"/> no banco da empresa (o do escopo): por estar nele, já é por empresa.
/// </summary>
public sealed class SqlServerSapInvoiceSyncLock(IUnitOfWork db) : ISapInvoiceSyncLock
{
    public Task<IAsyncDisposable?> TryAcquireAsync(string companyCode, CancellationToken ct = default) =>
        SqlServerSessionLock.TryAcquireAsync(db.Context.Database, "sap-invoice-sync", ct);
}
