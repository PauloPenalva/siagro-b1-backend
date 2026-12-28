using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Configuração da integração com o SAP Business One (só SAPB1). Linha única (<see cref="Key"/> = 1) por
/// banco de empresa; sem linha valem os padrões abaixo.
/// </summary>
[Table("SAP_INTEGRATION_SETTINGS")]
public class SapIntegrationSettings
{
    public const int DefaultIntervalMinutes = 15;
    public const int MinIntervalMinutes = 1;
    public const int MaxIntervalMinutes = 1440;

    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Key { get; set; } = 1;

    /// <summary>Liga a sincronização dos documentos de saída vinculados a invoices do SAP (GAC-1226).</summary>
    public bool InvoiceSyncEnabled { get; set; } = true;

    /// <summary>Intervalo mínimo entre duas sincronizações, de 1 a 1440 minutos.</summary>
    public int InvoiceSyncIntervalMinutes { get; set; } = DefaultIntervalMinutes;

    /// <summary>
    /// Última sincronização concluída, em horário LOCAL do servidor (não UTC — diferente de
    /// <c>SalesInvoice.SapCancelDetectedAt</c>). Só o serviço grava.
    /// </summary>
    public DateTime? InvoiceSyncLastRunAt { get; set; }

    /// <summary>Grupos de parceiro do SAP (OCRG.GroupCode) que são produtor rural, separados por vírgula ("112,113,114").</summary>
    [Column(TypeName = "VARCHAR(200)")]
    public string? RuralProducerGroupCodes { get; set; }

    public const string DefaultCancellationWarningText =
        "O prazo regular de cancelamento pode variar por estado; em São Paulo é de 24 horas. Cancelar fora do prazo, ou depois de a mercadoria sair, pode gerar multa. Confirme com a contabilidade.";

    public const int DefaultNfeCancellationDeadlineHours = 24;

    /// <summary>Liga a cobertura fiscal da saída pela carga (GAC-1226). Desligada, nada muda.</summary>
    public bool FiscalCoverageEnabled { get; set; }

    /// <summary>Só NFs a partir desta data entram na cobertura. Fixa depois que existe vínculo.</summary>
    public DateTime? FiscalCoverageStartDate { get; set; }

    /// <summary>Liga a cobertura fiscal da compra (GAC-1226). Exige <see cref="FiscalCoverageEnabled"/>. Desligada, nada muda.</summary>
    public bool PurchaseCoverageEnabled { get; set; }

    /// <summary>Só NFs de compra a partir desta data entram na cobertura da compra.</summary>
    public DateTime? PurchaseCoverageStartDate { get; set; }

    /// <summary>Permite emitir a NF antes da expedição. Exige <see cref="FiscalCoverageEnabled"/>.</summary>
    public bool AdvanceBillingEnabled { get; set; }

    /// <summary>Natureza de operação da NF mãe de entrega futura na compra (GAC-1226 parte B). Nulo = não configurada.</summary>
    public int? FutureDeliveryMotherUsageCode { get; set; }

    /// <summary>Natureza de operação da remessa de entrega futura na compra. Nulo = não configurada.</summary>
    public int? FutureDeliveryRemittanceUsageCode { get; set; }

    /// <summary>Liga os ajustes fiscais de venda (complemento, devolução fiscal). Exige <see cref="FiscalCoverageEnabled"/>. Só barra criar.</summary>
    public bool FiscalAdjustmentsEnabled { get; set; }

    /// <summary>A NF só cobre entrega do mesmo produto.</summary>
    public bool CoverageRequireSameItem { get; set; } = true;

    /// <summary>Tolerância de kg na cobertura.</summary>
    [Column(TypeName = "DECIMAL(18,3)")]
    public decimal CoverageToleranceQuantity { get; set; }

    /// <summary>Tolerância de R$ na cobertura.</summary>
    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal CoverageToleranceAmount { get; set; }

    /// <summary>Prazo regular de cancelamento da NF-e, em horas (a filial pode sobrepor).</summary>
    public int NfeCancellationDeadlineHours { get; set; } = DefaultNfeCancellationDeadlineHours;

    /// <summary>Aviso exibido ao cancelar NF-e fora do prazo; nulo = texto padrão.</summary>
    [Column(TypeName = "NVARCHAR(1000)")]
    public string? NfeCancellationWarningText { get; set; }
}
