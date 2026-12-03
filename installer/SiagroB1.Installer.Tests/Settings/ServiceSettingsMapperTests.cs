using System.Text.Json.Nodes;
using SiagroB1.Installer.Core.Settings;

namespace SiagroB1.Installer.Tests.Settings;

public class ServiceSettingsMapperTests
{
    private static InstallSettings Sapb1() => new()
    {
        SqlServer = "192.168.1.144,1433",
        SqlUser = "idx",
        SqlPassword = "segredo",
        CommonDatabase = "IDX_SIAGRO_COMMON",
        CompanyDatabase = "IDX_SIAGRO_PRD",
        ErpMode = "SAPB1",
        SapDatabase = "SBO_YOKOTOBI_PRD",
        SapCommonDatabase = "SBO-COMMON",
        SapServiceLayerUrl = "https://192.168.1.144:50000/b1s/v2/",
        CompanyName = "COMERCIO DE CEREAIS YOKOTOBI LTDA",
        GatewayPort = 55000,
        WebPort = 55100,
        ReportsPort = 55200,
        PublicBaseUrl = "http://192.168.1.144:55000",
        ReportsInternalApiKey = "chave-interna"
    };

    private static string Str(IReadOnlyDictionary<string, JsonNode?> edits, string key) =>
        edits[key]!.GetValue<string>();

    [Fact]
    public void ToEdits_Web_Sapb1()
    {
        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1());

        Assert.Contains("Initial Catalog=IDX_SIAGRO_PRD", Str(edits, "ConnectionStrings:SiagroDB"));
        Assert.Contains("Data Source=192.168.1.144,1433", Str(edits, "ConnectionStrings:SiagroDB"));
        Assert.Contains("Trust Server Certificate=True", Str(edits, "ConnectionStrings:SiagroDB"));
        Assert.Contains("Initial Catalog=IDX_SIAGRO_COMMON", Str(edits, "ConnectionStrings:SiagroCommon"));
        Assert.Contains("Initial Catalog=SBO_YOKOTOBI_PRD", Str(edits, "ConnectionStrings:SapDB"));
        Assert.Contains("Initial Catalog=SBO-COMMON", Str(edits, "ConnectionStrings:SapCommon"));
        Assert.Equal("SAPB1", Str(edits, "Erp"));
        Assert.Equal("COMERCIO DE CEREAIS YOKOTOBI LTDA", Str(edits, "CompanyName"));
        Assert.Equal("https://192.168.1.144:50000/b1s/v2/", Str(edits, "SAPB1:ServiceLayerUrl"));
        Assert.Equal("http://localhost:55200", Str(edits, "Reports:InternalBaseUrl"));
        Assert.Equal("chave-interna", Str(edits, "Reports:InternalApiKey"));
        Assert.Equal("http://192.168.1.144:55000", Str(edits, "Notifications:AppBaseUrl"));
    }

    private static InstallSettings Sapb1WithServiceLayerLogin()
    {
        var s = Sapb1();
        s.SapCompanyDb = "SBO_YOKOTOBI_PRD";
        s.SapUserName = "manager";
        s.SapPassword = "senha-sap";
        s.SapAllowUntrustedCertificate = true;
        return s;
    }

    [Fact]
    public void ToEdits_Web_Sapb1_ServiceLayerLogin()
    {
        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1WithServiceLayerLogin());

        Assert.Equal("SBO_YOKOTOBI_PRD", Str(edits, "SAPB1:CompanyDB"));
        Assert.Equal("manager", Str(edits, "SAPB1:UserName"));
        Assert.Equal("senha-sap", Str(edits, "SAPB1:Password"));
        Assert.True(edits["SAPB1:AllowUntrustedCertificate"]!.GetValue<bool>());
    }

    [Fact]
    public void ToEdits_Web_Sapb1_ServiceLayerLoginOnlyOnTheWebService()
    {
        var gateway = ServiceSettingsMapper.ToEdits(ServiceKind.Gateway, Sapb1WithServiceLayerLogin());
        var reports = ServiceSettingsMapper.ToEdits(ServiceKind.Reports, Sapb1WithServiceLayerLogin());

        Assert.DoesNotContain(gateway.Keys, k => k.StartsWith("SAPB1:"));
        Assert.DoesNotContain(reports.Keys, k => k.StartsWith("SAPB1:"));
    }

    [Fact]
    public void ToEdits_Web_Sapb1_BlankServiceLayerLoginIsNotWritten()
    {
        // Sem login preenchido, a chave fica de fora e o assistente a oferece em "Configurações novas".
        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1());

        Assert.DoesNotContain("SAPB1:CompanyDB", edits.Keys);
        Assert.DoesNotContain("SAPB1:UserName", edits.Keys);
        Assert.DoesNotContain("SAPB1:Password", edits.Keys);
        Assert.DoesNotContain("SAPB1:AllowUntrustedCertificate", edits.Keys);
    }

    [Fact]
    public void FromClientFiles_ReadsBackTheServiceLayerLogin()
    {
        var web = new JsonObject();
        foreach (var (path, value) in ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1WithServiceLayerLogin()))
        {
            var parts = path.Split(':');
            var node = web;
            foreach (var part in parts[..^1])
            {
                node = (node[part] as JsonObject) ?? (JsonObject)(node[part] = new JsonObject());
            }
            node[parts[^1]] = value?.DeepClone();
        }

        var s = ServiceSettingsMapper.FromClientFiles(web, null, null);

        Assert.Equal("SBO_YOKOTOBI_PRD", s.SapCompanyDb);
        Assert.Equal("manager", s.SapUserName);
        Assert.Equal("senha-sap", s.SapPassword);
        Assert.True(s.SapAllowUntrustedCertificate);
    }

    [Fact]
    public void ToEdits_Web_Standalone_OmitsSapKeys()
    {
        var s = Sapb1();
        s.ErpMode = "STANDALONE";

        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, s);

        Assert.DoesNotContain("ConnectionStrings:SapDB", edits.Keys);
        Assert.DoesNotContain("ConnectionStrings:SapCommon", edits.Keys);
        Assert.DoesNotContain(edits.Keys, k => k.StartsWith("SAPB1:"));
    }

    [Fact]
    public void ToEdits_WindowsAuth_UsesIntegratedSecurity()
    {
        var s = Sapb1();
        s.UseWindowsAuth = true;

        var cs = Str(ServiceSettingsMapper.ToEdits(ServiceKind.Web, s), "ConnectionStrings:SiagroDB");

        Assert.Contains("Integrated Security=True", cs);
        Assert.DoesNotContain("segredo", cs);
    }

    [Fact]
    public void ToEdits_Gateway()
    {
        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Gateway, Sapb1());

        Assert.Equal("http://192.168.1.144:55000", Str(edits, "Security:AppBaseUrl"));
        Assert.Equal("http://localhost:55100/", Str(edits, "ReverseProxy:Clusters:backend:Destinations:odata-destination:Address"));
        Assert.Equal("http://localhost:55200/", Str(edits, "ReverseProxy:Clusters:reports:Destinations:reports-destination:Address"));
        Assert.Contains("ConnectionStrings:SiagroCommon", edits.Keys);
    }

    [Fact]
    public void ToEdits_Reports()
    {
        var web = ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1());
        var reports = ServiceSettingsMapper.ToEdits(ServiceKind.Reports, Sapb1());

        Assert.Equal(Str(web, "Reports:InternalApiKey"), Str(reports, "Reports:InternalApiKey"));
        Assert.Equal("wwwroot/images/logo.png", Str(reports, "CompanyLogoPath"));
    }

    [Fact]
    public void ToEdits_IncludesIntegrationsForTheirService()
    {
        var s = Sapb1();
        s.Integrations["Email:Host"] = "smtp.x";
        s.Integrations["Signature:Enabled"] = true;

        Assert.Equal("smtp.x", Str(ServiceSettingsMapper.ToEdits(ServiceKind.Gateway, s), "Email:Host"));
        Assert.DoesNotContain("Signature:Enabled", ServiceSettingsMapper.ToEdits(ServiceKind.Gateway, s).Keys);
        Assert.True(ServiceSettingsMapper.ToEdits(ServiceKind.Web, s)["Signature:Enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void ToEdits_IncludesServiceEditsOnlyForThatService()
    {
        var s = Sapb1();
        s.ServiceEdits[ServiceKind.Reports]["Nfe:TimeoutSeconds"] = 90;

        Assert.Equal(90, ServiceSettingsMapper.ToEdits(ServiceKind.Reports, s)["Nfe:TimeoutSeconds"]!.GetValue<int>());
        Assert.DoesNotContain("Nfe:TimeoutSeconds", ServiceSettingsMapper.ToEdits(ServiceKind.Web, s).Keys);
    }

    [Fact]
    public void DropPaths_OnlyGatewayRoutes()
    {
        Assert.Equal(new[] { "ReverseProxy:Routes" }, ServiceSettingsMapper.DropPaths(ServiceKind.Gateway));
        Assert.Empty(ServiceSettingsMapper.DropPaths(ServiceKind.Web));
        Assert.Empty(ServiceSettingsMapper.DropPaths(ServiceKind.Reports));
    }

    [Fact]
    public void ToEdits_Web_Sapb1_WritesTaxPlusApiSettings()
    {
        var s = Sapb1();
        s.SapFiscalAddon = "TaxPlusApi";
        s.TaxPlusApiUrl = "http://servidor:5000";
        s.TaxPlusApiToken = "token-secreto";

        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, s);

        Assert.Equal("TaxPlusApi", Str(edits, "SAPB1:FiscalAddon"));
        Assert.Equal("http://servidor:5000", Str(edits, "SAPB1:TaxPlusApi:Url"));
        Assert.Equal("token-secreto", Str(edits, "SAPB1:TaxPlusApi:Token"));
    }

    [Fact]
    public void ToEdits_Web_EmptyFiscalAddonFieldsAreLeftOut()
    {
        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, Sapb1());

        Assert.DoesNotContain("SAPB1:FiscalAddon", edits.Keys);
        Assert.DoesNotContain("SAPB1:TaxPlusApi:Url", edits.Keys);
        Assert.DoesNotContain("SAPB1:TaxPlusApi:Token", edits.Keys);
    }

    [Fact]
    public void ToEdits_Standalone_IgnoresTaxPlusApiSettings()
    {
        var s = Sapb1();
        s.ErpMode = "STANDALONE";
        s.SapFiscalAddon = "TaxPlusApi";
        s.TaxPlusApiToken = "x";

        Assert.DoesNotContain("SAPB1:TaxPlusApi:Token", ServiceSettingsMapper.ToEdits(ServiceKind.Web, s).Keys);
    }

    [Fact]
    public void FromClientFiles_ReadsTaxPlusApiSettings()
    {
        var web = JsonNode.Parse("""{"SAPB1":{"FiscalAddon":"TaxPlusApi","TaxPlusApi":{"Url":"http://srv:5000","Token":"abc"}}}""")!.AsObject();

        var s = ServiceSettingsMapper.FromClientFiles(web, null, null);

        Assert.Equal("TaxPlusApi", s.SapFiscalAddon);
        Assert.Equal("http://srv:5000", s.TaxPlusApiUrl);
        Assert.Equal("abc", s.TaxPlusApiToken);
    }

    [Fact]
    public void Reinstall_KeepsStoredTokenAndInvOneSettingsUntouched()
    {
        // Instalação existente com InvOne + token: ler e regravar sem mexer não pode apagar nada.
        var web = JsonNode.Parse("""{"ConnectionStrings":{"SapFiscalAddonDB":"Server=x;Database=y"},"SAPB1":{"FiscalAddon":"InvOne","TaxPlusApi":{"Url":"http://srv:5000","Token":"abc"}}}""")!.AsObject();
        var s = ServiceSettingsMapper.FromClientFiles(web, null, null);
        s.ErpMode = "SAPB1";
        s.TaxPlusApiToken = ""; // campo de senha deixado vazio na tela

        var merged = AppSettingsMerger.Merge(new JsonObject(), web,
            ServiceSettingsMapper.ToEdits(ServiceKind.Web, s), ServiceSettingsMapper.DropPaths(ServiceKind.Web));

        Assert.Equal("InvOne", merged.Result["SAPB1"]!["FiscalAddon"]!.GetValue<string>());
        Assert.Equal("abc", merged.Result["SAPB1"]!["TaxPlusApi"]!["Token"]!.GetValue<string>());
        Assert.Equal("Server=x;Database=y", merged.Result["ConnectionStrings"]!["SapFiscalAddonDB"]!.GetValue<string>());
    }

    [Fact]
    public void FromClientFiles_NewInstall_DefaultsFiscalAddonToTaxPlusApi()
    {
        Assert.Equal("TaxPlusApi", ServiceSettingsMapper.FromClientFiles(null, null, null).SapFiscalAddon);
    }

    [Fact]
    public void FromClientFiles_Sapb1WithEmptyOrAbsentFiscalAddon_DefaultsToTaxPlusApi()
    {
        var absent = JsonNode.Parse("""{"Erp":"SAPB1","SAPB1":{"ServiceLayerUrl":"https://sap/b1s/v2/"}}""")!.AsObject();
        var empty = JsonNode.Parse("""{"Erp":"SAPB1","SAPB1":{"FiscalAddon":""}}""")!.AsObject();

        Assert.Equal("TaxPlusApi", ServiceSettingsMapper.FromClientFiles(absent, null, null).SapFiscalAddon);
        Assert.Equal("TaxPlusApi", ServiceSettingsMapper.FromClientFiles(empty, null, null).SapFiscalAddon);
    }

    [Theory]
    [InlineData("InvOne")]
    [InlineData("TaxPlusApi")]
    public void FromClientFiles_StoredFiscalAddonIsKept(string stored)
    {
        var web = JsonNode.Parse($$$"""{"Erp":"SAPB1","SAPB1":{"FiscalAddon":"{{{stored}}}"}}""")!.AsObject();

        Assert.Equal(stored, ServiceSettingsMapper.FromClientFiles(web, null, null).SapFiscalAddon);
    }

    [Fact]
    public void Upgrade_WithStoredInvOne_DoesNotSwitchToApi()
    {
        var web = JsonNode.Parse("""{"Erp":"SAPB1","SAPB1":{"FiscalAddon":"InvOne"}}""")!.AsObject();
        var s = ServiceSettingsMapper.FromClientFiles(web, null, null);

        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, s);

        Assert.Equal("InvOne", Str(edits, "SAPB1:FiscalAddon"));
        Assert.DoesNotContain("SAPB1:TaxPlusApi:Url", edits.Keys);
    }

    [Fact]
    public void Standalone_WithDefaultFiscalAddon_WritesNothingAboutIt()
    {
        var s = ServiceSettingsMapper.FromClientFiles(null, null, null);
        Assert.False(s.IsSapB1);

        foreach (var kind in new[] { ServiceKind.Web, ServiceKind.Gateway, ServiceKind.Reports })
        {
            var keys = ServiceSettingsMapper.ToEdits(kind, s).Keys;
            Assert.DoesNotContain(keys, k => k.StartsWith("SAPB1:FiscalAddon") || k.StartsWith("SAPB1:TaxPlusApi"));
        }
    }

    [Fact]
    public void NewInstall_ChoosingNone_WritesNoFiscalAddon()
    {
        var s = ServiceSettingsMapper.FromClientFiles(null, null, null);
        s.ErpMode = "SAPB1";
        s.SapFiscalAddon = ""; // "Nenhum" escolhido no combo

        var edits = ServiceSettingsMapper.ToEdits(ServiceKind.Web, s);

        Assert.DoesNotContain("SAPB1:FiscalAddon", edits.Keys);
    }

    [Fact]
    public void FromClientFiles_Yokotobi()
    {
        var web = JsonFile.Load(Path.Combine("Fixtures", "yokotobi-web.Production.json"));
        var gateway = JsonFile.Load(Path.Combine("Fixtures", "yokotobi-gateway.Production.json"));

        var s = ServiceSettingsMapper.FromClientFiles(web, gateway, null);

        Assert.Equal("192.168.1.144,1433", s.SqlServer);
        Assert.Equal("idx", s.SqlUser);
        Assert.Equal("IDX_SIAGRO_COMMON", s.CommonDatabase);
        Assert.Equal("IDX_SIAGRO_PRD", s.CompanyDatabase);
        Assert.Equal("SAPB1", s.ErpMode);
        Assert.Equal("SBO_YOKOTOBI_PRD", s.SapDatabase);
        Assert.Equal("SBO-COMMON", s.SapCommonDatabase);
        Assert.Equal("https://192.168.1.144:50000/b1s/v2/", s.SapServiceLayerUrl);
        Assert.Equal("COMERCIO DE CEREAIS YOKOTOBI LTDA", s.CompanyName);
        Assert.Equal(55100, s.WebPort);
        Assert.Equal(55200, s.ReportsPort);
        Assert.Equal("http://192.168.1.144:55000", s.PublicBaseUrl);
    }

    [Fact]
    public void FromClientFiles_PrefilledEditsDoNotChangeConnectionStrings()
    {
        var web = JsonFile.Load(Path.Combine("Fixtures", "yokotobi-web.Production.json"));
        var gateway = JsonFile.Load(Path.Combine("Fixtures", "yokotobi-gateway.Production.json"));
        var s = ServiceSettingsMapper.FromClientFiles(web, gateway, null);

        var merged = AppSettingsMerger.Merge(new JsonObject(), web,
            ServiceSettingsMapper.ToEdits(ServiceKind.Web, s), ServiceSettingsMapper.DropPaths(ServiceKind.Web));

        Assert.DoesNotContain(merged.ChangedKeys, k => k.StartsWith("ConnectionStrings:"));
    }

    [Fact]
    public void FromClientFiles_NothingInstalled_ReturnsDefaults()
    {
        var s = ServiceSettingsMapper.FromClientFiles(null, null, null);

        Assert.Equal(55000, s.GatewayPort);
        Assert.Equal(55100, s.WebPort);
        Assert.Equal(55200, s.ReportsPort);
        Assert.Equal("STANDALONE", s.ErpMode);
    }
}
