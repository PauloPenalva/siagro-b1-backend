namespace SiagroB1.Domain.Enums;

/// <summary>Natureza do vínculo de cobertura fiscal (GAC-1226): NF que cobre a entrega, ou devolução que a desfaz.</summary>
public enum FiscalCoverageKind
{
    Invoice = 0,
    Return = 1,
    Complement = 2,
    FiscalReturn = 3,
    AccountingAdjustment = 4,

    /// <summary>NF mãe de entrega futura (compra): fatura o contrato sem romaneio. Não entra nas somas de coberto.</summary>
    FutureDeliveryInvoice = 5,
}

/// <summary>Lado do vínculo de cobertura fiscal: NF de venda × entrega, ou NF de compra × romaneio. Venda é o padrão das linhas antigas.</summary>
public enum FiscalCoverageSide
{
    Sale = 0,
    Purchase = 1,
}

/// <summary>Quem criou o vínculo: o sistema (sincronização) ou o usuário.</summary>
public enum FiscalCoverageOrigin
{
    System = 0,
    Manual = 1,
}

/// <summary>
/// Apuração da entrega (GAC-1226 §6, RS4): sem ticket nem conferência; provisória, pelo ticket; definitiva, pela
/// conferência encerrada. A ordem importa: o resumo mostra a menos avançada.
/// </summary>
public enum CoverageAssessment
{
    None = 0,
    Provisional = 1,
    Final = 2,
}

/// <summary>Ciclo do vínculo: nunca é apagado nem editado, só avança Pending → Active → Reversed.</summary>
public enum FiscalCoverageStatus
{
    Pending = 0,
    Active = 1,
    Reversed = 2,
}
