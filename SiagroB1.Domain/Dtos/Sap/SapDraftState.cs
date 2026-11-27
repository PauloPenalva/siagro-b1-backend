namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Situação de um esboço no SAP lida pelo DocEntry (<c>GET Drafts(n)</c>), GAC-1226 parte B (R19).</summary>
public enum SapDraftState
{
    /// <summary><c>DocumentStatus = bost_Open</c>: o esboço continua aberto.</summary>
    Open,

    /// <summary>
    /// Qualquer outro <c>DocumentStatus</c>: fechado — efetivado em nota (dentro ou fora do Siagro) ou fechado à mão.
    /// O <c>bost_Close</c> do esboço efetivado foi visto num experimento só (27/11): reconfirmar no teste real (B17).
    /// </summary>
    Closed,

    /// <summary>404: o esboço não existe mais (apagado).</summary>
    NotFound,
}
