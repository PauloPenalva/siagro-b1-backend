using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.Interceptors;

/// <summary>
/// Impede ESCOLHER filial inativa (<see cref="Branch.Inactive"/>): registro novo ou troca de <c>BranchCode</c>
/// para uma filial inativa. Registro que JÁ aponta para ela continua editável (baixa de título antigo etc.),
/// como no GAC-1196. Cobre toda entidade com propriedade <c>BranchCode</c> num único ponto, exceto as
/// configurações da própria filial (<c>Branch*</c>), a sessão do usuário e o histórico de NF-e do legado.
///
/// A carga do legado grava títulos de filiais históricas de propósito: ela roda dentro de <see cref="Suppress"/>.
/// </summary>
public class InactiveBranchGuardInterceptor : SaveChangesInterceptor
{
    private const string BranchCodeProperty = "BranchCode";
    private static readonly AsyncLocal<int> SuppressDepth = new();

    /// <summary>Desliga a trava no fluxo assíncrono atual até o descarte do escopo.</summary>
    public static IDisposable Suppress()
    {
        SuppressDepth.Value++;
        return new Scope();
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null && SuppressDepth.Value == 0)
        {
            var codes = ChosenBranchCodes(eventData.Context);
            if (codes.Count > 0)
            {
                var inactive = await eventData.Context.Set<Branch>().AsNoTracking()
                    .Where(b => b.Inactive && codes.Contains(b.Code!))
                    .Select(b => new { b.Code, b.BranchName })
                    .FirstOrDefaultAsync(cancellationToken);
                if (inactive is not null) throw Blocked(inactive.Code, inactive.BranchName);
            }
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null && SuppressDepth.Value == 0)
        {
            var codes = ChosenBranchCodes(eventData.Context);
            if (codes.Count > 0)
            {
                var inactive = eventData.Context.Set<Branch>().AsNoTracking()
                    .Where(b => b.Inactive && codes.Contains(b.Code!))
                    .Select(b => new { b.Code, b.BranchName })
                    .FirstOrDefault();
                if (inactive is not null) throw Blocked(inactive.Code, inactive.BranchName);
            }
        }

        return base.SavingChanges(eventData, result);
    }

    /// <summary>Filiais escolhidas nesta gravação: registro novo, ou BranchCode diferente do gravado.</summary>
    private static HashSet<string> ChosenBranchCodes(DbContext context)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified) || Exempt(entry)) continue;
            var property = entry.Metadata.FindProperty(BranchCodeProperty);
            if (property is null || property.ClrType != typeof(string)) continue;

            var member = entry.Property(BranchCodeProperty);
            if (member.CurrentValue is not string code || string.IsNullOrWhiteSpace(code)) continue;
            if (entry.State == EntityState.Modified &&
                string.Equals(member.OriginalValue as string, code, StringComparison.OrdinalIgnoreCase)) continue;

            codes.Add(code);
        }
        return codes;
    }

    private static bool Exempt(EntityEntry entry)
    {
        var type = entry.Metadata.ClrType;
        return type.Name.StartsWith(nameof(Branch), StringComparison.Ordinal)
               || type.Name == "UserSession"
               || type.Name.StartsWith("LegacyNfe", StringComparison.Ordinal);
    }

    private static DefaultException Blocked(string? code, string name) =>
        new($"A filial {code} - {name} está inativa e não pode ser escolhida.");

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SuppressDepth.Value--;
        }
    }
}
