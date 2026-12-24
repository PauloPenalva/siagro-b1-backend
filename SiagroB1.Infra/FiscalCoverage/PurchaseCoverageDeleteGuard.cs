namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculo de cobertura fiscal de COMPRA (GAC-1226 A1) nunca é apagado, e as FKs dele são Restrict: excluir a linha, o
/// Documento de Entrada ou o contrato de compra que ele referencia estouraria 547 no SQL Server. Quem exclui recusa com
/// estas mensagens. Mesmo papel do <see cref="FiscalCoverageDeleteGuard"/> da venda.
/// </summary>
public static class PurchaseCoverageDeleteGuard
{
    public const string DocumentMessage =
        "Este documento de entrada já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.";

    public const string LineMessage =
        "Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e lance outro.";

    public const string ContractMessage =
        "Este contrato de compra já teve cobertura fiscal registrada e não pode ser excluído.";
}
