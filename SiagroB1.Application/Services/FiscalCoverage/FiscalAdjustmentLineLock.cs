using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Trava da linha da NF citada pela devolução fiscal (GAC-1226 parte A, defeito D-B da segunda rodada ponta a ponta):
/// serializa o teto "a devolução não passa do que resta da NF". Chamada DENTRO da transação, ANTES de ler o que resta;
/// a segunda emissão sobre a mesma linha espera a primeira terminar e, ao ler, já enxerga a devolução dela.
/// </summary>
public interface IFiscalAdjustmentLineLock
{
    Task LockAsync(Guid salesInvoiceItemKey, CancellationToken ct = default);
}

/// <summary>
/// <c>UPDLOCK, ROWLOCK</c> na linha de <c>SALES_INVOICES_ITEMS</c>, na transação aberta do contexto: a trava dura até o
/// commit/rollback. É trava de verdade (não versão de linha), então vale também com <c>READ_COMMITTED_SNAPSHOT</c> ligado:
/// a leitura do teto logo depois é que pode vir do instantâneo, mas só acontece com a trava já concedida, isto é, com a
/// outra emissão já gravada. Espera até <see cref="LockTimeoutMs"/>; depois recusa como ocupada. Fora do SQL Server
/// (InMemory dos testes) não faz nada — mesma checagem de provider de <c>RoyaltyWriteOffsCreateService</c>.
/// </summary>
/// <remarks>
/// A linha da NF citada (e não a NF inteira): devoluções de linhas diferentes não disputam o mesmo teto. Escolheu-se a
/// linha, e não um <c>sp_getapplock</c> com o nome dela, porque a trava de linha também espera quem grava a própria linha
/// (a confirmação da devolução física recalcula <c>ReturnedQuantity</c> nela).
/// <para>
/// <c>SET LOCK_TIMEOUT</c> vai no mesmo lote parametrizado (sp_executesql): o valor volta ao da sessão no fim do lote e
/// não contamina a conexão do pool. Fica abaixo do tempo de comando padrão (30 s), para quem responde ser a trava.
/// </para>
/// </remarks>
public sealed class SqlServerFiscalAdjustmentLineLock(AppDbContext context) : IFiscalAdjustmentLineLock
{
    public const int LockTimeoutMs = 20_000;
    public const string BusyMessage = "Outro ajuste fiscal da mesma NF está sendo emitido. Tente de novo em instantes.";

    private const int LockTimeoutError = 1222;

    // Texto fixo (o mesmo LockTimeoutMs): SQL montado por concatenação dispara o EF1003, mesmo com constante.
    private const string Sql =
        "SET LOCK_TIMEOUT 20000; SELECT COUNT(*) FROM SALES_INVOICES_ITEMS WITH (UPDLOCK, ROWLOCK) WHERE [Key] = @key;";

    public async Task LockAsync(Guid salesInvoiceItemKey, CancellationToken ct = default)
    {
        if (!context.Database.IsSqlServer())
            return;
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A trava da linha da NF citada exige transação aberta.");

        try
        {
            await context.Database.ExecuteSqlRawAsync(Sql, [new SqlParameter("@key", salesInvoiceItemKey)], ct);
        }
        catch (SqlException e) when (e.Number == LockTimeoutError)
        {
            throw new DefaultException(BusyMessage);
        }
    }
}
