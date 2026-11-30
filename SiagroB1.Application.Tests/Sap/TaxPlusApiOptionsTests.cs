using Microsoft.Extensions.Configuration;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

public class TaxPlusApiOptionsTests
{
    private static TaxPlusApiOptions From(string? url = "http://taxplus.local:5000", string? token = "tok-secreto",
        string? companyDb = "SBO_X")
    {
        var values = new Dictionary<string, string?>
        {
            ["SAPB1:TaxPlusApi:Url"] = url,
            ["SAPB1:TaxPlusApi:Token"] = token,
            ["SAPB1:CompanyDB"] = companyDb,
        };
        return TaxPlusApiOptions.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Fact]
    public void Complete_configuration_has_no_missing_keys()
    {
        var options = From();

        Assert.Empty(options.MissingKeys());
        Assert.Equal("SBO_X", options.CompanyDb);
    }

    [Theory]
    [InlineData("")]
    [InlineData("taxplus.local:5000/relativa")]
    [InlineData(null)]
    public void Invalid_url_is_reported(string? url) =>
        Assert.Equal(["SAPB1:TaxPlusApi:Url"], From(url: url).MissingKeys());

    [Fact]
    public void Empty_token_is_reported() =>
        Assert.Equal(["SAPB1:TaxPlusApi:Token"], From(token: " ").MissingKeys());

    [Fact]
    public void Empty_company_db_is_reported() =>
        Assert.Equal(["SAPB1:CompanyDB"], From(companyDb: "").MissingKeys());

    [Fact]
    public void ToString_does_not_print_the_token()
    {
        var text = From().ToString();

        Assert.DoesNotContain("tok-secreto", text);
        Assert.Contains("SBO_X", text);
    }
}
