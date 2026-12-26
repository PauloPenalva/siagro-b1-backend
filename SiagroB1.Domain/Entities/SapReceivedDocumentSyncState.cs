using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Estado da cópia das NF-e recebidas do add-on fiscal para <see cref="ReceivedDfe"/> (GAC-1226, só SAPB1).
/// Linha única (<see cref="Key"/> = 1) por banco de empresa.
/// </summary>
[Table("SAP_RECEIVED_DOCUMENT_SYNC_STATE")]
public class SapReceivedDocumentSyncState
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Key { get; set; } = 1;

    /// <summary>Último Id lido de DocReceived.</summary>
    public long LastDocumentId { get; set; }

    /// <summary>Último Id lido de DocReceivedEventHist.</summary>
    public long LastEventId { get; set; }

    /// <summary>Último Id lido de DocReceivedHist.</summary>
    public long LastStatusHistoryId { get; set; }

    /// <summary>
    /// Último <see cref="ReceivedDfe.AddonDocumentId"/> da releitura em rodízio das notas ainda não lançadas; 0 = do começo.
    /// </summary>
    public long RecheckCursor { get; set; }

    /// <summary>Data de início usada para posicionar os cursores.</summary>
    public DateTime? StartDate { get; set; }

    public DateTime? LastRunAt { get; set; }

    public DateTime? LastSuccessAt { get; set; }

    [Column(TypeName = "NVARCHAR(500)")]
    public string? LastError { get; set; }
}
