using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Documento fiscal eletrônico destinado à filial, obtido pela Distribuição de DF-e da SEFAZ (só STANDALONE).
/// Único por (BranchCode, AccessKey). O XML completo só existe depois da ciência/confirmação.
/// </summary>
[Table("RECEIVED_DFES")]
public class ReceivedDfe
{
    [Key]
    public int Id { get; set; }

    [Column(TypeName = "VARCHAR(14)")]
    public required string BranchCode { get; set; }

    [Column(TypeName = "VARCHAR(44)")]
    public required string AccessKey { get; set; }

    public long Nsu { get; set; }

    [Column(TypeName = "VARCHAR(14)")]
    public string? IssuerTaxId { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? IssuerName { get; set; }

    public DateTimeOffset? IssueDate { get; set; }

    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal? TotalValue { get; set; }

    public DfeInvoiceSituation Situation { get; set; } = DfeInvoiceSituation.Authorized;

    public DfeManifestationStatus ManifestationStatus { get; set; } = DfeManifestationStatus.None;

    public DateTimeOffset? ManifestedAt { get; set; }

    [Column(TypeName = "VARCHAR(30)")]
    public string? ManifestationProtocol { get; set; }

    [Column(TypeName = "VARCHAR(255)")]
    public string? ManifestationJustification { get; set; }

    [Column(TypeName = "NVARCHAR(MAX)")]
    public string? ManifestationProcEventXml { get; set; }

    [Column(TypeName = "NVARCHAR(MAX)")]
    public string? Xml { get; set; }

    public DateTimeOffset? XmlDownloadedAt { get; set; }

    /// <summary>Documento de Entrada gerado a partir deste DF-e, quando houver.</summary>
    public int? PurchaseInvoiceDocEntry { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    // --- Cópia das NF-e recebidas pelo add-on fiscal do SAP (GAC-1226, só SAPB1). Os padrões deixam as linhas
    // da Distribuição de DF-e (STANDALONE) como estão. ---

    public ReceivedDfeSource Source { get; set; } = ReceivedDfeSource.Sefaz;

    /// <summary>Id do documento no banco do add-on fiscal (DocReceived).</summary>
    public long? AddonDocumentId { get; set; }

    /// <summary>Situação do documento no add-on fiscal.</summary>
    public int? AddonStatusId { get; set; }

    public int? Number { get; set; }

    [Column(TypeName = "VARCHAR(3)")]
    public string? Series { get; set; }

    [Column(TypeName = "VARCHAR(10)")]
    public string? Cfop { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? OperationNature { get; set; }

    /// <summary>Parceiro do SAP correspondente ao emitente.</summary>
    [Column(TypeName = "VARCHAR(15)")]
    public string? CardCode { get; set; }

    /// <summary>Quando a confirmação da operação foi aceita.</summary>
    public DateTimeOffset? OperationConfirmedAt { get; set; }

    /// <summary>DocEntry da nota no SAP, quando já lançada.</summary>
    public int? SapDocEntry { get; set; }

    /// <summary>Tipo de objeto do documento no SAP.</summary>
    public int? SapDocType { get; set; }

    /// <summary>A nota no SAP ainda é um rascunho.</summary>
    public bool SapIsDraft { get; set; }

    /// <summary>Espelho da coluna do SAP, por isso sem fuso.</summary>
    public DateTime? SapPostedAt { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string? SapPostedBy { get; set; }

    public ReceivedDfeCoverageSituation CoverageSituation { get; set; }

    /// <summary>Papel na entrega futura da compra (GAC-1226 parte B).</summary>
    public PurchaseFutureDeliveryRole FutureDeliveryRole { get; set; }
}
