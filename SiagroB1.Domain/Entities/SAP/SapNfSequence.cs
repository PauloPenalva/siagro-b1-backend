using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Sequência de numeração de NF do SAP (NFN1), somente leitura. A tabela tem uma linha por tipo de
/// documento para a mesma sequência, então não há chave de coluna única: mapeada sem chave e lida
/// sempre com DISTINCT. Conferido no banco real em 27/11/2026 (SeqCode smallint, SeqName nvarchar(8)).
/// </summary>
[Keyless]
[Table("NFN1")]
public class SapNfSequence
{
    [Column("SeqCode")]
    public short SeqCode { get; set; }

    [Column("SeqName", TypeName = "NVARCHAR(100)")]
    public string? SeqName { get; set; }

    /// <summary>Filial (BPLId) da sequência; nula = da empresa toda. NFN1.BPLId int, conferido no banco real.</summary>
    [Column("BPLId")]
    public int? BPLId { get; set; }
}
