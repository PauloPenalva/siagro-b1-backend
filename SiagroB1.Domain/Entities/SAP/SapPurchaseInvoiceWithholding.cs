using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Retenção de imposto da A/P Invoice do SAP (tabela PCH5). Somente leitura. A chave primária real é
/// (AbsEntry, LineNum), não (AbsEntry, WTCode) (conferido na base de teste): AbsEntry é o DocEntry da nota.
/// </summary>
[Table("PCH5")]
public class SapPurchaseInvoiceWithholding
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
