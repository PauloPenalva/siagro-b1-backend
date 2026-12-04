using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Linha da A/P Credit Memo do SAP (tabela RPC1). Somente leitura. Chave (DocEntry, LineNum). Traz o vínculo com a linha
/// da nota de origem (BaseType 18 = OPCH, BaseEntry, BaseLine).
/// </summary>
[Table("RPC1")]
public class SapPurchaseCreditNoteLine
{
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    [Column("ItemCode", TypeName = "NVARCHAR(50)")]
    public string? ItemCode { get; set; }

    [Column("Quantity", TypeName = "NUMERIC(19,6)")]
    public decimal? Quantity { get; set; }

    [Column("LineTotal", TypeName = "NUMERIC(19,6)")]
    public decimal? LineTotal { get; set; }

    [Column("TaxCode", TypeName = "NVARCHAR(8)")]
    public string? TaxCode { get; set; }

    [Column("CFOPCode", TypeName = "NVARCHAR(6)")]
    public string? CfopCode { get; set; }

    [Column("CSTCode", TypeName = "NVARCHAR(6)")]
    public string? CstCode { get; set; }

    [Column("CSTfPIS", TypeName = "NVARCHAR(2)")]
    public string? CstPis { get; set; }

    [Column("CSTfCOFINS", TypeName = "NVARCHAR(2)")]
    public string? CstCofins { get; set; }

    [Column("Usage")]
    public int? Usage { get; set; }

    /// <summary>Tipo do documento base da linha (18 = OPCH).</summary>
    [Column("BaseType")]
    public int? BaseType { get; set; }

    [Column("BaseEntry")]
    public int? BaseEntry { get; set; }

    [Column("BaseLine")]
    public int? BaseLine { get; set; }
}
