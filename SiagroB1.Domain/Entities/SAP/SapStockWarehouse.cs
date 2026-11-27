using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Depósito de estoque do SAP (OWHS), somente leitura. NÃO CONFERIDO no banco real: nomes e tipos
/// tirados do esquema padrão do SAP B1 (note o <c>BPLid</c> com "id" minúsculo).
/// </summary>
[Table("OWHS")]
public class SapStockWarehouse
{
    [Key]
    [Column("WhsCode", TypeName = "NVARCHAR(8)")]
    public required string WhsCode { get; set; }

    [Column("WhsName", TypeName = "NVARCHAR(100)")]
    public string? WhsName { get; set; }

    /// <summary>Filial (BPL) do depósito.</summary>
    [Column("BPLid")]
    public int? BPLId { get; set; }

    /// <summary>OWHS.Inactive — 'Y'/'N'.</summary>
    [Column("Inactive", TypeName = "CHAR(1)")]
    public string? Inactive { get; set; }
}
