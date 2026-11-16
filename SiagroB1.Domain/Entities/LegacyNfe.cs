using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// NF-e emitida pelo sistema legado (Caché), importada só para consulta/histórico. Não participa de nenhum fluxo fiscal
/// novo. A chave de acesso é única: reimportar a mesma nota não duplica.
/// </summary>
[Table("LEGACY_NFES")]
[Index(nameof(AccessKey), IsUnique = true)]
[Index(nameof(IssuerTaxId), nameof(IssueDate))]
public class LegacyNfe : BaseEntity
{
    [Column(TypeName = "VARCHAR(14)")]
    public string IssuerTaxId { get; set; } = string.Empty;

    [Column(TypeName = "VARCHAR(200)")]
    public string IssuerName { get; set; } = string.Empty;

    [Column(TypeName = "VARCHAR(20)")]
    public string? BranchCode { get; set; }

    public int Number { get; set; }

    public int Series { get; set; }

    public DateTime IssueDate { get; set; }

    [Column(TypeName = "VARCHAR(44)")]
    public string AccessKey { get; set; } = string.Empty;

    [Column(TypeName = "VARCHAR(20)")]
    public string? Protocol { get; set; }

    public LegacyNfeStatus Status { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? RecipientName { get; set; }

    [Column(TypeName = "VARCHAR(14)")]
    public string? RecipientTaxId { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? UsageName { get; set; }

    [Column(TypeName = "DECIMAL(18,2) DEFAULT 0")]
    public decimal TotalAmount { get; set; }

    [Column(TypeName = "VARCHAR(2000)")]
    public string? AdditionalInfo { get; set; }

    [Column(TypeName = "NVARCHAR(MAX)")]
    public string? Xml { get; set; }

    /// <summary>
    /// Só existe na projeção da consulta (a lista nunca carrega o XML, que é nvarchar(max)). [NotMapped] tira a
    /// propriedade do EDM, então o ODataConfigurations a readiciona à mão.
    /// </summary>
    [NotMapped]
    public bool HasXml { get; set; }

    public virtual ICollection<LegacyNfeItem> Items { get; set; } = new List<LegacyNfeItem>();

    public virtual ICollection<LegacyNfeEvent> Events { get; set; } = new List<LegacyNfeEvent>();
}
