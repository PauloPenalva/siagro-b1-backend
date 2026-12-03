using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>Código de retenção de imposto do SAP (OWHT). Somente leitura.</summary>
[Table("OWHT")]
public class SapWithholdingTaxCode
{
    [Key]
    [Column("WTCode", TypeName = "NVARCHAR(4)")]
    public string WTCode { get; set; } = string.Empty;

    [Column("WTName", TypeName = "NVARCHAR(50)")]
    public string? WTName { get; set; }

    [Column("Rate", TypeName = "NUMERIC(19,6)")]
    public decimal? Rate { get; set; }

    /// <summary>'Y' quando o código está inativo.</summary>
    [Column("Inactive", TypeName = "CHAR(1)")]
    public string? Inactive { get; set; }
}
