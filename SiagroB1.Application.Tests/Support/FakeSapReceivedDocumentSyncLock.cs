using SiagroB1.Application.Services.SAP.ReceivedDocuments;

namespace SiagroB1.Application.Tests.Support;

/// <summary>Trava da cópia das NF-e recebidas em memória (EF InMemory não tem sp_getapplock).</summary>
public sealed class FakeSapReceivedDocumentSyncLock : ISapReceivedDocumentSyncLock
{
    public bool Held { get; set; }

    /// <summary>Quando preenchida, pedir a trava falha com ela.</summary>
    public Exception? Failure { get; set; }

    public Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken ct = default)
    {
        if (Failure is not null) return Task.FromException<IAsyncDisposable?>(Failure);
        if (Held) return Task.FromResult<IAsyncDisposable?>(null);

        Held = true;
        return Task.FromResult<IAsyncDisposable?>(new Releaser(this));
    }

    private sealed class Releaser(FakeSapReceivedDocumentSyncLock owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            owner.Held = false;
            return ValueTask.CompletedTask;
        }
    }
}
