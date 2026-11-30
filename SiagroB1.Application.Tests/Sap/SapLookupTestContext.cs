using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// SapErpDbContext em memória. A NFN1 é mapeada sem chave em produção e o provider InMemory não deixa
/// inserir entidade sem chave; só aqui ela ganha uma chave sombra gerada (linhas repetidas continuam
/// permitidas, como na tabela real). O mapeamento de produção não é enfraquecido por causa disso.
/// </summary>
public class SapLookupTestContext(DbContextOptions<SapErpDbContext> options) : SapErpDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var sequences = modelBuilder.Entity<SapNfSequence>();
        sequences.Property<int>("TestRowId").ValueGeneratedOnAdd();
        sequences.HasKey("TestRowId");
    }

    public static SapLookupTestContext Create(IEnumerable<SapNfSequence>? sequences = null, IEnumerable<SapPaymentTerm>? paymentTerms = null)
    {
        var context = new SapLookupTestContext(
            new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

        if (sequences is not null)
        {
            context.NfSequences.AddRange(sequences);
            context.SaveChanges();
        }

        if (paymentTerms is not null)
        {
            context.PaymentTerms.AddRange(paymentTerms);
            context.SaveChanges();
        }

        return context;
    }
}
