using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Plano de cobertura fiscal da compra (GAC-1226): quanto de uma linha de NF de compra o usuário pretende
/// cobrir em um contrato (e, opcionalmente, em um romaneio). O plano some com a linha; o vínculo
/// (<see cref="FiscalCoverageLink"/>) nasce dele. Quantidade e valor sempre positivos.
/// </summary>
[Table("PURCHASE_COVERAGE_PLANS")]
public class PurchaseCoveragePlan
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Key { get; set; }

    public Guid PurchaseInvoiceItemKey { get; set; }
    public PurchaseInvoiceItem? PurchaseInvoiceItem { get; set; }

    public Guid PurchaseContractKey { get; set; }
    public PurchaseContract? PurchaseContract { get; set; }

    public Guid? StorageTransactionKey { get; set; }
    public StorageTransaction? StorageTransaction { get; set; }

    [Column(TypeName = "DECIMAL(18,3)")]
    public decimal Quantity { get; set; }

    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal Amount { get; set; }

    public DateTime CreatedAt { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string CreatedBy { get; set; } = string.Empty;
}
