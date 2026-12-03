using System.Text.Json.Serialization;

namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Código de retenção do SAP (OWHT) com a alíquota, para a configuração da contra-nota.</summary>
/// <remarks>PascalCase explícito, como <see cref="SapOptionDto"/>.</remarks>
public class SapWithholdingOptionDto
{
    [JsonPropertyName("Code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("Rate")]
    public decimal Rate { get; set; }
}
