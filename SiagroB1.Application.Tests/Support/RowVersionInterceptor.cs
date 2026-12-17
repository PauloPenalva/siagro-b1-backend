using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// Faz o InMemory se comportar como o <c>rowversion</c> do SQL Server: toda linha inserida ou alterada ganha um
/// <c>RowVersion</c> novo. O InMemory já confere o token de concorrência no <c>SaveChanges</c>, mas nunca o renova
/// sozinho — sem isto duas gravações concorrentes da mesma linha passariam as duas.
/// </summary>
public sealed class RowVersionInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Bump(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Bump(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void Bump(DbContext? context)
    {
        if (context is null) return;

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;

            var rowVersion = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "RowVersion" && p.Metadata.IsConcurrencyToken);
            if (rowVersion is not null)
                rowVersion.CurrentValue = Guid.NewGuid().ToByteArray();
        }
    }
}
