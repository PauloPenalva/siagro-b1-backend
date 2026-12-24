using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Vínculo de cobertura fiscal (GAC-1226): quanto de uma linha de NF de venda cobre uma entrega de um contrato.
/// Nunca altera saldo de contrato, liberação, armazém ou título. Nunca é apagado nem editado: só muda de
/// Pending para Active e para Reversed. Quantidade e valor levam sinal (devolução é negativa).
/// </summary>
[Table("FISCAL_COVERAGE_LINKS")]
public class FiscalCoverageLink
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Key { get; set; }

    /// <summary>Lado do vínculo; as linhas antigas e todo vínculo de venda são <see cref="FiscalCoverageSide.Sale"/>.</summary>
    public FiscalCoverageSide Side { get; set; }

    /// <summary>Linha da NF que cobre.</summary>
    /// <summary>Nula só no ajuste contábil, que não tem linha de NF.</summary>
    public Guid? SalesInvoiceItemKey { get; set; }
    public SalesInvoiceItem? SalesInvoiceItem { get; set; }

    /// <summary>Nula só no vínculo de compra (<see cref="Side"/> = Purchase).</summary>
    public Guid? SalesContractKey { get; set; }
    public SalesContract? SalesContract { get; set; }

    /// <summary>Entrega coberta: a linha do documento de saída que levou a mercadoria.</summary>
    /// <summary>Nula só no vínculo de compra (<see cref="Side"/> = Purchase).</summary>
    public Guid? DeliveryItemKey { get; set; }
    public SalesInvoiceItem? DeliveryItem { get; set; }

    public Guid? ShipmentLoadKey { get; set; }
    public ShipmentLoad? ShipmentLoad { get; set; }

    /// <summary>Linha da NF de compra coberta. Preenchida só no vínculo de compra (<see cref="Side"/> = Purchase).</summary>
    public Guid? PurchaseInvoiceItemKey { get; set; }
    public PurchaseInvoiceItem? PurchaseInvoiceItem { get; set; }

    /// <summary>Contrato de compra que a linha cobre. Preenchido só no vínculo de compra.</summary>
    public Guid? PurchaseContractKey { get; set; }
    public PurchaseContract? PurchaseContract { get; set; }

    /// <summary>Romaneio de entrada (armazenagem) coberto, quando o vínculo é por romaneio. Só no vínculo de compra.</summary>
    public Guid? StorageTransactionKey { get; set; }
    public StorageTransaction? StorageTransaction { get; set; }

    /// <summary>Kg coberto, com sinal.</summary>
    [Column(TypeName = "DECIMAL(18,3)")]
    public decimal Quantity { get; set; }

    /// <summary>R$ coberto (parte de <c>SalesInvoiceItem.Total</c>), com sinal.</summary>
    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal Amount { get; set; }

    public FiscalCoverageKind Kind { get; set; }
    public FiscalCoverageOrigin Origin { get; set; }
    public FiscalCoverageStatus Status { get; set; }

    public DateTime CreatedAt { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string CreatedBy { get; set; } = string.Empty;

    public DateTime? ReversedAt { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string? ReversedBy { get; set; }

    [Column(TypeName = "NVARCHAR(500)")]
    public string? ReversalReason { get; set; }

    /// <summary>Estornado por usuário: a sincronização não recria o vínculo.</summary>
    public bool ReversedManually { get; set; }

    /// <summary>Vínculo que este substitui (refazer após estorno).</summary>
    public Guid? ReplacesLinkKey { get; set; }

    /// <summary>Motivo do ajuste (complemento, devolução fiscal ou ajuste contábil).</summary>
    [Column(TypeName = "NVARCHAR(500)")]
    public string? AdjustmentReason { get; set; }

    /// <summary>Referência contábil do ajuste contábil.</summary>
    [Column(TypeName = "NVARCHAR(100)")]
    public string? AccountingReference { get; set; }
}
