namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Chave do vínculo manual de NF do SAP à carga (GAC-1226, spec seção 2A). Desligado: os serviços do vínculo
/// continuam no código, só as ações do OData recusam.
/// </summary>
public static class SapInvoiceLinkFeature
{
    public const bool Enabled = false;
    public const string DisabledMessage = "Vínculo de NF do SAP desativado.";
}
