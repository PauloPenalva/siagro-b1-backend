using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Empresa do add-on fiscal do SAP → filial do Siagro (GAC-1226, só SAPB1). O add-on não guarda o CNPJ da empresa: a cópia
/// das NF-e recebidas o tira do destinatário do XML de um documento dela e preenche esta tabela sozinha.
/// </summary>
[Table("SAP_ADDON_COMPANIES")]
public class SapAddonCompany
{
    /// <summary>CompanyId do add-on.</summary>
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int CompanyId { get; set; }

    /// <summary>CNPJ do destinatário lido do XML, só dígitos.</summary>
    [Column(TypeName = "VARCHAR(14)")]
    public string? RecipientTaxId { get; set; }

    /// <summary>Filial com esse CNPJ. Nula enquanto nenhuma corresponde.</summary>
    [Column(TypeName = "VARCHAR(14)")]
    public string? BranchCode { get; set; }

    public DateTime ResolvedAt { get; set; }
}
