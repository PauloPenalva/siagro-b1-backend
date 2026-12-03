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
}
