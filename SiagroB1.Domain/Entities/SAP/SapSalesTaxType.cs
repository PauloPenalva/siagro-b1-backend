using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>Tipo de imposto do SAP (tabela OSTT). Somente leitura. Nomes vistos na base de teste: ICMS, IPI, PIS, COFINS.</summary>
[Table("OSTT")]
public class SapSalesTaxType
{
    [Key]
    [Column("AbsId")]
    public int AbsId { get; set; }

    [Column("Name", TypeName = "NVARCHAR(50)")]
    public string? Name { get; set; }
}
