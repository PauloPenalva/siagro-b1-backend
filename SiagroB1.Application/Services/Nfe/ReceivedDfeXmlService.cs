using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>O add-on fiscal do SAP só tem o resumo (resNFe) da NF-e: a adoção da nota do SAP segue sem o XML.</summary>
public sealed class ReceivedDfeSummaryOnlyException() : DefaultException(ReceivedDfeXmlService.SummaryOnlyMessage);

/// <summary>
/// XML completo (procNFe) de um DF-e recebido. Sem o XML guardado, baixa por chave; documento ainda sem manifestação
/// recebe a Ciência da Operação automaticamente, que é o que a SEFAZ exige para liberar o XML. A linha copiada do add-on
/// fiscal do SAP (GAC-1226) busca o XML no banco do add-on e não manifesta nada.
/// </summary>
/// <param name="source">Só existe em SAPB1.</param>
public class ReceivedDfeXmlService(ReceivedDfeManifestService manifest, IUnitOfWork db, IConfiguration configuration,
    ISapReceivedDocumentSource? source = null)
{
    public const string SummaryOnlyMessage = "O add-on fiscal ainda não tem o XML completo desta NF-e (só o resumo).";

    /// <summary>
    /// O XML para a tela, com a filial da linha. O da linha do add-on só sai com a cobertura de compra ligada, como o resto da
    /// caixa do SAPB1.
    /// </summary>
    public async Task<ReceivedDfeXmlDto> GetDtoAsync(int id, CancellationToken ct = default)
    {
        var row = await manifest.LoadAsync(id, ct);
        if (row.Source == ReceivedDfeSource.SapAddon
            && await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is null)
            throw new DefaultException(FiscalCoverageManualGuard.DisabledMessage);

        var (content, fileName) = await GetAsync(id, ct);

        return new ReceivedDfeXmlDto(Encoding.UTF8.GetString(content), fileName, row.BranchCode);
    }

    public async Task<(byte[] Content, string FileName)> GetAsync(int id, CancellationToken ct = default)
    {
        var row = await manifest.LoadAsync(id, ct);

        if (row.Xml is null && row.Source == ReceivedDfeSource.SapAddon)
            await FetchFromAddonAsync(row, ct);
        else if (row.Xml is null)
            row = row.ManifestationStatus == DfeManifestationStatus.None
                ? await manifest.ExecuteAsync(id, NfeManifestationType.Acknowledgement, null, ct) // já tenta baixar o XML
                : await manifest.DownloadXmlAsync(id, ct);

        if (row.Xml is null)
            throw new DefaultException("O XML ainda não está disponível na SEFAZ. Tente novamente mais tarde.");

        return (Encoding.UTF8.GetBytes(row.Xml), $"{row.AccessKey}-procNFe.xml");
    }

    private async Task FetchFromAddonAsync(ReceivedDfe row, CancellationToken ct)
    {
        if (source is null)
            throw new DefaultException(UnavailableSapReceivedDocumentSource.NotConfiguredMessage);

        var content = row.AddonDocumentId is { } documentId ? await source.XmlAsync(documentId, ct) : null;

        if (content is null)
            throw new DefaultException("O add-on fiscal não tem o XML desta NF-e.");

        var xml = Encoding.UTF8.GetString(content);

        // O documento pode ser só o resumo (resNFe): guardá-lo como XML da nota impediria buscar o completo depois.
        if (RootName(xml) is not ("nfeProc" or "NFe"))
            throw new ReceivedDfeSummaryOnlyException();

        row.Xml = xml;
        row.XmlDownloadedAt = NfeIssueInputAssembler.BrasiliaNow();
        await db.SaveChangesAsync();
    }

    private static string RootName(string xml)
    {
        try
        {
            return XDocument.Parse(xml).Root!.Name.LocalName;
        }
        catch (XmlException)
        {
            throw new DefaultException("O XML guardado no add-on fiscal está corrompido.");
        }
    }
}
