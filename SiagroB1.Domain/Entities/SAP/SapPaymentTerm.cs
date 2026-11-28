using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Condição de pagamento do SAP (OCTG), somente leitura. Conferido no banco real em 28/11/2026: nomes e tipos
/// (GroupNum smallint, PymntGroup nvarchar(100)). O código pode ser negativo (-1 = "À Vista"; -2 também existe).
/// </summary>
[Table("OCTG")]
public class SapPaymentTerm
{
    /// <summary>Vira o PaymentConditionCode do complemento fiscal e o PaymentGroupCode do documento no SAP.</summary>
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Column("GroupNum")]
    public short GroupNum { get; set; }

    [Column("PymntGroup", TypeName = "NVARCHAR(100)")]
    public string? PymntGroup { get; set; }
}
