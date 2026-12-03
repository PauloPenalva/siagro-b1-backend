using System.Text.Json.Serialization;

namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Opção de lista lida do SAP (código + nome) para as telas de cadastro.</summary>
/// <remarks>PascalCase explícito: sem isso a resposta sai em camelCase e o binding do UI5 não acha nada.</remarks>
public class SapOptionDto
{
    [JsonPropertyName("Code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;
}
