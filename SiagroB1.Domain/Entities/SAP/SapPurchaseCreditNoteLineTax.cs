using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Imposto da linha da A/P Credit Memo do SAP (tabela RPC4). Somente leitura. A chave real é (DocEntry, LineSeq), mas a
/// LineSeq não é mapeada (como na PCH4, a chave declarada repete no dado real): ler só sem rastreamento e por projeção.
/// </summary>
[Table("RPC4")]
public class SapPurchaseCreditNoteLineTax
{
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    /// <summary>Tipo do imposto (OSTT.AbsId).</summary>
    [Column("staType")]
    public int StaType { get; set; }

    [Column("StaCode", TypeName = "NVARCHAR(8)")]
    public string? StaCode { get; set; }

    [Column("TaxRate", TypeName = "NUMERIC(19,6)")]
    public decimal? TaxRate { get; set; }

    [Column("BaseSum", TypeName = "NUMERIC(19,6)")]
    public decimal? BaseSum { get; set; }

    [Column("TaxSum", TypeName = "NUMERIC(19,6)")]
    public decimal? TaxSum { get; set; }
}
