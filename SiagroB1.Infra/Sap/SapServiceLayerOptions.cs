using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.Sap;

/// <summary>
/// Configuração da Service Layer (<c>SAPB1:*</c>) e a guarda de ambiente: só grava no SAP quando o
/// banco da Service Layer (<c>SAPB1:CompanyDB</c>) é o MESMO banco que o SiagroB1 lê por SQL
/// (<c>ConnectionStrings:SapDB</c>). Sem isso, uma homologação apontada para a produção (ou o
/// contrário) criaria notas num ambiente e procuraria por elas no outro.
/// A senha entra por variável de ambiente (<c>SAPB1__Password</c>) ou pelo instalador, nunca pelo
/// repositório, e não aparece em mensagem nem em <c>ToString()</c>.
/// </summary>
public sealed record SapServiceLayerOptions(
    string? Url,
    string? CompanyDb,
    string? UserName,
    string? Password,
    bool AllowUntrustedCertificate,
    string? SapDatabase)
{
    public static SapServiceLayerOptions From(IConfiguration configuration)
    {
        var section = configuration.GetSection("SAPB1");
        return new SapServiceLayerOptions(
            section["ServiceLayerUrl"]?.Trim(),
            section["CompanyDB"]?.Trim(),
            section["UserName"]?.Trim(),
            section["Password"],
            section.GetValue<bool>("AllowUntrustedCertificate"),
            DatabaseOf(configuration.GetConnectionString("SapDB")));
    }

    public bool IsConfigured => MissingKeys().Count == 0;

    /// <summary>Começo da recusa por configuração ausente (o cliente recusa até a leitura).</summary>
    public const string NotConfiguredPrefix = "A gravação no SAP pela Service Layer não está configurada.";

    /// <summary>Por que não pode gravar no SAP; <c>null</c> = pode gravar.</summary>
    public string? WriteBlockReason
    {
        get
        {
            var missing = MissingKeys();
            if (missing.Count > 0)
            {
                return NotConfiguredPrefix + " Falta preencher: "
                       + string.Join(", ", missing) + ".";
            }

            if (string.IsNullOrWhiteSpace(SapDatabase))
            {
                return "Não foi possível conferir o ambiente do SAP: ConnectionStrings:SapDB não informa o banco. "
                       + "Nada foi gravado no SAP.";
            }

            if (!string.Equals(CompanyDb, SapDatabase, StringComparison.OrdinalIgnoreCase))
            {
                return $"O banco da Service Layer (SAPB1:CompanyDB = {CompanyDb}) é diferente do banco que o SiagroB1 lê "
                       + $"(ConnectionStrings:SapDB = {SapDatabase}). Nada foi gravado no SAP para não misturar ambientes.";
            }

            return null;
        }
    }

    public void EnsureWritable()
    {
        if (WriteBlockReason is { } reason)
        {
            throw new DefaultException(reason);
        }
    }

    private List<string> MissingKeys()
    {
        var missing = new List<string>();
        if (!Uri.TryCreate(Url, UriKind.Absolute, out _)) missing.Add("SAPB1:ServiceLayerUrl");
        if (string.IsNullOrWhiteSpace(CompanyDb)) missing.Add("SAPB1:CompanyDB");
        if (string.IsNullOrWhiteSpace(UserName)) missing.Add("SAPB1:UserName");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add("SAPB1:Password");
        return missing;
    }

    private static string? DatabaseOf(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        try
        {
            var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
            return string.IsNullOrWhiteSpace(database) ? null : database.Trim();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // O ToString() gerado pelo record imprimiria a senha (log, exceção, depurador).
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Url = {Url}, CompanyDb = {CompanyDb}, UserName = {UserName}, Password = ***, ");
        builder.Append($"AllowUntrustedCertificate = {AllowUntrustedCertificate}, SapDatabase = {SapDatabase}");
        return true;
    }
}
