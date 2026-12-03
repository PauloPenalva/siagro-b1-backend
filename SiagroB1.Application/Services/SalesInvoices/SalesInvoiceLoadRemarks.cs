using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Dados da carga que a equipe fiscal digitava à mão nas observações da nota (GAC-1226 parte B).
/// Cada campo chega como está gravado; vazio significa "não há o que dizer".
/// </summary>
public sealed record LoadRemarksData(
    string? DeliveryName, string? DeliveryTaxId, string? DeliveryAddress,
    string? DriverName, string? DriverDocument, string? DriverLicense,
    string? TrailerPlates, string? LoadingPlace);

/// <summary>
/// Monta o bloco "local de entrega | motorista | placa do reboque | local de carregamento". Função pura:
/// quem busca os dados é o <see cref="SalesInvoiceLoadRemarksService"/>.
/// </summary>
public static class SalesInvoiceLoadRemarks
{
    /// <summary>Limite do campo do documento, o mesmo do infCpl da NF-e.</summary>
    public const int MaxLength = 5000;

    private const string Separator = " | ";

    /// <summary>Partes na ordem fixa, separadas por " | "; parte sem dado é omitida; nada a dizer devolve null.</summary>
    public static string? Compose(LoadRemarksData data)
    {
        var parts = new List<string>();

        AddPart(parts, "LOCAL DE ENTREGA",
            Clean(data.DeliveryName), TaxIdLabel(data.DeliveryTaxId), Clean(data.DeliveryAddress));
        AddPart(parts, "MOTORISTA",
            Clean(data.DriverName),
            Labeled("CPF", data.DriverDocument),
            Labeled("CNH", data.DriverLicense));

        var plates = Clean(data.TrailerPlates);
        if (plates != null) parts.Add($"PLACA REBOQUE: {plates}");

        var loading = Clean(data.LoadingPlace);
        if (loading != null) parts.Add($"LOCAL DE CARREGAMENTO: {loading}");

        return parts.Count == 0 ? null : string.Join(Separator, parts);
    }

    /// <summary>Acrescenta o bloco depois do texto já existente (contrato | operador | bloco).</summary>
    public static string Append(string? current, string? block)
    {
        var text = string.IsNullOrWhiteSpace(current) ? string.Empty : current;

        if (string.IsNullOrWhiteSpace(block)) return text;

        var combined = text.Length == 0 ? block : text + Separator + block;

        if (combined.Length > MaxLength)
            throw new DefaultException(
                $"As observações da nota passariam de {MaxLength} caracteres com os dados da carga. Reduza o texto digitado.");

        return combined;
    }

    private static void AddPart(List<string> parts, string title, params string?[] items)
    {
        var present = items.Where(i => i != null).ToList();
        if (present.Count > 0) parts.Add($"{title}: {string.Join(", ", present)}");
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Labeled(string label, string? value)
    {
        var text = Clean(value);
        return text == null ? null : $"{label} {text}";
    }

    /// <summary>11 dígitos é CPF; qualquer outro documento segue como CNPJ.</summary>
    private static string? TaxIdLabel(string? taxId)
    {
        var text = Clean(taxId);
        if (text == null) return null;

        var digits = text.Count(char.IsDigit);
        return $"{(digits == 11 ? "CPF" : "CNPJ")} {text}";
    }
}
