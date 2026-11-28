namespace SiagroB1.Domain.Dtos.Sap;

/// <summary>Situação de um esboço no SAP lida pelo DocEntry (<c>GET Drafts(n)</c>), GAC-1226 parte B (R19).</summary>
public enum SapDraftState
{
    /// <summary><c>DocumentStatus = bost_Open</c>: o esboço continua aberto.</summary>
    Open,

    /// <summary>
    /// Qualquer outro <c>DocumentStatus</c>: fechado — efetivado em nota (dentro ou fora do Siagro) ou fechado à mão.
    /// Conferido no SAP real em 28/11/2026: o esboço efetivado continua em ODRF com <c>DocStatus = 'C'</c> e o
    /// <c>GET Drafts(n)</c> devolve <c>bost_Close</c>. ATENÇÃO: o SAP NÃO recusa efetivar esboço fechado — o
    /// <c>SaveDraftToDocument</c> responde 204 e cria uma SEGUNDA nota; só efetive esboço lido como aberto.
    /// </summary>
    Closed,

    /// <summary>404 (erro -2028 da Service Layer): o esboço não existe mais (apagado).</summary>
    NotFound,
}
