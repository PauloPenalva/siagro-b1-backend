using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Histórico de um processo fiscal do InvOne (DBInvOne.dbo.ProcessHist). Somente leitura e só as colunas usadas,
/// conferidas no banco real em 27/11/2026. O motivo da situação atual é o <see cref="Hist"/> da linha de maior
/// <see cref="Id"/> do <see cref="BatchId"/> (ex.: "[O Certificado está vencido!]", texto da rejeição da SEFAZ).
/// Sem chave no SQL Server, como <see cref="InvOneProcess"/>.
/// </summary>
[Table("ProcessHist")]
public class InvOneProcessHist
{
    public int? Id { get; set; }

    public long? BatchId { get; set; }

    public int? StatusId { get; set; }

    /// <summary>Texto livre do add-on.</summary>
    public string? Hist { get; set; }

    [Column(TypeName = "DATETIME")]
    public DateTime? DateAdd { get; set; }
}
