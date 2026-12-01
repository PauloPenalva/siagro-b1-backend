using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Imposto da linha da A/P Invoice do SAP (tabela PCH4): uma linha por linha do documento por tipo de imposto. Somente
/// leitura. O nome do imposto vem de <see cref="SapSalesTaxType"/> (OSTT.AbsId = staType).
/// </summary>
/// <remarks>
/// Chave declarada (DocEntry, LineNum, StaType): as colunas conferidas na base de teste não incluem GroupNum, então ele
/// não é mapeado (coluna mapeada que não existe só estoura contra o banco real).
/// <para>
/// <b>Essa chave NÃO é única no dado real</b>: as linhas de despesa adicional do documento repetem (DocEntry, LineNum,
/// StaType) no PCH4. Por isso a entidade só pode ser lida <b>sem rastreamento</b> (<c>AsNoTracking</c>) e <b>por
/// projeção</b> (<c>Select</c> para um tipo próprio): com rastreamento, o EF juntaria as linhas repetidas numa só
/// instância pela chave e perderia imposto sem erro. Nunca gravar, anexar nem usar <c>Find</c>.
/// </para>
/// </remarks>
[Table("PCH4")]
public class SapPurchaseInvoiceLineTax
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
