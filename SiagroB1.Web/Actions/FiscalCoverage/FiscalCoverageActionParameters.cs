using Microsoft.AspNetCore.OData.Formatter;
using SiagroB1.Domain.Dtos;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>Leitura dos parâmetros das ações da cobertura: o OData entrega nulo sem Edm, Guid tipado e decimal como double.</summary>
internal static class FiscalCoverageActionParameters
{
    public const string ForbiddenMessage = "Você não tem permissão para alterar a cobertura fiscal.";

    public const string AdjustmentsForbiddenMessage = "Você não tem permissão para ajustes fiscais.";

    public static Guid? Guid(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) ? value switch
        {
            System.Guid g => g,
            string s when System.Guid.TryParse(s, out var g) => g,
            _ => null,
        } : null;

    /// <summary>Nulo (400 no controller) quando ausente, não numérico, NaN ou infinito — nunca exceção (500).</summary>
    public static decimal? Decimal(ODataActionParameters? parameters, string name)
    {
        if (parameters is null || !parameters.TryGetValue(name, out var value) || value is null)
            return null;
        try
        {
            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Texto opcional: nulo, vazio ou só espaços viram nulo.</summary>
    public static string? Text(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) && value is string s && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    public static int? Int(ODataActionParameters? parameters, string name)
    {
        if (parameters is null || !parameters.TryGetValue(name, out var value) || value is null)
            return null;
        try
        {
            return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    public static bool Bool(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) && value is true;

    /// <summary>
    /// Data sem hora, "yyyy-MM-dd" (ou ISO com hora, de que só vale o dia). Ausente ou vazia = nulo sem erro;
    /// enviada e inválida = <paramref name="invalid"/> (400 no controller).
    /// </summary>
    public static DateTime? Date(ODataActionParameters? parameters, string name, out bool invalid)
    {
        invalid = false;
        if (parameters is null || !parameters.TryGetValue(name, out var value) || value is null
            || value is string { Length: 0 })
            return null;
        DateTime? date = value switch
        {
            DateTimeOffset o => o.DateTime.Date,
            DateTime d => d.Date,
            Microsoft.OData.Edm.Date e => new DateTime(e.Year, e.Month, e.Day),
            string s when DateTime.TryParse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed) => parsed.Date,
            _ => null,
        };
        invalid = date is null;
        return date;
    }

    /// <summary>Decimal opcional: ausente = nulo sem erro; enviado e inválido (NaN, infinito, texto) = <paramref name="invalid"/>.</summary>
    public static decimal? OptionalDecimal(ODataActionParameters? parameters, string name, out bool invalid)
    {
        invalid = false;
        if (parameters is null || !parameters.TryGetValue(name, out var value) || value is null)
            return null;
        var number = Decimal(parameters, name);
        invalid = number is null;
        return number;
    }

    /// <summary>
    /// Rateio das coleções paralelas DeliveryItemKeys, SalesContractKeys, Quantities e Amounts (kg e R$ como double).
    /// Ausentes = sem rateio (vazio). Erro (mensagem para o 400) quando os tamanhos diferem ou um valor não é válido.
    /// </summary>
    public static (List<FiscalAdjustmentAllocation> Allocations, string? Error) Allocations(ODataActionParameters? parameters)
    {
        var deliveries = Items(parameters, "DeliveryItemKeys");
        var contracts = Items(parameters, "SalesContractKeys");
        var quantities = Items(parameters, "Quantities");
        var amounts = Items(parameters, "Amounts");
        if (deliveries.Count != contracts.Count || deliveries.Count != quantities.Count || deliveries.Count != amounts.Count)
            return ([], "As listas do rateio (entregas, contratos, quantidades e valores) precisam ter o mesmo tamanho.");

        var result = new List<FiscalAdjustmentAllocation>(deliveries.Count);
        for (var i = 0; i < deliveries.Count; i++)
        {
            if (ToGuid(deliveries[i]) is not { } delivery || ToGuid(contracts[i]) is not { } contract
                || ToDecimal(quantities[i]) is not { } quantity || ToDecimal(amounts[i]) is not { } amount)
                return ([], $"Rateio inválido na linha {i + 1}.");
            result.Add(new FiscalAdjustmentAllocation(delivery, contract, quantity, amount));
        }

        return (result, null);
    }

    /// <summary>
    /// "Distribuir nas entregas" da compra: as coleções paralelas StorageTransactionKeys e Quantities (kg como double). Ausentes =
    /// vazio (o serviço recusa). Erro (mensagem para o 400) quando os tamanhos diferem ou um valor não é válido.
    /// </summary>
    public static (List<(Guid StorageTransactionKey, decimal Quantity)> Parts, string? Error) Distribution(ODataActionParameters? parameters)
    {
        var transactions = Items(parameters, "StorageTransactionKeys");
        var quantities = Items(parameters, "Quantities");
        if (transactions.Count != quantities.Count)
            return ([], "As listas de romaneios e quantidades têm tamanhos diferentes.");

        var parts = new List<(Guid, decimal)>(transactions.Count);
        for (var i = 0; i < transactions.Count; i++)
        {
            if (ToGuid(transactions[i]) is not { } transaction || ToDecimal(quantities[i]) is not { } quantity)
                return ([], $"Distribuição inválida na linha {i + 1}.");
            parts.Add((transaction, quantity));
        }

        return (parts, null);
    }

    private static List<object?> Items(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) && value is System.Collections.IEnumerable items and not string
            ? items.Cast<object?>().ToList()
            : [];

    private static Guid? ToGuid(object? value) => value switch
    {
        System.Guid g => g,
        string s when System.Guid.TryParse(s, out var g) => g,
        _ => null,
    };

    private static decimal? ToDecimal(object? value)
    {
        if (value is null)
            return null;
        try
        {
            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
