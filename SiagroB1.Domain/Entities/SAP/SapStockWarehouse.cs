using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Depósito de estoque do SAP (OWHS), somente leitura. Conferido no banco real em 27/11/2026: nomes e tipos
/// (WhsCode nvarchar(8), WhsName, BPLid int — note o "id" minúsculo —, Inactive char(1)).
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
