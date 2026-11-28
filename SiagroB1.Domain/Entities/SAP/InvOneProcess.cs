using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities.SAP;

/// <summary>
/// Processo fiscal do add-on InvOne (DBInvOne.dbo.Process). Somente leitura; o banco não declara
/// chave e todas as colunas são anuláveis (por isso as propriedades são int?). No SQL Server a
/// entidade é sem chave; só o provider em memória recebe uma chave sombra (ver InvOneDbContext).
/// Toda consulta é AsNoTracking.
/// </summary>
[Table("Process")]
public class InvOneProcess
{
    /// <summary>Lote do processo: liga a linha ao histórico (<see cref="InvOneProcessHist"/>). bigint, conferido em 28/11/2026.</summary>
    public long? BatchId { get; set; }

    /// <summary>
    /// Empresa do InvOne (<see cref="InvOneSettingCompany"/>). NÃO é o OINV.BPLId (conferido no banco real em 28/11/2026).
    /// </summary>
    public int? CompanyId { get; set; }

    /// <summary>13 = A/R Invoice.</summary>
    public int? DocType { get; set; }

    public int? DocEntry { get; set; }

    [Column(TypeName = "NVARCHAR(200)")]
    public string? KeyNfe { get; set; }

    /// <summary>
    /// Catálogo ProcessStatus (conferido em 28/11/2026): 4 Autorizado, 5 Rejeitado, 10 Cancelado, 12 Erro Interno,
    /// 17 Inutilizado, 25 Uso Denegado, 28 Cancelamento Autorizado; os demais são transitórios.
    /// </summary>
    public int? StatusId { get; set; }

    /// <summary>Nulo = não cancelada.</summary>
    public bool? IsCanceled { get; set; }

    [Column(TypeName = "NVARCHAR(200)")]
    public string? ProtocolNumber { get; set; }

    /// <summary>Data/hora da autorização na SEFAZ (datetime, conferido em 28/11/2026).</summary>
    [Column(TypeName = "DATETIME")]
    public DateTime? DataDeAutorizacao { get; set; }

    /// <summary>XML assinado da NF-e, comprimido em deflate sem cabeçalho (varbinary).</summary>
    public byte[]? XmlEnvAssinado { get; set; }
}
