using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Nota de crédito de fornecedor (A/P Credit Memo) do SAP Business One (tabela ORPC): a nota da devolução de compra.
/// Somente leitura. Colunas conferidas na base de teste do cliente (GAC-1226 fatia 5). O DocEntry é uma sequência PRÓPRIA
/// de ORPC: o mesmo número pode existir em OPCH para outro documento.
/// </summary>
[Table("ORPC")]
public class SapPurchaseCreditNote
{
    [Key]
    [Column("DocEntry")]
    public int DocEntry { get; set; }

    [Column("DocNum")]
    public int DocNum { get; set; }

    /// <summary>Data de lançamento.</summary>
    [Column("DocDate", TypeName = "DATETIME")]
    public DateTime DocDate { get; set; }

    /// <summary>Data do documento.</summary>
    [Column("TaxDate", TypeName = "DATETIME")]
    public DateTime? TaxDate { get; set; }

    /// <summary>Modelo do documento fiscal.</summary>
    [Column("Model", TypeName = "NVARCHAR(6)")]
    public string? Model { get; set; }

    /// <summary>Data da última alteração da nota no SAP (o cancelamento a atualiza).</summary>
    [Column("UpdateDate", TypeName = "DATETIME")]
    public DateTime? UpdateDate { get; set; }

    [Column("CardCode", TypeName = "NVARCHAR(15)")]
    public string? CardCode { get; set; }

    [Column("BPLId")]
    public int? BPLId { get; set; }

    /// <summary>CANCELED: 'N' normal, 'Y' cancelada, 'C' linha de estorno.</summary>
    [Column("CANCELED", TypeName = "CHAR(1)")]
    public string? Canceled { get; set; }

    [Column("Serial")]
    public int? Serial { get; set; }

    [Column("SeriesStr", TypeName = "NVARCHAR(3)")]
    public string? SeriesStr { get; set; }

    /// <summary>DocEntry do esboço (ODRF) de que a nota nasceu.</summary>
    [Column("draftKey")]
    public int? DraftKey { get; set; }

    [Column("DocTotal", TypeName = "NUMERIC(19,6)")]
    public decimal? DocTotal { get; set; }

    /// <summary>Sequência de numeração (ORPC.SeqCode, smallint).</summary>
    [Column("SeqCode")]
    public short? SequenceCode { get; set; }

    /// <summary>Total retido na nota (ORPC.WTSum).</summary>
    [Column("WTSum", TypeName = "NUMERIC(19,6)")]
    public decimal? WithheldTotal { get; set; }

    /// <summary>Chave de acesso da NF-e (campo de usuário ORPC.U_ChaveAcesso).</summary>
    [Column("U_ChaveAcesso")]
    public string? AccessKey { get; set; }

    [Column("Comments", TypeName = "NVARCHAR(254)")]
    public string? Comments { get; set; }

    /// <summary>Tipo do documento base (18 = OPCH), quando a nota é copiada de uma.</summary>
    [Column("BaseType")]
    public int? BaseType { get; set; }

    [Column("BaseEntry")]
    public int? BaseEntry { get; set; }
}
