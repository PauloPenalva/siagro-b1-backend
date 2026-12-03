using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>Grupo de parceiros do SAP (OCRG). Somente leitura.</summary>
[Table("OCRG")]
public class SapPartnerGroup
{
    [Key]
    [Column("GroupCode")]
    public short GroupCode { get; set; }

    [Column("GroupName", TypeName = "NVARCHAR(100)")]
    public string GroupName { get; set; } = string.Empty;

    /// <summary>'C' cliente, 'S' fornecedor.</summary>
    [Column("GroupType", TypeName = "CHAR(1)")]
    public string? GroupType { get; set; }
}
