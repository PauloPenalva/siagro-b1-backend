using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Vínculo de cobertura fiscal da compra (GAC-1226 A1) como a tela mostra. Kg e R$ sempre positivos: o sentido vem do tipo
/// da NF (<see cref="InvoiceType"/>). Natureza, situação e origem como enum (serializam pelo nome).
/// </summary>
public class PurchaseCoverageLinkDto
{
    public Guid Key { get; set; }
    public Guid PurchaseInvoiceItemKey { get; set; }
    public Guid PurchaseInvoiceKey { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;

    /// <summary>"número-série" da NF; sem número fiscal, o número interno do documento.</summary>
    public string TaxDocument { get; set; } = string.Empty;

    /// <summary>Nome do <c>PurchaseInvoiceType</c> (Normal, Return...).</summary>
    public string InvoiceType { get; set; } = string.Empty;

    public Guid PurchaseContractKey { get; set; }
    public string ContractCode { get; set; } = string.Empty;
    public Guid? StorageTransactionKey { get; set; }
    public string? StorageTransactionCode { get; set; }
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }

    /// <summary><c>FutureDeliveryInvoice</c> = vínculo da NF mãe de entrega futura: aparece na lista, fora das somas de coberto.</summary>
    public FiscalCoverageKind Kind { get; set; }

    public FiscalCoverageStatus Status { get; set; }
    public FiscalCoverageOrigin Origin { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
    public Guid? ReplacesLinkKey { get; set; }

    /// <summary>Código do título firme gerado por este vínculo (não cancelado); nulo sem firme.</summary>
    public string? FirmDocumentCode { get; set; }
}

/// <summary>Plano de cobertura (NF de produtor sem contranota): quanto da linha o usuário pretende cobrir.</summary>
public class PurchaseCoveragePlanDto
{
    public Guid Key { get; set; }
    public Guid PurchaseInvoiceItemKey { get; set; }
    public Guid PurchaseContractKey { get; set; }
    public string ContractCode { get; set; } = string.Empty;
    public Guid? StorageTransactionKey { get; set; }
    public string? StorageTransactionCode { get; set; }
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
}

/// <summary>
/// Linha da NF e quanto dela já está coberto (vínculos vivos + planos), em kg e R$. Sem fator de kg para a unidade, o kg da
/// linha é nulo e o disponível, 0.
/// </summary>
public class PurchaseCoverageLineDto
{
    public Guid PurchaseInvoiceItemKey { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string UnitOfMeasureCode { get; set; } = string.Empty;
    public decimal? QuantityKg { get; set; }
    public decimal Amount { get; set; }
    public decimal LinkedQuantity { get; set; }
    public decimal LinkedAmount { get; set; }
    public decimal AvailableQuantity { get; set; }
    public decimal AvailableAmount { get; set; }
    public Guid? PurchaseContractKey { get; set; }
    public string? ContractCode { get; set; }
}

/// <summary>
/// Cobertura de um Documento de Entrada. <see cref="Carrier"/>: <c>Self</c> (a própria linha), <c>CounterNote</c> (a contranota
/// carrega; só leitura), <c>Plan</c> (plano de cobertura) ou <c>None</c> (chave desligada ou documento que não carrega).
/// </summary>
public class PurchaseCoverageInvoiceDto
{
    public bool Enabled { get; set; }
    public string Carrier { get; set; } = "None";

    /// <summary>Por que o documento não carrega cobertura (<c>Carrier = None</c> com a chave ligada).</summary>
    public string? Refusal { get; set; }

    public Guid? CounterNoteKey { get; set; }
    public string? CounterNoteNumber { get; set; }
    public List<PurchaseCoverageLineDto> Lines { get; set; } = [];
    public List<PurchaseCoverageLinkDto> Links { get; set; } = [];
    public List<PurchaseCoveragePlanDto> Plans { get; set; } = [];

    /// <summary>Entrega futura: na NF mãe, o saldo dela; na remessa, o da NF mãe que ela aponta; nos outros documentos, nulo.</summary>
    public PurchaseFutureDeliveryBalance? FutureDelivery { get; set; }
}

/// <summary>Contrato que a linha pode cobrir. <see cref="IsLineContract"/>: é o contrato informado na linha da NF.</summary>
public class PurchaseCoverageContractOptionDto
{
    public Guid PurchaseContractKey { get; set; }
    public string Code { get; set; } = string.Empty;
    public string ItemCode { get; set; } = string.Empty;
    public bool IsLineContract { get; set; }
}

/// <summary>Entrega (romaneio) num contrato de compra: alocado, coberto por NF, pendente e saldo, em kg.</summary>
public class PurchaseCoverageDeliveryDto
{
    public Guid StorageTransactionKey { get; set; }
    public string Code { get; set; } = string.Empty;
    public DateTime? Date { get; set; }
    public string TypeName { get; set; } = string.Empty;
    public decimal AllocatedQuantity { get; set; }
    public decimal CoveredQuantity { get; set; }
    public decimal PendingQuantity { get; set; }
    public decimal BalanceQuantity { get; set; }

    /// <summary>Números fiscais ("número-série") das NFs que cobrem a entrega, separados por ", ".</summary>
    public string InvoiceNumbers { get; set; } = string.Empty;
}

/// <summary>
/// Visão do contrato de compra (GAC-1226 §12). Kg e R$ com sinal (devolução, negativa). R$ do entregue só com contrato em R$ e
/// preço por kg conhecido; sem isso, <see cref="PricePerKg"/>, <see cref="DeliveredAmount"/> e <see cref="BalanceAmount"/> são nulos.
/// </summary>
public class PurchaseCoverageContractDto
{
    public Guid PurchaseContractKey { get; set; }
    public decimal ContractedQuantity { get; set; }
    public decimal DeliveredQuantity { get; set; }
    public decimal CoveredQuantity { get; set; }
    public decimal PendingQuantity { get; set; }
    public decimal BalanceQuantity { get; set; }

    /// <summary>Kg dos vínculos vivos sem romaneio (cobrem o contrato, não uma entrega), sem os da NF mãe de entrega futura.</summary>
    public decimal ContractOnlyQuantity { get; set; }

    public decimal? PricePerKg { get; set; }
    public decimal? DeliveredAmount { get; set; }
    public decimal CoveredAmount { get; set; }
    public decimal PendingAmount { get; set; }
    public decimal? BalanceAmount { get; set; }
    public List<PurchaseCoverageDeliveryDto> Deliveries { get; set; } = [];
    public List<PurchaseCoverageLinkDto> Links { get; set; } = [];

    /// <summary>O saldo de cada NF mãe de entrega futura com vínculo vigente no contrato.</summary>
    public IReadOnlyList<PurchaseFutureDeliveryBalance> FutureDelivery { get; set; } = [];
}
