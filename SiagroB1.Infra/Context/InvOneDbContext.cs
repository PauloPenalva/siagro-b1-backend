using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Infra.Context;

/// <summary>Banco do add-on fiscal InvOne (DBInvOne). Somente leitura, sem migrations.</summary>
public class InvOneDbContext(DbContextOptions<InvOneDbContext> options) : DbContext(options)
{
    public DbSet<InvOneProcess> Processes { get; set; }

    /// <summary>Histórico dos processos (motivo da rejeição).</summary>
    public DbSet<InvOneProcessHist> ProcessHists { get; set; }

    /// <summary>Empresas do InvOne: CompanyId x banco da empresa no SAP.</summary>
    public DbSet<InvOneSettingCompany> SettingCompanies { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureReadOnly(modelBuilder.Entity<InvOneProcess>());
        ConfigureReadOnly(modelBuilder.Entity<InvOneProcessHist>());
        ConfigureReadOnly(modelBuilder.Entity<InvOneSettingCompany>());
    }

    private void ConfigureReadOnly<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity)
        where T : class
    {
        if (Database.IsSqlServer())
        {
            // No SQL Server as tabelas são lidas sem chave e todas as colunas são anuláveis: uma chave no
            // modelo tornaria a coluna obrigatória e um NULL derrubaria a leitura inteira.
            entity.HasNoKey();
        }
        else
        {
            // Só para os testes (provider em memória não aceita entidade sem chave). A chave é uma
            // propriedade sombra gerada pelo EF, então nenhuma coluna real vira chave.
            entity.Property<Guid>("RowId").ValueGeneratedOnAdd();
            entity.HasKey("RowId");
        }
    }
}
