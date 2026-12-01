using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// O InMemory ignora transação: o que o serviço gravou antes de uma falha ficaria. Este é o rollback do SQL Server para os
/// testes: no Begin guarda as linhas de todas as tabelas; no Rollback devolve o banco a elas (linhas novas saem, linhas
/// alteradas voltam). Os pedidos ao SAP ficam de fora — gravam por escopo próprio e sobrevivem ao rollback.
/// </summary>
public sealed class SnapshotRollbackUnitOfWork(UnitOfWork inner) : IUnitOfWork
{
    private List<(Microsoft.EntityFrameworkCore.Metadata.IEntityType Type, List<object> Rows)>? _saved;

    public AppDbContext Context => inner.Context;

    public async Task BeginTransactionAsync()
    {
        _saved = [];
        foreach (var type in Types(Context))
            _saved.Add((type, await RowsAsync(Context, type.ClrType, tracked: false)));
        await inner.BeginTransactionAsync();
    }

    public Task CommitAsync() => inner.CommitAsync();

    public async Task RollbackAsync()
    {
        await inner.RollbackAsync();
        if (_saved is null) return;

        Context.ChangeTracker.Clear();
        foreach (var (type, rows) in _saved)
        {
            var key = type.FindPrimaryKey()!.Properties;
            string KeyOf(object row) => string.Join("|", key.Select(p => p.PropertyInfo!.GetValue(row)));
            var before = rows.ToDictionary(KeyOf);
            foreach (var current in await RowsAsync(Context, type.ClrType, tracked: true))
            {
                if (before.TryGetValue(KeyOf(current), out var original))
                    Context.Entry(current).CurrentValues.SetValues(original);
                else
                    Context.Remove(current);
            }
        }

        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();
    }

    public Task SaveChangesAsync() => inner.SaveChangesAsync();

    private static IEnumerable<Microsoft.EntityFrameworkCore.Metadata.IEntityType> Types(AppDbContext context) =>
        context.Model.GetEntityTypes().Where(t => !t.IsOwned() && t.BaseType is null && !t.HasSharedClrType
                                                  && t.ClrType != typeof(SapDocumentRequest));

    private static async Task<List<object>> RowsAsync(AppDbContext context, Type clrType, bool tracked)
    {
        var set = (IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(clrType).Invoke(context, null)!;
        return tracked ? await set.ToListAsync() : await set.AsNoTracking().ToListAsync();
    }
}
