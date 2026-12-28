using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Documento referenciado pela A/P Invoice do SAP (tabela PCH21, a "Referência NF" que o fiscal preenche). Somente leitura.
/// Chave (DocEntry, LineNum). Na remessa de entrega futura é a única ligação com a NF mãe: ela não é copiada da mãe.
/// </summary>
[Table("PCH21")]
public class SapPurchaseInvoiceReference
{
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    /// <summary>DocEntry do documento referenciado, na tabela do tipo em <see cref="RefObjType"/>.</summary>
    [Column("RefDocEntr")]
    public int? RefDocEntr { get; set; }

    /// <summary>Tipo do documento referenciado ('18' = nota de entrada).</summary>
    [Column("RefObjType", TypeName = "NVARCHAR(20)")]
    public string? RefObjType { get; set; }

    /// <summary>Chave de acesso da NF-e.</summary>
    [Column("AccessKey")]
    public string? AccessKey { get; set; }

    /// <summary>Chave de acesso da NF-e referenciada.</summary>
    [Column("RefAccKey")]
    public string? RefAccKey { get; set; }
}
