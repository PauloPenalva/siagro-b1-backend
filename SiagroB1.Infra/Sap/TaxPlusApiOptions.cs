using System.Text;
using Microsoft.Extensions.Configuration;

namespace SiagroB1.Infra.Sap;

/// <summary>
/// Configuração da API do TaxPlus (<c>SAPB1:TaxPlusApi:Url</c>/<c>Token</c>) e o banco do SAP
/// (<c>SAPB1:CompanyDB</c>), que compõe a rota. O token entra por variável de ambiente ou pelo
/// instalador, nunca pelo repositório, e não aparece em mensagem nem em <c>ToString()</c>.
/// </summary>
public sealed record TaxPlusApiOptions(string? Url, string? Token, string? CompanyDb)
{
    public const string UnavailableMessage = "TaxPlus indisponível, tente novamente.";

    public static TaxPlusApiOptions From(IConfiguration configuration)
    {
        var section = configuration.GetSection("SAPB1");
        return new TaxPlusApiOptions(
            section["TaxPlusApi:Url"]?.Trim(),
            section["TaxPlusApi:Token"]?.Trim(),
            section["CompanyDB"]?.Trim());
    }

    /// <summary>Nomes completos das chaves vazias ou inválidas.</summary>
    public IReadOnlyList<string> MissingKeys()
    {
        var missing = new List<string>();
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            missing.Add("SAPB1:TaxPlusApi:Url");
        }

        if (string.IsNullOrWhiteSpace(Token)) missing.Add("SAPB1:TaxPlusApi:Token");
        if (string.IsNullOrWhiteSpace(CompanyDb)) missing.Add("SAPB1:CompanyDB");
        return missing;
    }

    // O ToString() gerado pelo record imprimiria o token (log, exceção, depurador).
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Url = {Url}, Token = ***, CompanyDb = {CompanyDb}");
        return true;
    }
}
