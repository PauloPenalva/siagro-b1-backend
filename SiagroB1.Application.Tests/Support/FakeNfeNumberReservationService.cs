using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Support;

/// <summary>Numeração em memória (o InMemory não roda o UPDATE ... OUTPUT nem o sp_getapplock).</summary>
public sealed class FakeNfeNumberReservationService(int next = 1) : NfeNumberReservationService(null!, null!)
{
    private int _next = next;

    /// <summary>Chaves com a trava tomada agora (só conferidas com <see cref="NonReentrant"/>).</summary>
    private readonly Dictionary<Guid, int> _held = [];

    public int Calls { get; private set; }

    /// <summary>Simula a trava de emissão já tomada por outra requisição.</summary>
    public bool EmissionBusy { get; set; }

    /// <summary>Documentos com a trava de emissão tomada por outra requisição (só eles recusam).</summary>
    public HashSet<Guid> BusyKeys { get; } = [];

    /// <summary>
    /// Trava de SESSÃO como a do SQL Server (<c>sp_getapplock</c> por conexão de requisição): pedir de novo a trava de uma
    /// chave ainda tomada recusa, mesmo vindo do mesmo fluxo — ela não é reentrante. Desligado, como sempre foi.
    /// </summary>
    public bool NonReentrant { get; set; }

    public int LockAttempts { get; private set; }

    /// <summary>As chaves pedidas à trava de emissão, em ordem (inclusive as recusadas).</summary>
    public List<Guid> LockedKeys { get; } = [];

    public int LocksHeld { get; private set; }

    /// <summary>Pedidos recusados porque a chave já estava tomada (<see cref="NonReentrant"/>).</summary>
    public int ReentrantRefusals { get; private set; }

    /// <summary>As séries pedidas, em ordem.</summary>
    public List<int> ReservedSeries { get; } = [];

    public override Task<int> ReserveAsync(string branchCode, int series)
    {
        Calls++;
        ReservedSeries.Add(series);
        return Task.FromResult(_next++);
    }

    public override Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
    {
        LockAttempts++;
        LockedKeys.Add(invoiceKey);

        if (EmissionBusy || BusyKeys.Contains(invoiceKey))
            throw new DefaultException("A emissão deste documento já está em andamento. Aguarde e consulte a situação.");

        if (NonReentrant && _held.GetValueOrDefault(invoiceKey) > 0)
        {
            ReentrantRefusals++;
            throw new DefaultException("A emissão deste documento já está em andamento. Aguarde e consulte a situação.");
        }

        LocksHeld++;
        _held[invoiceKey] = _held.GetValueOrDefault(invoiceKey) + 1;
        return Task.FromResult<IAsyncDisposable>(new Release(this, invoiceKey));
    }

    private sealed class Release(FakeNfeNumberReservationService owner, Guid key) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            owner.LocksHeld--;
            owner._held[key]--;
            return ValueTask.CompletedTask;
        }
    }
}
