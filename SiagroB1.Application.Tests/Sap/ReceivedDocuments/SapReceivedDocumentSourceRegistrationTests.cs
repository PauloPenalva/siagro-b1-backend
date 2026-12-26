using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Extensions;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

public class SapReceivedDocumentSourceRegistrationTests
{
    /// <summary>Só monta o container: nada abre conexão.</summary>
    private static ISapReceivedDocumentSource Resolve(string? addon, string? addonDb)
    {
        var services = new ServiceCollection().AddLogging().AddSapFiscalAddon(TestConfiguration.With(
            ("SAPB1:FiscalAddon", addon),
            ("SAPB1:CompanyDB", "SBO_X"),
            ("SAPB1:TaxPlusApi:Url", "http://taxplus.local:5000"),
            ("SAPB1:TaxPlusApi:Token", "tok"),
            ("ConnectionStrings:SapDB", "Server=x;Database=SBO_X"),
            ("ConnectionStrings:SapFiscalAddonDB", addonDb)));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ISapReceivedDocumentSource>();
    }

    [Theory]
    [InlineData("TaxPlusApi")]
    [InlineData("InvOne")]
    [InlineData(null)]
    public void With_the_addon_connection_resolves_the_addon_source_whatever_the_fiscal_addon(string? addon)
    {
        var source = Resolve(addon, "Server=x;Database=y");

        Assert.IsType<SapAddonFailureTranslatingSource>(source);
        Assert.True(source.IsAvailable);
    }

    [Theory]
    [InlineData("TaxPlusApi", null)]
    [InlineData("TaxPlusApi", "  ")]
    [InlineData(null, null)]
    public void Without_the_addon_connection_resolves_the_unavailable_source(string? addon, string? addonDb)
    {
        var source = Resolve(addon, addonDb);

        Assert.IsType<UnavailableSapReceivedDocumentSource>(source);
        Assert.False(source.IsAvailable);
    }

    [Fact]
    public async Task Unavailable_source_refuses_every_read()
    {
        var source = Resolve("TaxPlusApi", null);
        var since = new DateTime(2026, 1, 1);
        Func<Task>[] reads =
        [
            () => source.CompanyIdsAsync("SBO_X", default),
            () => source.FirstDocumentIdSinceAsync(since, default),
            () => source.FirstEventIdSinceAsync(since, default),
            () => source.FirstStatusHistoryIdSinceAsync(since, default),
            () => source.DocumentsAfterAsync(0, 10, default),
            () => source.EventsAfterAsync(0, 10, default),
            () => source.StatusHistoryAfterAsync(0, 10, default),
            () => source.DocumentsByIdAsync([1L], default),
            () => source.XmlAsync(1, default),
        ];

        foreach (var read in reads)
        {
            var ex = await Assert.ThrowsAsync<DefaultException>(read);
            Assert.Equal("O banco do add-on fiscal (SapFiscalAddonDB) não está configurado.", ex.Message);
        }
    }
}
