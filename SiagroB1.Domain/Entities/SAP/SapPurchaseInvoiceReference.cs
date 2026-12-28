using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Documento referenciado pela A/P Invoice do SAP (tabela PCH21, a "Referência NF" que o fiscal preenche). Somente leitura.
/// Chave (DocEntry, LineNum, RefType), como no SAP. Na remessa de entrega futura é a única ligação com a NF mãe: ela não é copiada da mãe.
/// </summary>
[Table("PCH21")]
public class SapPurchaseInvoiceReference
{
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    /// <summary>Tipo da referência; faz parte da chave da tabela.</summary>
    [Column("RefType", TypeName = "CHAR(1)")]
    public string RefType { get; set; } = string.Empty;

    /// <summary>DocEntry do documento referenciado, na tabela do tipo em <see cref="RefObjType"/>.</summary>
    [Column("RefDocEntr")]
    public int? RefDocEntr { get; set; }

    /// <summary>Tipo do documento referenciado ('18' = nota de entrada).</summary>
    [Column("RefObjType", TypeName = "NVARCHAR(20)")]
    public string? RefObjType { get; set; }

    /// <summary>Chave de acesso da NF-e.</summary>
    [Column("AccessKey", TypeName = "NVARCHAR(100)")]
    public string? AccessKey { get; set; }

    /// <summary>Chave de acesso da NF-e referenciada.</summary>
    [Column("RefAccKey", TypeName = "NVARCHAR(100)")]
    public string? RefAccKey { get; set; }
}
