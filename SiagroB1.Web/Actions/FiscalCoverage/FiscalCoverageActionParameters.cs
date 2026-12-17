using Microsoft.AspNetCore.OData.Formatter;

namespace SiagroB1.Web.Actions.FiscalCoverage;

/// <summary>Leitura dos parâmetros das ações da cobertura: o OData entrega nulo sem Edm, Guid tipado e decimal como double.</summary>
internal static class FiscalCoverageActionParameters
{
    public const string ForbiddenMessage = "Você não tem permissão para alterar a cobertura fiscal.";

    public static Guid? Guid(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) ? value switch
        {
            System.Guid g => g,
            string s when System.Guid.TryParse(s, out var g) => g,
            _ => null,
        } : null;

    public static decimal? Decimal(ODataActionParameters? parameters, string name) =>
        parameters is not null && parameters.TryGetValue(name, out var value) && value is not null
            ? Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture)
            : null;
}
