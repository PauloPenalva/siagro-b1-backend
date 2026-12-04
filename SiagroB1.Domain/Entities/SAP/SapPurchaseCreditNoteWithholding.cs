using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>Retenção de imposto da A/P Credit Memo do SAP (tabela RPC5). Somente leitura. Chave (AbsEntry, LineNum); AbsEntry é o DocEntry da nota.</summary>
[Table("RPC5")]
public class SapPurchaseCreditNoteWithholding
{
    [Column("AbsEntry")]
    public int AbsEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    [Column("WTCode", TypeName = "NVARCHAR(4)")]
    public string WTCode { get; set; } = string.Empty;

    [Column("Rate", TypeName = "NUMERIC(19,6)")]
    public decimal? Rate { get; set; }

    [Column("TaxbleAmnt", TypeName = "NUMERIC(19,6)")]
    public decimal? TaxbleAmnt { get; set; }

    [Column("WTAmnt", TypeName = "NUMERIC(19,6)")]
    public decimal? WTAmnt { get; set; }

    [Column("Category", TypeName = "CHAR(1)")]
    public string? Category { get; set; }
}
