using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// sp_getapplock com dono de SESSÃO e timeout 0 no banco do contexto: vale entre processos/servidores. A conexão do contexto
/// fica aberta até a liberação (a trava morre com a sessão se o processo cair).
/// </summary>
internal static class SqlServerSessionLock
{
    /// <summary><c>null</c> quando outra sessão já segura o recurso (sem esperar).</summary>
    public static async Task<IAsyncDisposable?> TryAcquireAsync(DatabaseFacade database, string resource, CancellationToken ct)
    {
        await database.OpenConnectionAsync(ct);

        try
        {
            var result = await ExecuteAsync(database, resource,
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;",
                ct);

            if (result >= 0)
                return new Releaser(database, resource);
        }
        catch
        {
            await database.CloseConnectionAsync();
            throw;
        }

        await database.CloseConnectionAsync();
        return null;
    }

    private static async Task<int> ExecuteAsync(DatabaseFacade database, string resource, string sql, CancellationToken ct)
    {
        await using var command = database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Transaction = database.CurrentTransaction?.GetDbTransaction();

        var parameter = command.CreateParameter();
        parameter.ParameterName = "@res";
        parameter.DbType = DbType.String;
        parameter.Size = 255;
        parameter.Value = resource;
        command.Parameters.Add(parameter);

        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }

    private sealed class Releaser(DatabaseFacade database, string resource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await ExecuteAsync(database, resource,
                    "EXEC sp_releaseapplock @Resource = @res, @LockOwner = 'Session'; SELECT 0;", CancellationToken.None);
            }
            finally
            {
                await database.CloseConnectionAsync();
            }
        }
    }
}
