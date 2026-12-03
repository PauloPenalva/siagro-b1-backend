using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NFe.Classes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Certificates;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Fiscal.Tests.Support;
using SiagroB1.Infra;
using SiagroB1.Reports.Services;

namespace SiagroB1.Application.Tests.Reports;

/// <summary>O DANFE sai do procNFe gravado, pelo NFeRetratoRtc.frx (leiaute derivado do NFeRetrato.frx da Zeus para a NT 2026.010).</summary>
public class DanfeReportServiceTests
{
    [Fact]
    public async Task Authorized_nfe_renders_a_pdf()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.Input(), settings);
        var invoiceKey = Guid.NewGuid();
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoiceKey, Kind = NfeXmlKind.Authorized, CreatedAt = DateTime.Now,
            Xml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!),
        });
        await db.SaveChangesAsync();

        var contentRoot = Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        var environment = new TestWebHostEnvironment(contentRoot);
        var header = new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());

        var (pdf, fileName) = await new DanfeReportService(db, environment, header).GeneratePdfAsync(invoiceKey);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal($"{signed.AccessKey}-danfe.pdf", fileName);
    }

    [Fact]
    public async Task Export_nfe_with_taxable_unit_renders_a_pdf()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var item = NfeTestData.Item() with
        {
            Cfop = "5504", TaxableUnitOfMeasure = "TON", TaxableQuantity = 30m, TaxableUnitPrice = 2000m,
        };
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.Input() with { Items = [item] }, settings);
        var invoiceKey = Guid.NewGuid();
        var procXml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!);
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoiceKey, Kind = NfeXmlKind.Authorized, CreatedAt = DateTime.Now,
            Xml = procXml,
        });
        await db.SaveChangesAsync();

        var contentRoot = Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        var environment = new TestWebHostEnvironment(contentRoot);
        var header = new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());

        var (pdf, _) = await new DanfeReportService(db, environment, header).GeneratePdfAsync(invoiceKey);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        // As duas unidades só saem impressas se a precisão lida do XML pedir "Ambos".
        var proc = new nfeProc().CarregarDeXmlString(procXml);
        Assert.True(DanfeItemPrecision.From(proc.NFe.infNFe.det.Select(d => d.prod)).BothUnits);
    }

    [Fact]
    public async Task Without_authorized_nfe_it_is_not_found()
    {
        var db = TestDb.CreateUnitOfWork();
        var contentRoot = Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot");
        var environment = new TestWebHostEnvironment(contentRoot);
        var header = new ReportHeaderService(environment, new ConfigurationBuilder().Build(), NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());

        await Assert.ThrowsAsync<NotFoundException>(() =>
            new DanfeReportService(db, environment, header).GeneratePdfAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Authorized_purchase_nfe_renders_a_pdf()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.PurchaseEntryInput(), settings);
        var invoiceKey = Guid.NewGuid();
        db.Context.PurchaseInvoiceNfeXmls.Add(new PurchaseInvoiceNfeXml
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoiceKey, Kind = NfeXmlKind.Authorized, CreatedAt = DateTime.Now,
            Xml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!),
        });
        await db.SaveChangesAsync();

        var contentRoot = Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        var environment = new TestWebHostEnvironment(contentRoot);
        var header = new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());

        var (pdf, fileName) = await new DanfeReportService(db, environment, header).GeneratePurchasePdfAsync(invoiceKey);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal($"{signed.AccessKey}-danfe.pdf", fileName);
    }

    [Fact]
    public async Task Cancelled_nfe_danfe_is_generated()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.Input(), settings);
        var invoiceKey = Guid.NewGuid();
        db.Context.SalesInvoices.Add(new SalesInvoice { Key = invoiceKey, CardCode = "C1", NfeStatus = NfeStatus.Cancelled });
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoiceKey, Kind = NfeXmlKind.Authorized, CreatedAt = DateTime.Now,
            Xml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!),
        });
        await db.SaveChangesAsync();

        var contentRoot = Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        var environment = new TestWebHostEnvironment(contentRoot);
        var header = new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());

        var (pdf, _) = await new DanfeReportService(db, environment, header).GeneratePdfAsync(invoiceKey);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
    }

    private static (DanfeReportService Service, string Xml, string AccessKey, IUnitOfWork Db) LegacyDanfeSetup()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.Input(), settings);
        var xml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        var environment = new TestWebHostEnvironment(Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot"));
        var header = new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved());
        return (new DanfeReportService(db, environment, header), xml, signed.AccessKey, db);
    }

    [Fact]
    public async Task Legacy_history_danfe_renders_a_pdf_from_the_xml()
    {
        var (service, xml, accessKey, db) = LegacyDanfeSetup();
        var key = Guid.NewGuid();
        db.Context.LegacyNfes.Add(new LegacyNfe { Key = key, AccessKey = accessKey, Status = LegacyNfeStatus.Authorized, Xml = xml });
        await db.SaveChangesAsync();

        var (pdf, fileName) = await service.GenerateLegacyPdfAsync(key);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal($"{accessKey}-danfe.pdf", fileName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_history_danfe_carries_the_logo_when_the_issuer_is_an_own_branch(bool masked)
    {
        var (service, xml, _, db) = LegacyDanfeSetup();
        var cnpj = new NFe.Classes.nfeProc().CarregarDeXmlString(xml).NFe.infNFe.emit.CNPJ;
        var taxId = masked ? $"{cnpj[..2]}.{cnpj[2..5]}.{cnpj[5..8]}/{cnpj[8..12]}-{cnpj[12..]}" : cnpj;
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "Matriz", TaxId = taxId });
        await db.SaveChangesAsync();

        Assert.True(await service.LegacyIssuerIsOwnBranchAsync(xml));
    }

    [Fact]
    public async Task Legacy_history_danfe_pdf_embeds_the_logo_only_for_an_own_branch()
    {
        var (service, xml, accessKey, db) = LegacyDanfeSetup();
        var key = Guid.NewGuid();
        db.Context.LegacyNfes.Add(new LegacyNfe { Key = key, AccessKey = accessKey, Status = LegacyNfeStatus.Authorized, Xml = xml });
        await db.SaveChangesAsync();
        var (withoutBranch, _) = await service.GenerateLegacyPdfAsync(key);

        var cnpj = new NFe.Classes.nfeProc().CarregarDeXmlString(xml).NFe.infNFe.emit.CNPJ;
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "Matriz", TaxId = cnpj });
        await db.SaveChangesAsync();
        var (withBranch, _) = await service.GenerateLegacyPdfAsync(key);

        static int Images(byte[] pdf) => System.Text.RegularExpressions.Regex.Matches(System.Text.Encoding.Latin1.GetString(pdf), @"/Subtype\s*/Image").Count;
        Assert.True(withBranch.Length > withoutBranch.Length + 1000, $"bytes: com filial {withBranch.Length}, sem {withoutBranch.Length}; imagens {Images(withBranch)}/{Images(withoutBranch)}");
    }

    [Fact]
    public async Task Legacy_history_danfe_has_no_logo_when_the_issuer_is_another_company()
    {
        var (service, xml, _, db) = LegacyDanfeSetup();
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "Outra", TaxId = "11222333000181" });
        await db.SaveChangesAsync();

        Assert.False(await service.LegacyIssuerIsOwnBranchAsync(xml));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Legacy_history_danfe_without_xml_is_not_found(string? xml)
    {
        var (service, _, accessKey, db) = LegacyDanfeSetup();
        var key = Guid.NewGuid();
        db.Context.LegacyNfes.Add(new LegacyNfe { Key = key, AccessKey = accessKey, Status = LegacyNfeStatus.Authorized, Xml = xml });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => service.GenerateLegacyPdfAsync(key));
    }

    [Fact]
    public async Task Legacy_history_danfe_of_unknown_nfe_is_not_found()
    {
        var (service, _, _, _) = LegacyDanfeSetup();

        await Assert.ThrowsAsync<NotFoundException>(() => service.GenerateLegacyPdfAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Legacy_history_danfe_of_cancelled_nfe_is_marked_cancelled()
    {
        var (service, xml, accessKey, db) = LegacyDanfeSetup();
        var authorizedKey = Guid.NewGuid();
        var cancelledKey = Guid.NewGuid();
        db.Context.LegacyNfes.Add(new LegacyNfe { Key = authorizedKey, AccessKey = accessKey, Status = LegacyNfeStatus.Authorized, Xml = xml });
        db.Context.LegacyNfes.Add(new LegacyNfe { Key = cancelledKey, AccessKey = accessKey + "X", Status = LegacyNfeStatus.Cancelled, Xml = xml });
        await db.SaveChangesAsync();

        var (authorized, _) = await service.GenerateLegacyPdfAsync(authorizedKey);
        var (cancelled, _) = await service.GenerateLegacyPdfAsync(cancelledKey);

        // O carimbo "DOCUMENTO CANCELADO" da Zeus muda o conteúdo do PDF.
        Assert.NotEqual(authorized.Length, cancelled.Length);
    }

    [Fact]
    public async Task Registered_correction_renders_a_pdf()
    {
        var db = TestDb.CreateUnitOfWork();
        using var certificate = CertificateLoader.Load(TestCertificates.CreatePfx(), TestCertificates.Password);
        var settings = new NfeServiceSettings(NfeEnvironment.Homologation, "SP", certificate, NfeServiceSettings.DefaultSchemasDirectory);
        var signed = NfeSigner.BuildSignAndValidate(NfeTestData.Input(), settings);
        var invoiceKey = Guid.NewGuid();
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoiceKey, Kind = NfeXmlKind.Authorized, CreatedAt = DateTime.Now,
            Xml = NfeProcComposer.Compose(signed.Xml, FakeNfeSefazClient.Authorized(signed.AccessKey).ProtocolXml!),
        });
        db.Context.SalesInvoiceNfeCorrections.Add(new SalesInvoiceNfeCorrection
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoiceKey, Sequence = 1, Text = "Placa correta XYZ9K87",
            StatusCode = 135, Reason = "Evento registrado e vinculado a NF-e", CreatedAt = DateTime.Now,
            ProcEventXml = CorrectionProcEvent(signed.AccessKey),
        });
        await db.SaveChangesAsync();

        var (pdf, fileName) = await Service(db).GenerateCorrectionPdfAsync(invoiceKey, 1);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal($"{signed.AccessKey}-cce-1.pdf", fileName);
    }

    [Fact]
    public async Task Missing_correction_is_not_found()
    {
        var db = TestDb.CreateUnitOfWork();

        await Assert.ThrowsAsync<NotFoundException>(() => Service(db).GenerateCorrectionPdfAsync(Guid.NewGuid(), 1));
    }

    private static DanfeReportService Service(UnitOfWork db)
    {
        var environment = new TestWebHostEnvironment(Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot"));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanyLogoPath"] = "wwwroot/images/logo.png" })
            .Build();
        return new DanfeReportService(db, environment,
            new ReportHeaderService(environment, configuration, NullLogger<ReportHeaderService>.Instance, FakeCompanyContext.Unresolved()));
    }

    /// <summary>procEventoNFe real de CC-e (serializado pela Zeus), como o envio grava.</summary>
    private static string CorrectionProcEvent(string accessKey) => DFe.Utils.FuncoesXml.ClasseParaXmlString(
        new NFe.Classes.Servicos.Consulta.procEventoNFe
        {
            versao = "1.00",
            evento = new NFe.Classes.Servicos.Evento.evento
            {
                versao = "1.00",
                infEvento = new NFe.Classes.Servicos.Evento.infEventoEnv
                {
                    Id = $"ID110110{accessKey}01", cOrgao = DFe.Classes.Entidades.Estado.SP,
                    tpAmb = DFe.Classes.Flags.TipoAmbiente.Homologacao, CNPJ = accessKey.Substring(6, 14), chNFe = accessKey,
                    dhEvento = new DateTimeOffset(2026, 10, 6, 9, 15, 0, TimeSpan.FromHours(-3)),
                    tpEvento = NFe.Classes.Servicos.Tipos.NFeTipoEvento.TeNfeCartaCorrecao, nSeqEvento = 1, verEvento = "1.00",
                    detEvento = new NFe.Classes.Servicos.Evento.detEvento
                    {
                        versao = "1.00", descEvento = "Carta de Correcao", xCorrecao = "Placa correta XYZ9K87",
                        xCondUso = "A Carta de Correcao e disciplinada pelo paragrafo 1o-A do art. 7o do Convenio S/N",
                    },
                },
            },
            retEvento = new NFe.Classes.Servicos.Evento.retEvento
            {
                versao = "1.00",
                infEvento = new NFe.Classes.Servicos.Evento.infEventoRet
                {
                    tpAmb = DFe.Classes.Flags.TipoAmbiente.Homologacao, cOrgao = DFe.Classes.Entidades.Estado.SP,
                    cStat = 135, xMotivo = "Evento registrado e vinculado a NF-e", chNFe = accessKey,
                    tpEvento = NFe.Classes.Servicos.Tipos.NFeTipoEvento.TeNfeCartaCorrecao, nSeqEvento = 1,
                    dhRegEvento = new DateTime(2026, 10, 6, 9, 15, 5), nProt = "135260000000201",
                },
            },
        });
}
