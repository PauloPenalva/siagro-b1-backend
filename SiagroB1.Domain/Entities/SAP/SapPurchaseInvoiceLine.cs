using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>Linha da A/P Invoice do SAP (tabela PCH1). Somente leitura. Chave (DocEntry, LineNum).</summary>
[Table("PCH1")]
public class SapPurchaseInvoiceLine
{
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("LineNum")]
    public int LineNum { get; set; }

    [Column("ItemCode", TypeName = "NVARCHAR(50)")]
    public string? ItemCode { get; set; }

    /// <summary>Descrição do item na linha (PCH1.Dscription, grafia do SAP).</summary>
    [Column("Dscription")]
    public string? Description { get; set; }

    [Column("Quantity", TypeName = "NUMERIC(19,6)")]
    public decimal? Quantity { get; set; }

    /// <summary>Preço unitário da linha (PCH1.Price).</summary>
    [Column("Price", TypeName = "NUMERIC(19,6)")]
    public decimal? Price { get; set; }

    /// <summary>Unidade de medida da linha (PCH1.unitMsr).</summary>
    [Column("unitMsr")]
    public string? UnitOfMeasure { get; set; }

    [Column("LineTotal", TypeName = "NUMERIC(19,6)")]
    public decimal? LineTotal { get; set; }

    /// <summary>Código de imposto da linha (ex.: "1102-F01").</summary>
    [Column("TaxCode", TypeName = "NVARCHAR(8)")]
    public string? TaxCode { get; set; }

    [Column("CFOPCode", TypeName = "NVARCHAR(6)")]
    public string? CfopCode { get; set; }

    /// <summary>CST do ICMS no formato do SAP (ex.: "0.51").</summary>
    [Column("CSTCode", TypeName = "NVARCHAR(6)")]
    public string? CstCode { get; set; }

    [Column("CSTfPIS", TypeName = "NVARCHAR(2)")]
    public string? CstPis { get; set; }

    [Column("CSTfCOFINS", TypeName = "NVARCHAR(2)")]
    public string? CstCofins { get; set; }

    /// <summary>Utilização da linha (PCH1.Usage).</summary>
    [Column("Usage")]
    public int? Usage { get; set; }
}
