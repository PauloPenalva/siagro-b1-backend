using System.Text;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;

namespace SiagroB1.Application.Tests.Nfe;

public class ReceivedDfeXmlServiceTests
{
    private const string FullXml =
        "<nfeProc xmlns=\"http://www.portalfiscal.inf.br/nfe\"><NFe><infNFe Id=\"NFe1\"/></NFe></nfeProc>";

    private static ReceivedDfeXmlService Service(NfeScenario s, FakeNfeSefazClient sefaz,
        ISapReceivedDocumentSource? source = null, string erp = "SAPB1") =>
        new(ReceivedDfeManifestServiceTests.Service(s, sefaz), s.Db, TestConfiguration.Erp(erp), source);

    private static async Task PurchaseCoverageAsync(NfeScenario s, bool enabled)
    {
        var context = s.Db.Context;
        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == 1)
                       ?? context.SapIntegrationSettings.Add(new SapIntegrationSettings { Key = 1 }).Entity;
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = enabled;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
        await s.Db.SaveChangesAsync();
    }

    private static async Task<ReceivedDfe> SeedAddonAsync(NfeScenario s, string? xml = null, long? documentId = 42)
    {
        var row = new ReceivedDfe
        {
            BranchCode = "01", AccessKey = ReceivedDfeManifestServiceTests.Key, Source = ReceivedDfeSource.SapAddon,
            AddonDocumentId = documentId, ManifestationStatus = DfeManifestationStatus.Confirmed, Xml = xml,
            CreatedAt = ReceivedDfeManifestServiceTests.Now,
        };
        s.Db.Context.ReceivedDfes.Add(row);
        await s.Db.SaveChangesAsync();
        return row;
    }

    private static FakeSapReceivedDocumentSource Source(string? xml)
    {
        var source = new FakeSapReceivedDocumentSource();
        if (xml is not null) source.Xmls[42] = Encoding.UTF8.GetBytes(xml);
        return source;
    }

    private static async Task<ReceivedDfe> ReloadAsync(NfeScenario s, int id)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.ReceivedDfes.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private static void AssertSefazUntouched(FakeNfeSefazClient sefaz)
    {
        Assert.Empty(sefaz.ManifestationRequests);
        Assert.Empty(sefaz.DistributionByKeyCalls);
    }

    [Theory]
    [InlineData(FullXml)]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-16\"?><NFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"/>")]
    public async Task Addon_row_fetches_xml_from_source_stores_it_and_does_not_manifest(string xml)
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);
        var sefaz = new FakeNfeSefazClient();
        var source = Source(xml);

        var (content, name) = await Service(s, sefaz, source).GetAsync(row.Id);

        Assert.Equal(xml, Encoding.UTF8.GetString(content));
        Assert.Equal($"{ReceivedDfeManifestServiceTests.Key}-procNFe.xml", name);
        var stored = await ReloadAsync(s, row.Id);
        Assert.Equal(xml, stored.Xml);
        Assert.NotNull(stored.XmlDownloadedAt);
        Assert.Equal(DfeManifestationStatus.Confirmed, stored.ManifestationStatus);
        Assert.Equal(1, source.XmlCalls);
        AssertSefazUntouched(sefaz);
    }

    [Fact]
    public async Task Addon_row_with_stored_xml_does_not_hit_the_source()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s, xml: "<nfeProc/>");
        var source = Source(FullXml);

        var (content, _) = await Service(s, new FakeNfeSefazClient(), source).GetAsync(row.Id);

        Assert.Equal("<nfeProc/>", Encoding.UTF8.GetString(content));
        Assert.Equal(0, source.XmlCalls);
    }

    [Theory]
    [InlineData(42L)]
    [InlineData(null)]
    public async Task Addon_row_without_xml_refuses(long? documentId)
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s, documentId: documentId);
        var sefaz = new FakeNfeSefazClient();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(s, sefaz, Source(null)).GetAsync(row.Id));

        Assert.Equal("O add-on fiscal não tem o XML desta NF-e.", e.Message);
        Assert.Null((await ReloadAsync(s, row.Id)).Xml);
        AssertSefazUntouched(sefaz);
    }

    [Fact]
    public async Task Addon_row_whose_xml_is_only_a_summary_refuses_and_stores_nothing()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);
        var source = Source("<resNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"><chNFe>1</chNFe></resNFe>");

        var e = await Assert.ThrowsAsync<ReceivedDfeSummaryOnlyException>(
            () => Service(s, new FakeNfeSefazClient(), source).GetAsync(row.Id));

        Assert.Equal("O add-on fiscal ainda não tem o XML completo desta NF-e (só o resumo).", e.Message);
        var stored = await ReloadAsync(s, row.Id);
        Assert.Null(stored.Xml);
        Assert.Null(stored.XmlDownloadedAt);
    }

    [Fact]
    public async Task Addon_row_with_unreadable_xml_refuses_and_stores_nothing()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => Service(s, new FakeNfeSefazClient(), Source("<nfeProc")).GetAsync(row.Id));

        Assert.Equal("O XML guardado no add-on fiscal está corrompido.", e.Message);
        Assert.Null((await ReloadAsync(s, row.Id)).Xml);
    }

    [Fact]
    public async Task Addon_out_of_reach_refuses_with_a_readable_message_and_stores_nothing()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);
        var source = Source(null);
        source.Failure = SqlExceptions.Create(4060, "Cannot open database \"DBInvOne\" requested by the login.");

        var e = await Assert.ThrowsAsync<SapAddonUnavailableException>(() => Service(s, new FakeNfeSefazClient(),
            new SapAddonFailureTranslatingSource(source, new TestLogger<SapAddonFailureTranslatingSource>())).GetAsync(row.Id));

        Assert.Equal("Não foi possível consultar o banco do add-on fiscal. Tente novamente em instantes.", e.Message);
        Assert.Null((await ReloadAsync(s, row.Id)).Xml);
    }

    [Fact]
    public async Task Addon_row_without_a_source_refuses()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);
        var sefaz = new FakeNfeSefazClient();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(s, sefaz).GetAsync(row.Id));

        Assert.Equal("O banco do add-on fiscal (SapFiscalAddonDB) não está configurado.", e.Message);
        AssertSefazUntouched(sefaz);
    }

    [Fact]
    public async Task Sefaz_row_keeps_today_path()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await ReceivedDfeManifestServiceTests.SeedAsync(s, DfeManifestationStatus.Acknowledged);
        var sefaz = new FakeNfeSefazClient();
        sefaz.EnqueueDistributionByKey(ReceivedDfeManifestServiceTests.FullInvoiceResult());
        var source = Source(FullXml);

        var dto = await Service(s, sefaz, source).GetDtoAsync(row.Id);

        Assert.Contains("FORNECEDOR LTDA", dto.XmlContent);
        Assert.Equal("01", dto.BranchCode);
        Assert.Single(sefaz.DistributionByKeyCalls);
        Assert.Equal(0, source.XmlCalls);
    }

    [Fact]
    public async Task Dto_of_an_addon_row_carries_the_branch()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s);
        await PurchaseCoverageAsync(s, enabled: true);

        var dto = await Service(s, new FakeNfeSefazClient(), Source(FullXml)).GetDtoAsync(row.Id);

        Assert.Equal((FullXml, $"{ReceivedDfeManifestServiceTests.Key}-procNFe.xml", "01"),
            (dto.XmlContent, dto.FileName, dto.BranchCode));
    }

    /// <summary>Nem o XML já guardado sai: com a chave desligada a caixa não existe.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("<nfeProc/>")]
    public async Task Dto_of_an_addon_row_is_refused_with_the_purchase_key_off(string? stored)
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await SeedAddonAsync(s, xml: stored);
        await PurchaseCoverageAsync(s, enabled: false);
        var source = Source(FullXml);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(s, new FakeNfeSefazClient(), source).GetDtoAsync(row.Id));

        Assert.Equal("A cobertura fiscal não está ligada.", e.Message);
        Assert.Equal(0, source.XmlCalls);
    }

    /// <summary>A linha da SEFAZ não depende da chave, em nenhum dos dois modos.</summary>
    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public async Task Dto_of_a_sefaz_row_does_not_depend_on_the_purchase_key(string erp)
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await ReceivedDfeManifestServiceTests.SeedAsync(s, xml: "<nfeProc/>");

        Assert.Equal("<nfeProc/>", (await Service(s, new FakeNfeSefazClient(), erp: erp).GetDtoAsync(row.Id)).XmlContent);
    }

    [Fact]
    public async Task GetXml_AlreadyStored_DoesNotCallSefaz()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await ReceivedDfeManifestServiceTests.SeedAsync(s, xml: "<nfeProc/>");
        var sefaz = new FakeNfeSefazClient();

        var (content, name) = await Service(s, sefaz).GetAsync(row.Id);

        Assert.Equal("<nfeProc/>", Encoding.UTF8.GetString(content));
        Assert.Equal($"{ReceivedDfeManifestServiceTests.Key}-procNFe.xml", name);
        Assert.Empty(sefaz.DistributionByKeyCalls);
    }

    [Fact]
    public async Task GetXml_FromNone_SendsAcknowledgementThenDownloads()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await ReceivedDfeManifestServiceTests.SeedAsync(s);
        var sefaz = new FakeNfeSefazClient();
        sefaz.ManifestationResponses.Enqueue(r => FakeNfeSefazClient.ManifestationRegistered(r));
        sefaz.EnqueueDistributionByKey(ReceivedDfeManifestServiceTests.FullInvoiceResult());

        var (content, name) = await Service(s, sefaz).GetAsync(row.Id);

        Assert.Contains("<nfeProc", Encoding.UTF8.GetString(content));
        Assert.EndsWith("-procNFe.xml", name);
        Assert.Equal(NfeManifestationType.Acknowledgement, Assert.Single(sefaz.ManifestationRequests).Type);
        Assert.Single(sefaz.DistributionByKeyCalls);
    }

    [Fact]
    public async Task GetXml_NotAvailable_Throws()
    {
        var s = await NfeTestSeed.SeedAsync();
        var row = await ReceivedDfeManifestServiceTests.SeedAsync(s, DfeManifestationStatus.Acknowledged);
        var sefaz = new FakeNfeSefazClient();
        sefaz.EnqueueDistributionByKey(ReceivedDfeManifestServiceTests.NotAvailableResult());

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(s, sefaz).GetAsync(row.Id));

        Assert.Equal("O XML ainda não está disponível na SEFAZ. Tente novamente mais tarde.", e.Message);
    }
}
