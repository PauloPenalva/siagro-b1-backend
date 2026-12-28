using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Nota fiscal de entrada (A/P Invoice) do SAP Business One (tabela OPCH). Somente leitura. Os tipos repetem os de
/// <see cref="SapInvoice"/> e foram conferidos na base de teste do cliente (GAC-1226 fatia 3). O DocEntry é uma sequência
/// PRÓPRIA de OPCH: o mesmo número pode existir em OINV/ORIN para outro documento.
/// </summary>
[Table("OPCH")]
public class SapPurchaseInvoice
{
    [Key]
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("DocNum")]
    public int DocNum { get; set; }

    /// <summary>Data de lançamento (entrada).</summary>
    [Column("DocDate", TypeName = "DATETIME")]
    public DateTime DocDate { get; set; }

    /// <summary>Data do documento (emissão da nota do fornecedor).</summary>
    [Column("TaxDate", TypeName = "DATETIME")]
    public DateTime? TaxDate { get; set; }

    /// <summary>Data da última alteração da nota no SAP (o cancelamento a atualiza).</summary>
    [Column("UpdateDate", TypeName = "DATETIME")]
    public DateTime? UpdateDate { get; set; }

    [Column("CardCode", TypeName = "NVARCHAR(15)")]
    public string? CardCode { get; set; }

    [Column("BPLId")]
    public int? BPLId { get; set; }

    /// <summary>
    /// CANCELED: 'N' normal, 'Y' cancelada, 'C' é a linha de estorno (draftKey nulo; repete Serial, SeriesStr e Comments
    /// da original — conferido na base de teste).
    /// </summary>
    [Column("CANCELED", TypeName = "CHAR(1)")]
    public string? Canceled { get; set; }

    /// <summary>Número da nota do fornecedor (Serial).</summary>
    [Column("Serial")]
    public int? Serial { get; set; }

    [Column("SeriesStr", TypeName = "NVARCHAR(3)")]
    public string? SeriesStr { get; set; }

    /// <summary>Modelo do documento fiscal ('39' = NF-e modelo 55).</summary>
    [Column("Model", TypeName = "NVARCHAR(6)")]
    public string? Model { get; set; }

    /// <summary>DocEntry do esboço (ODRF) de que a nota nasceu (OPCH.draftKey, int; nulo na linha de estorno).</summary>
    [Column("draftKey")]
    public int? DraftKey { get; set; }

    /// <summary>Total do documento (OPCH.DocTotal, numeric(19,6), anulável no esquema).</summary>
    [Column("DocTotal", TypeName = "NUMERIC(19,6)")]
    public decimal? DocTotal { get; set; }

    /// <summary>Sequência de numeração da nota (OPCH.SeqCode, smallint no esquema real).</summary>
    [Column("SeqCode")]
    public short? SequenceCode { get; set; }

    /// <summary>Total retido na nota (OPCH.WTSum, numeric(19,6)).</summary>
    [Column("WTSum", TypeName = "NUMERIC(19,6)")]
    public decimal? WithheldTotal { get; set; }

    /// <summary>Chave de acesso da NF-e (campo de usuário OPCH.U_ChaveAcesso, já existente no SAP; conferido no banco real).</summary>
    [Column("U_ChaveAcesso")]
    public string? AccessKey { get; set; }

    /// <summary>Marca de nota de entrega futura (OPCH.isIns): 'Y' é a NF mãe; nulo nas linhas antigas = não é.</summary>
    [Column("isIns", TypeName = "CHAR(1)")]
    public string? IsReserve { get; set; }
}
