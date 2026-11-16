using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Invoices;

/// <summary>Histórico de NF-e do sistema legado (Caché): nomes das tabelas e unicidade da chave de acesso.</summary>
public class LegacyNfeModelTests
{
    private static AppDbContext NewContext() => new(TestDb.Options(Guid.NewGuid().ToString()));

    [Fact]
    public void AccessKey_is_unique()
    {
        using var context = NewContext();

        var indexes = context.Model.FindEntityType(typeof(LegacyNfe))!.GetIndexes();

        Assert.Contains(indexes, i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(new[] { nameof(LegacyNfe.AccessKey) }));
    }

    [Fact]
    public void Tables_have_the_expected_names()
    {
        // Provedor relacional só para montar o modelo (nada conecta): o InMemory não expõe nome de tabela.
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=model_only;").Options);

        Assert.Equal(
            new[] { "LEGACY_NFES", "LEGACY_NFE_ITEMS", "LEGACY_NFE_EVENTS" },
            new[] { typeof(LegacyNfe), typeof(LegacyNfeItem), typeof(LegacyNfeEvent) }
                .Select(t => context.Model.FindEntityType(t)!.GetTableName()).ToArray());
    }
}
