using DFe.Utils;
using Microsoft.EntityFrameworkCore;
using NFe.Classes;
using NFe.Classes.Servicos.Consulta;
using NFe.Danfe.Base.NFe;
using NFe.Danfe.OpenFast.NFe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Nfe;

namespace SiagroB1.Reports.Services;

/// <summary>
/// DANFE da NF-e autorizada e PDF da carta de correção (CC-e), a partir do procNFe gravado, com o layout FastReport derivado do da Zeus
/// (ThirdParty/Zeus-LGPL, DLL própria NFe.Danfe.Base; o NFeRetratoRtc.frx é a cópia modificada para a NT 2026.010). Homologação sai com a marca
/// "sem valor fiscal" do próprio layout. Casas decimais e unidades impressas saem do XML (<see cref="DanfeItemPrecision"/>). ⚠️ O caminho padrão do .frx na Zeus usa barra invertida e
/// falha no Linux: o caminho vai absoluto. ⚠️ O script do .frx usa <c>Environment.NewLine</c>: exige
/// desligar os stubs de script do FastReport (ver <see cref="DisableScriptStubs"/>).
/// </summary>
public class DanfeReportService(IUnitOfWork db, IWebHostEnvironment env, ReportHeaderService header)
{
    /// <summary>
    /// ⚠️ Desliga os stubs de segurança do FastReport, e com eles toda a validação de script: no
    /// FastReport.OpenSource 2026.1.3 a StopList/RegexStopList nunca é lida pelo núcleo, então nada mais
    /// barra o script. Os stubs declaram um <c>System.Environment</c> vazio e o script do NFeRetratoRtc.frx
    /// (herdado do NFeRetrato.frx da Zeus) usa <c>Environment.NewLine</c> (CS0117 "don't use the method 'NewLine'"). Aceito porque todo .frx
    /// é arquivo versionado no repositório (nenhum modelo vem do usuário ou do banco). Armadilha: nunca
    /// carregue um modelo de fora do repositório sem restaurar a validação. Chamado uma vez no startup
    /// do Reports e pelo módulo de inicialização dos testes (que não passam pelo Program.cs).
    /// </summary>
    public static void DisableScriptStubs()
    {
        // ScriptSecurityProps só nasce quando EnableScriptSecurity é definido explicitamente.
        FastReport.Utils.Config.WebMode = true;
        FastReport.Utils.Config.EnableScriptSecurity = true;
        FastReport.Utils.Config.ScriptSecurityProps.AddStubClasses = false;
    }

    public async Task<(byte[] Pdf, string FileName)> GeneratePdfAsync(Guid invoiceKey)
    {
        var xml = await db.Context.SalesInvoiceNfeXmls.LatestAuthorizedXmlAsync(invoiceKey);
        var cancelled = await db.Context.SalesInvoices.AsNoTracking()
            .AnyAsync(x => x.Key == invoiceKey && x.NfeStatus == NfeStatus.Cancelled);
        return Render(xml, cancelled);
    }

    /// <summary>DANFE da NF-e do documento de entrada (entrada própria ou devolução de compra).</summary>
    public async Task<(byte[] Pdf, string FileName)> GeneratePurchasePdfAsync(Guid invoiceKey)
    {
        var xml = await db.Context.PurchaseInvoiceNfeXmls.LatestAuthorizedXmlAsync(invoiceKey);
        var cancelled = await db.Context.PurchaseInvoices.AsNoTracking()
            .AnyAsync(x => x.Key == invoiceKey && x.NfeStatus == NfeStatus.Cancelled);
        return Render(xml, cancelled);
    }

    /// <summary>
    /// DANFE de uma NF-e do histórico importado do legado (LEGACY_NFES), a partir do XML guardado. Logo só se o
    /// emitente for filial desta instância: o legado pode ter notas de outras empresas.
    /// Nota sem XML (a importação nem sempre o traz) é 404, nunca 500.
    /// </summary>
    public async Task<(byte[] Pdf, string FileName)> GenerateLegacyPdfAsync(Guid legacyNfeKey)
    {
        var nfe = await db.Context.LegacyNfes.AsNoTracking()
            .Where(x => x.Key == legacyNfeKey)
            .Select(x => new { x.Xml, x.Status })
            .FirstOrDefaultAsync() ?? throw new NotFoundException("NF-e do histórico não encontrada.");
        if (string.IsNullOrWhiteSpace(nfe.Xml))
            throw new NotFoundException("A NF-e do histórico não tem XML guardado para gerar o DANFE.");
        return Render(nfe.Xml, nfe.Status == LegacyNfeStatus.Cancelled, includeLogo: await LegacyIssuerIsOwnBranchAsync(nfe.Xml));
    }

    /// <summary>
    /// O emitente da nota do legado é uma filial desta instância (CNPJ do XML igual ao de BRANCHS, com ou sem
    /// máscara)? Só então o logo da instância vai no DANFE; nota de outra empresa do legado sai sem logo.
    /// </summary>
    internal async Task<bool> LegacyIssuerIsOwnBranchAsync(string xml)
    {
        var issuer = OnlyDigits(new nfeProc().CarregarDeXmlString(xml).NFe.infNFe.emit.CNPJ);
        if (issuer.Length == 0) return false;
        var taxIds = await db.Context.Branchs.AsNoTracking().Select(x => x.TaxId).ToListAsync();
        return taxIds.Any(t => OnlyDigits(t) == issuer);
    }

    private static string OnlyDigits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());

    /// <summary>PDF de uma CC-e do documento de saída: procNFe autorizado + procEventoNFe da carta (NFeEvento.frx da Zeus).</summary>
    public async Task<(byte[] Pdf, string FileName)> GenerateCorrectionPdfAsync(Guid invoiceKey, int sequence)
    {
        var eventXml = await db.Context.SalesInvoiceNfeCorrections.AsNoTracking()
            .Where(x => x.SalesInvoiceKey == invoiceKey && x.Sequence == sequence)
            .Select(x => x.ProcEventXml)
            .FirstOrDefaultAsync() ?? throw new NotFoundException("Carta de correção não encontrada ou sem o XML do evento.");
        var xml = await db.Context.SalesInvoiceNfeXmls.LatestAuthorizedXmlAsync(invoiceKey);
        return RenderCorrection(xml, eventXml, sequence);
    }

    /// <summary>PDF de uma CC-e do documento de entrada.</summary>
    public async Task<(byte[] Pdf, string FileName)> GeneratePurchaseCorrectionPdfAsync(Guid invoiceKey, int sequence)
    {
        var eventXml = await db.Context.PurchaseInvoiceNfeCorrections.AsNoTracking()
            .Where(x => x.PurchaseInvoiceKey == invoiceKey && x.Sequence == sequence)
            .Select(x => x.ProcEventXml)
            .FirstOrDefaultAsync() ?? throw new NotFoundException("Carta de correção não encontrada ou sem o XML do evento.");
        var xml = await db.Context.PurchaseInvoiceNfeXmls.LatestAuthorizedXmlAsync(invoiceKey);
        return RenderCorrection(xml, eventXml, sequence);
    }

    private (byte[] Pdf, string FileName) RenderCorrection(string xml, string eventXml, int sequence)
    {
        var proc = new nfeProc().CarregarDeXmlString(xml);
        var procEvent = FuncoesXml.XmlStringParaClasse<procEventoNFe>(eventXml);
        var template = Path.Combine(env.ContentRootPath, "ThirdParty", "Zeus-LGPL", "NFe.Danfe.Base", "NFe", "NFeEvento.frx");

        FastReport.Utils.Config.WebMode = true;

        var report = new DanfeFrEvento(proc, procEvent, new ConfiguracaoDanfeNfe(header.LogoBytes()),
            desenvolvedor: "IDX Consultoria e Sistemas", arquivoRelatorio: template);
        using var relatorio = report.Relatorio;

        relatorio.Prepare();
        return (PdfExporter.Export(relatorio, null), $"{proc.protNFe.infProt.chNFe}-cce-{sequence}.pdf");
    }

    private (byte[] Pdf, string FileName) Render(string xml, bool cancelled, bool includeLogo = true)
    {
        using var report = Prepare(xml, cancelled, includeLogo);
        var accessKey = new nfeProc().CarregarDeXmlString(xml).protNFe.infProt.chNFe;
        return (PdfExporter.Export(report, null), $"{accessKey}-danfe.pdf");
    }

    /// <summary>
    /// Monta o DANFE pelo leiaute derivado (NFeRetratoRtc.frx), entrega os parâmetros da Reforma Tributária
    /// e devolve o relatório já preparado. Quem chama descarta.
    /// </summary>
    internal FastReport.Report Prepare(string xml, bool cancelled, bool includeLogo = true)
    {
        var proc = new nfeProc().CarregarDeXmlString(xml);
        var template = Path.Combine(env.ContentRootPath, "ThirdParty", "Zeus-LGPL", "NFe.Danfe.Base", "NFe", "NFeRetratoRtc.frx");

        FastReport.Utils.Config.WebMode = true;

        // Precisão e unidades vêm do próprio XML (spec 2026-10-14 §1): o padrão da Zeus (2 casas) arredonda o que foi autorizado.
        var precision = DanfeItemPrecision.From(proc.NFe.infNFe.det.Select(d => d.prod));
        var configuration = new ConfiguracaoDanfeNfe(includeLogo ? DanfeLogo.FitToBox(header.LogoBytes()) : null, documentoCancelado: cancelled)
        {
            DecimaisQuantidadeItem = precision.QuantityDecimals,
            DecimaisValorUnitario = precision.UnitPriceDecimals,
            ImprimirUnidQtdeValor = precision.BothUnits ? ImprimirUnidQtdeValor.Ambos : ImprimirUnidQtdeValor.Comercial,
        };

        // NF-e cancelada: a Zeus estampa "DOCUMENTO CANCELADO" no layout.
        var danfe = new DanfeFrNfe(proc, configuration,
            desenvolvedor: "IDX Consultoria e Sistemas", arquivoRelatorio: template);
        var report = danfe.Relatorio;
        try
        {
            DanfeRtcData.From(proc).ApplyTo(report);
            report.Prepare();
            return report;
        }
        catch
        {
            report.Dispose();
            throw;
        }
    }
}
