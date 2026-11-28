using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Empresas do add-on InvOne (DBInvOne.dbo.SettingCompany). Somente leitura e só as colunas usadas, conferidas no banco
/// real em 27/11/2026: é por aqui que o InvOne separa as empresas do SAP — <c>Process.CompanyId</c> NÃO é o
/// <c>OINV.BPLId</c>, e o mesmo DBInvOne guarda a produção e a base de teste (<c>CompanyDb</c> = nome do banco da
/// empresa no SAP). Sem chave no SQL Server, como <see cref="InvOneProcess"/>.
/// </summary>
[Table("SettingCompany")]
public class InvOneSettingCompany
{
    public int? Id { get; set; }

    public int? CompanyId { get; set; }

    /// <summary>Banco da empresa no SAP (ex.: SBO_YOKOTOBI_PRD).</summary>
    public string? CompanyDb { get; set; }
}
