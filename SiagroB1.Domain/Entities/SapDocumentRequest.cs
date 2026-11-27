using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Registro de cada escrita feita no SAP pela Service Layer (GAC-1226 parte B): permite reconciliar uma chamada
/// cujo resultado ficou incerto, usando <see cref="Reference"/> como chave de busca no SAP.
/// </summary>
[Table("SAP_DOCUMENT_REQUESTS")]
public class SapDocumentRequest
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Key { get; set; }

    public SapRequestDocumentType DocumentType { get; set; }

    /// <summary>Chave do documento de origem (ex.: <c>SalesInvoice.Key</c>).</summary>
    public Guid DocumentKey { get; set; }

    public SapRequestOperation Operation { get; set; }

    /// <summary>Referência gravada no documento do SAP para localizá-lo depois.</summary>
    [Column(TypeName = "VARCHAR(12)")]
    public string Reference { get; set; } = string.Empty;

    public SapRequestStatus Status { get; set; }

    public int? SapDraftEntry { get; set; }

    public int? SapDocEntry { get; set; }

    [Column(TypeName = "VARCHAR(1000)")]
    public string? LastError { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string? CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
