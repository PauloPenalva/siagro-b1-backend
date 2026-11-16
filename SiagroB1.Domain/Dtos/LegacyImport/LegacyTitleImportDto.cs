using System.Text.Json.Serialization;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos.LegacyImport;

/// <summary>Baixa do sistema legado. <see cref="Reference"/> é o id da baixa no legado (idempotência).</summary>
public class LegacyAllocationDto
{
    public DateTime Date { get; set; }
    public string? FinancialAccountCode { get; set; }
    public decimal Amount { get; set; }
    public decimal InterestAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? Reference { get; set; }
}

/// <summary>Título do sistema legado. <see cref="Code"/> = LEG-CP-&lt;id&gt; ou LEG-CR-&lt;id&gt;.</summary>
public class LegacyTitleImportDto
{
    public string Code { get; set; } = string.Empty;
    /// <summary>Aceita o número (Receivable=0, Payable=1) ou o nome do enum.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FinancialDirection Direction { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string BranchCode { get; set; } = string.Empty;
    public DateTime DocumentDate { get; set; }
    public DateTime DueDate { get; set; }
    public decimal NetAmount { get; set; }
    public string? CostCenterCode { get; set; }
    public string? DocumentNumber { get; set; }
    public string? Comments { get; set; }
    public List<LegacyAllocationDto> Settlements { get; set; } = [];
}

public class LegacyImportError
{
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public class LegacyImportResult
{
    /// <summary>Títulos criados.</summary>
    public int Created { get; set; }

    /// <summary>Títulos que já existiam (pelo Code).</summary>
    public int Skipped { get; set; }

    /// <summary>Baixas gravadas (de títulos novos e de títulos já existentes).</summary>
    public int SettlementsCreated { get; set; }

    /// <summary>Baixas sem Reference de título já existente: não dá para saber se já entraram, então não são gravadas.</summary>
    public int SettlementsWithoutReference { get; set; }

    public List<LegacyImportError> Errors { get; set; } = [];
}
