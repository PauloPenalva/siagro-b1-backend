using System.Text.RegularExpressions;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Retenção (SAP) da contra-nota do produtor (GAC-1226 fatia 4): lista de códigos de retenção do SAP (<c>OWHT.WTCode</c>,
/// 1 a 4 caracteres alfanuméricos) separados por vírgula, ou o marcador "NONE" (sem retenção). A existência do código no
/// SAP é conferida na emissão, não na gravação.
/// </summary>
public static partial class PurchaseInvoiceSapWithholding
{
    public const string NoneMarker = "NONE";
    public const string NotChosenMessage = "Escolha a retenção (SAP) da contra-nota.";
    public const string InvalidMessage = "Retenção (SAP) inválida: informe códigos de retenção do SAP ou \"Sem retenção\".";

    [GeneratedRegex("^[A-Z0-9]{1,4}$")]
    private static partial Regex CodePattern();

    /// <summary>Normaliza (apara, maiúsculas, sem repetição, ordem alfabética); "NONE" sozinho; vazio vira nulo. Inválido: DefaultException.</summary>
    public static string? Normalize(string? codes)
    {
        var parts = (codes ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();

        if (parts.Count == 0) return null;
        if (parts.Contains(NoneMarker))
            return parts.Count == 1 ? NoneMarker : throw new DefaultException(InvalidMessage);
        if (parts.Any(p => !CodePattern().IsMatch(p))) throw new DefaultException(InvalidMessage);

        return string.Join(',', parts);
    }

    public static bool IsChosen(string? codes) => !string.IsNullOrWhiteSpace(codes);

    public static bool IsNone(string? codes) => codes == NoneMarker;

    public static IReadOnlyList<string> Codes(string? codes) =>
        !IsChosen(codes) || IsNone(codes) ? [] : codes!.Split(',', StringSplitOptions.RemoveEmptyEntries);
}
