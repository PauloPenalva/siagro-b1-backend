using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Sequência de numeração de NF do SAP (NFN1), somente leitura. A tabela tem uma linha por tipo de
/// documento para a mesma sequência, então não há chave de coluna única: mapeada sem chave e lida
/// sempre com DISTINCT. NÃO CONFERIDO no banco real: tipos tirados do esquema padrão do SAP B1.
/// </summary>
[Keyless]
[Table("NFN1")]
public class SapNfSequence
{
    [Column("SeqCode")]
    public short SeqCode { get; set; }

    [Column("SeqName", TypeName = "NVARCHAR(100)")]
    public string? SeqName { get; set; }
}
