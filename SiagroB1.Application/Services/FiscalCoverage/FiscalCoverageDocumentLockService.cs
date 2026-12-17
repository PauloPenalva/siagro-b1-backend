using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Trava dos documentos de entrega para quem muda o que os vínculos cobrem fora da cobertura fiscal (a realocação entre
/// contratos, que move os vínculos da entrega): a mesma trava do "Vincular saldo" e do "Estornar vínculo", para que a
/// leitura de alocações e vínculos de um não intercale com a gravação do outro (GAC-1226 §5.3 e §5.4). Só em SAPB1 com
/// a cobertura ligada; fora disso, nenhuma trava e nada muda. Tome ANTES de abrir a transação e solte depois do commit.
/// </summary>
public class FiscalCoverageDocumentLockService(
    AppDbContext context,
    IConfiguration configuration,
    NfeNumberReservationService reservation)
{
    /// <returns>Nulo quando a cobertura não está ligada; senão a trava, a soltar depois do commit.</returns>
    public async Task<IAsyncDisposable?> LockIfCoverageOnAsync(params Guid[] documentKeys)
    {
        if (documentKeys.Length == 0 || await FiscalCoverageManualGuard.TrySettingsAsync(context, configuration) is null)
            return null;

        return await FiscalCoverageManualGuard.LockAsync(reservation, documentKeys);
    }
}
