using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

/// <summary>Item de uma NF-e do legado (histórico somente leitura).</summary>
[Table("LEGACY_NFE_ITEMS")]
[Index(nameof(LegacyNfeKey))]
public class LegacyNfeItem : BaseEntity
{
    [ForeignKey(nameof(LegacyNfe))]
    public Guid LegacyNfeKey { get; set; }

    public virtual LegacyNfe? LegacyNfe { get; set; }

    public int LineNumber { get; set; }

    [Column(TypeName = "VARCHAR(60)")]
    public string? ItemCode { get; set; }

    [Column(TypeName = "VARCHAR(500)")]
    public string Description { get; set; } = string.Empty;

    [Column(TypeName = "VARCHAR(4)")]
    public string? Cfop { get; set; }

    [Column(TypeName = "VARCHAR(4)")]
    public string? Cst { get; set; }

    [Column(TypeName = "DECIMAL(18,4) DEFAULT 0")]
    public decimal Quantity { get; set; }

    [Column(TypeName = "DECIMAL(18,4) DEFAULT 0")]
    public decimal UnitPrice { get; set; }

    [Column(TypeName = "DECIMAL(18,2) DEFAULT 0")]
    public decimal TotalAmount { get; set; }

    [Column(TypeName = "VARCHAR(10)")]
    public string? Unit { get; set; }
}
