using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Trava da cópia das NF-e recebidas (GAC-1226): o job e o "Atualizar agora" não podem copiar ao mesmo tempo. Devolve
/// <c>null</c>, sem esperar, quando outra execução já a segura. Mesmo desenho do <see cref="ISapInvoiceSyncLock"/>.
/// </summary>
public interface ISapReceivedDocumentSyncLock
{
    Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken ct = default);
}

/// <summary>Trava de aplicação no banco da empresa (o do escopo): por estar nele, já é por empresa.</summary>
public sealed class SqlServerSapReceivedDocumentSyncLock(IUnitOfWork db) : ISapReceivedDocumentSyncLock
{
    public Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken ct = default) =>
        SqlServerSessionLock.TryAcquireAsync(db.Context.Database, "sap-received-documents-sync", ct);
}
