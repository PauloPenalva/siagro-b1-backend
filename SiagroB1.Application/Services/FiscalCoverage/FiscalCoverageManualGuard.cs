using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>O que o estorno e o vínculo à mão (GAC-1226 §5.4) têm em comum: a cobertura ligada e a trava dos documentos.</summary>
internal static class FiscalCoverageManualGuard
{
    private const int SettingsKey = 1;

    public const string DisabledMessage = "A cobertura fiscal não está ligada.";
    public const string BusyMessage = "Outra operação está em andamento neste documento. Tente novamente em instantes.";

    public sealed record Settings(DateTime StartDate, bool RequireSameItem);

    /// <summary>Só SAPB1 com a cobertura ligada e data de início; senão recusa.</summary>
    public static async Task<Settings> SettingsAsync(AppDbContext context, IConfiguration configuration)
    {
        if (!ErpMode.IsSapB1(configuration))
            throw new DefaultException(DisabledMessage);

        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate, s.CoverageRequireSameItem })
            .FirstOrDefaultAsync();

        return settings is { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } start }
            ? new Settings(start.Date, settings.CoverageRequireSameItem)
            : throw new DefaultException(DisabledMessage);
    }

    /// <summary>
    /// A trava de emissão de cada documento (a mesma do cancelamento, da transmissão e da sincronização com o SAP), sempre
    /// na ordem das chaves. A trava é de sessão, numa conexão própria, e não espera: ocupada, recusa — sem fila, não há
    /// impasse, e a ordem fixa evita que duas requisições cruzadas se recusem uma à outra sem necessidade. Não é
    /// reentrante: quem chama não pode já tê-la.
    /// </summary>
    public static async Task<IAsyncDisposable> LockAsync(NfeNumberReservationService reservation, params Guid[] documentKeys)
    {
        var held = new List<IAsyncDisposable>();
        try
        {
            foreach (var key in documentKeys.Distinct().Order())
                held.Add(await reservation.AcquireEmissionLockAsync(key));
        }
        catch (DefaultException)
        {
            await ReleaseAsync(held);
            throw new DefaultException(BusyMessage);
        }
        catch
        {
            await ReleaseAsync(held);
            throw;
        }

        return new Locks(held);
    }

    private static async Task ReleaseAsync(List<IAsyncDisposable> held)
    {
        for (var i = held.Count - 1; i >= 0; i--)
            await held[i].DisposeAsync();
    }

    private sealed class Locks(List<IAsyncDisposable> held) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(ReleaseAsync(held));
    }
}
