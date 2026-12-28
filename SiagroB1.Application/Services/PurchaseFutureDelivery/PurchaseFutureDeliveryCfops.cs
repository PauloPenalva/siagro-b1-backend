namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// CFOPs da entrega futura na compra (GAC-1226 parte B). Lugar único: no XML valem os de SAÍDA do fornecedor; no SAP, os de
/// ENTRADA. A mãe no SAP não tem CFOP aqui: vale a marca <c>OPCH.isIns = 'Y'</c>.
/// </summary>
public static class PurchaseFutureDeliveryCfops
{
    private static readonly HashSet<string> MotherXml = ["5922", "6922"];
    private static readonly HashSet<string> RemittanceXml = ["5116", "5117", "6116", "6117"];
    private static readonly HashSet<string> RemittanceSap = ["1116", "1117", "2116", "2117"];

    public static bool IsMotherXml(string? cfop) => Contains(MotherXml, cfop);

    public static bool IsRemittanceXml(string? cfop) => Contains(RemittanceXml, cfop);

    public static bool IsRemittanceSap(string? cfop) => Contains(RemittanceSap, cfop);

    private static bool Contains(HashSet<string> group, string? cfop) => cfop is not null && group.Contains(cfop.Trim());
}
