using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesInvoices;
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

    /// <summary>
    /// Trava da chave de acesso da nota do CLIENTE (GAC-1226 parte B, correção da tarefa 6): serializa o "chave não usada
    /// em outro documento" da devolução do cliente, que não tem índice único. Dentro da transação, antes da trava da linha
    /// e antes de reler a chave. <paramref name="accessKey"/> = a chave normalizada (44 dígitos).
    /// </summary>
    Task LockAccessKeyAsync(string accessKey, CancellationToken ct = default);

    /// <summary>
    /// Trava do número e da série da nota do CLIENTE, por cliente (GAC-1226 parte B): serializa o "número/série não usado
    /// pelo mesmo cliente" da devolução do cliente quando as chaves são DIFERENTES (a trava da chave não as enfileira).
    /// Dentro da transação, logo depois da trava da chave e antes de reler a chave e o número. Número e série no formato
    /// gravado (<see cref="CheckedCustomerTaxDocument"/>).
    /// </summary>
    Task LockCustomerNumberAsync(string cardCode, string number, string series, CancellationToken ct = default);
}

/// <summary>
/// A trava da linha não veio no tempo (<see cref="SqlServerFiscalAdjustmentLineLock.LockTimeoutMs"/>). Tipo próprio para
/// quem chama trocar o texto: a emissão do ajuste fiscal mostra este; a devolução física
/// (<c>PhysicalReturnFiscalGuard</c>) mostra o seu, neutro (follow-up D-P4-1).
/// </summary>
public sealed class FiscalAdjustmentLineBusyException()
    : DefaultException(SqlServerFiscalAdjustmentLineLock.BusyMessage);

/// <summary>
/// <c>UPDLOCK, ROWLOCK</c> na linha de <c>SALES_INVOICES_ITEMS</c>, na transação aberta do contexto: a trava dura até o
/// commit/rollback. É trava de verdade (não versão de linha), então vale também com <c>READ_COMMITTED_SNAPSHOT</c> ligado:
/// a leitura do teto logo depois é que pode vir do instantâneo, mas só acontece com a trava já concedida, isto é, com a
/// outra emissão já gravada. Fora do SQL Server (InMemory dos testes) não faz nada — mesma checagem de provider de
/// <c>RoyaltyWriteOffsCreateService</c>.
/// <para>
/// ⚠️ A trava fica tomada da emissão até o commit, INCLUSIVE a ida e volta à Service Layer do SAP (POST do esboço). Quem
/// espera atrás dela, e como falha:
/// <list type="bullet">
/// <item>outra devolução fiscal da mesma linha: esta instrução, até <see cref="LockTimeoutMs"/> ms → <see cref="BusyMessage"/>;</item>
/// <item>a confirmação ou o cancelamento de uma devolução física da mesma NF, que regrava <c>ReturnedQuantity</c> na linha:
/// o UPDATE espera até o tempo de comando (30 s padrão) e falha com erro de tempo esgotado; se ela já tiver gravado a
/// devolução que o teto lê, é impasse (1205), e a vítima vira a recusa de concorrência
/// (<c>FiscalCoverageManualGuard.IsConcurrencyConflict</c>);</item>
/// <item>a sincronização com o SAP gravando <c>SapLineTotal</c> na linha citada (<c>FiscalCoverageSapAmountService</c>):
/// tempo de comando esgotado, aviso no log, tenta na próxima rodada.</item>
/// </list>
/// </para>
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
    /// <summary>Espera máxima pela trava, em milissegundos (texto: compõe o SQL em tempo de compilação).</summary>
    public const string LockTimeoutMs = "20000";
    public const string BusyMessage = "Outro ajuste fiscal da mesma NF está sendo emitido. Tente de novo em instantes.";

    private const int LockTimeoutError = 1222;

    // Constante composta em tempo de compilação e passada pelo nome: SQL concatenado na chamada dispara o EF1003.
    internal const string Sql =
        "SET LOCK_TIMEOUT " + LockTimeoutMs + "; SELECT COUNT(*) FROM SALES_INVOICES_ITEMS WITH (UPDLOCK, ROWLOCK) WHERE [Key] = @key;";

    /// <summary>
    /// Trava de aplicação da chave de acesso (<c>sp_getapplock</c>, dona = a transação: solta no commit/rollback), com a
    /// mesma espera máxima da trava da linha. Não há linha a travar (a chave ainda não existe em documento nenhum), por isso
    /// a trava é pelo nome. Esgotada (−1) ou vítima de impasse (−3): <see cref="FiscalAdjustmentLineBusyException"/>, o
    /// mesmo texto da trava da linha.
    /// </summary>
    internal const string AccessKeySql =
        "EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', " +
        "@LockTimeout = " + LockTimeoutMs + ";";

    /// <summary>Prefixo do recurso da trava: o nome é por banco, e o prefixo o separa de outras travas de aplicação.</summary>
    internal const string AccessKeyResourcePrefix = "siagro:customer-tax-document:";

    /// <summary>Prefixo do recurso da trava do número/série do cliente (outro nome que o da chave: travas distintas).</summary>
    internal const string CustomerNumberResourcePrefix = "siagro:customer-tax-number:";

    /// <summary>Limite do nome de recurso do <c>sp_getapplock</c>, em caracteres.</summary>
    internal const int ResourceMaxLength = 255;

    /// <summary>
    /// Nome do recurso: cliente (sem espaços nas pontas, maiúsculo: o nome da trava diferencia caixa) + número + série. Passando
    /// do limite do SQL Server, o cliente vira o hash SHA-256 (64 hex), que o mantém dentro dele.
    /// </summary>
    internal static string CustomerNumberResource(string cardCode, string number, string series)
    {
        var customer = cardCode.Trim().ToUpperInvariant();
        var resource = $"{CustomerNumberResourcePrefix}{customer}:{number}:{series}";
        if (resource.Length <= ResourceMaxLength)
            return resource;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(customer)));
        return $"{CustomerNumberResourcePrefix}{hash}:{number}:{series}";
    }

    public Task LockAccessKeyAsync(string accessKey, CancellationToken ct = default) =>
        ApplockAsync(AccessKeyResourcePrefix + accessKey, "da chave de acesso", ct);

    public Task LockCustomerNumberAsync(string cardCode, string number, string series, CancellationToken ct = default) =>
        ApplockAsync(CustomerNumberResource(cardCode, number, series), "do número da nota do cliente", ct);

    private async Task ApplockAsync(string resource, string what, CancellationToken ct)
    {
        if (!context.Database.IsSqlServer())
            return;
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException($"A trava {what} exige transação aberta.");

        var result = new SqlParameter("@result", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await context.Database.ExecuteSqlRawAsync(AccessKeySql,
            [result, new SqlParameter("@resource", System.Data.SqlDbType.NVarChar, ResourceMaxLength) { Value = resource }],
            ct);

        switch ((int)result.Value)
        {
            case >= 0:
                return;
            case -1 or -3:
                throw new FiscalAdjustmentLineBusyException();
            case var code:
                throw new InvalidOperationException($"sp_getapplock devolveu {code} na trava {what} ({resource}).");
        }
    }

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
            throw new FiscalAdjustmentLineBusyException();
        }
    }
}
