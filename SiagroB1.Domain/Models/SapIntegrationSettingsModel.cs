namespace SiagroB1.Domain.Models;

/// <summary>
/// Configuração da integração SAP como a tela vê. <see cref="InvoiceSyncLastRunAt"/> é só leitura:
/// o servidor ignora o valor que vier do cliente.
/// </summary>
public class SapIntegrationSettingsModel
{
    public bool InvoiceSyncEnabled { get; set; } = true;
    public int InvoiceSyncIntervalMinutes { get; set; } = 15;
    public DateTime? InvoiceSyncLastRunAt { get; set; }

    /// <summary>Grupos de parceiro do SAP que são produtor rural, separados por vírgula ("112,113,114").</summary>
    public string? RuralProducerGroupCodes { get; set; }

    // Cobertura fiscal (GAC-1226). No Save, nulo mantém o gravado; o Get sempre devolve todos preenchidos
    // (a data de início, só quando já definida).
    public bool? FiscalCoverageEnabled { get; set; }
    public DateTime? FiscalCoverageStartDate { get; set; }
    public bool? PurchaseCoverageEnabled { get; set; }
    public DateTime? PurchaseCoverageStartDate { get; set; }
    public bool? AdvanceBillingEnabled { get; set; }
    public bool? FiscalAdjustmentsEnabled { get; set; }
    public bool? CoverageRequireSameItem { get; set; }
    public decimal? CoverageToleranceQuantity { get; set; }
    public decimal? CoverageToleranceAmount { get; set; }
    public int? NfeCancellationDeadlineHours { get; set; }
    public string? NfeCancellationWarningText { get; set; }
}
