using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

/// <summary>Evento fiscal (cancelamento, CC-e, inutilização) de uma NF-e do legado.</summary>
[Table("LEGACY_NFE_EVENTS")]
[Index(nameof(LegacyNfeKey))]
public class LegacyNfeEvent : BaseEntity
{
    [ForeignKey(nameof(LegacyNfe))]
    public Guid LegacyNfeKey { get; set; }

    public virtual LegacyNfe? LegacyNfe { get; set; }

    public LegacyNfeEventType Type { get; set; }

    public int Sequence { get; set; }

    public DateTime EventDate { get; set; }

    [Column(TypeName = "VARCHAR(1000)")]
    public string? Description { get; set; }

    [Column(TypeName = "NVARCHAR(MAX)")]
    public string? Xml { get; set; }
}
