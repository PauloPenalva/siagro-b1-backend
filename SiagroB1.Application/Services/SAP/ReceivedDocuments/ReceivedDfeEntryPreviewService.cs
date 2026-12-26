using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>O que o "Dar entrada" vai fazer com a NF-e: adotar a nota do SAP, lançar, produtor rural ou nada.</summary>
public enum ReceivedDfeEntryMode { Adopt = 0, Post = 1, Producer = 2, Blocked = 3 }

/// <param name="Mode">Nome de <see cref="ReceivedDfeEntryMode"/>.</param>
/// <param name="Message">O motivo, só em <c>Blocked</c>.</param>
/// <param name="Warning">Aviso de rascunho no SAP.</param>
public sealed record ReceivedDfeEntryPreviewDto(int Id, string Mode, int? SapDocEntry, int? SapDocNum, string? Message, string? Warning);

/// <summary>
/// Prévia do "Dar entrada" da caixa do SAPB1 (GAC-1226 A2). Relê a linha do add-on antes de decidir (a cópia pode estar
/// atrasada) e grava o que mudou nela — é a única gravação daqui. Só registrada em SAPB1.
/// </summary>
public class ReceivedDfeEntryPreviewService(IUnitOfWork db, IConfiguration configuration, SapPurchaseInvoiceReader reader,
    IBusinessPartnerService partners, SapRuralProducerNoteRule ruralProducers, ILogger<ReceivedDfeEntryPreviewService> logger,
    ISapReceivedDocumentSource? source = null)
{
    public const string NotFoundMessage = "NF-e recebida não encontrada.";
    public const string CancelledMessage = "Esta NF-e foi cancelada na SEFAZ.";
    public const string AlreadyEnteredMessage = "Esta NF-e já tem documento de entrada.";
    public const string UnknownIssuerMessage = "Nenhum parceiro cadastrado com o CNPJ/CPF {0} do emitente.";
    public const string NoIssuerTaxIdMessage = "Esta NF-e não tem o CNPJ/CPF do emitente.";
    public const string DuplicateLiveNotesMessage =
        "Há mais de uma nota de entrada ativa no SAP para esta NF-e (nº {0}). Cancele no SAP a duplicada antes de dar entrada.";
    public const string PostedNoteNotFoundMessage =
        "O add-on fiscal indica que esta NF-e já foi lançada no SAP, mas a nota não foi localizada. Confira o lançamento no SAP.";
    /// <summary>
    /// A contra-nota digitada pelo fiscal leva a chave da NF do produtor e passaria por nota de terceiro; adotada assim, a NF
    /// nunca receberia cobertura.
    /// </summary>
    public const string CounterNoteInSapMessage = "A contra-nota desta NF-e já está lançada no SAP. "
                                                  + "A adoção de contra-nota lançada no SAP não está disponível.";
    public const string SummaryOnlyMessage = ReceivedDfeXmlService.SummaryOnlyMessage;
    public const string DraftWarning =
        "Existe um rascunho desta nota no SAP (nº {0}). Combine com o fiscal antes de lançar pelo Siagro.";

    public async Task<ReceivedDfeEntryPreviewDto> ExecuteAsync(int id, CancellationToken ct = default)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is null)
            throw new DefaultException(FiscalCoverageManualGuard.DisabledMessage);

        var row = await db.Context.ReceivedDfes.FirstOrDefaultAsync(x => x.Id == id
                      && x.Source == ReceivedDfeSource.SapAddon
                      && x.ManifestationStatus == DfeManifestationStatus.Confirmed, ct)
                  ?? throw new NotFoundException(NotFoundMessage);

        if (row.Situation == DfeInvoiceSituation.Cancelled) return Blocked(id, CancelledMessage);
        if (row.PurchaseInvoiceDocEntry is not null) return Blocked(id, AlreadyEnteredMessage);

        var document = await RefreshAsync(row, ct);
        if (row.Situation == DfeInvoiceSituation.Cancelled) return Blocked(id, CancelledMessage);

        if (string.IsNullOrWhiteSpace(row.IssuerTaxId)) return Blocked(id, NoIssuerTaxIdMessage);

        // Antes de tudo que procura nota: nenhuma é adotada sem ser de um parceiro do emitente.
        var cardCodes = await IssuerPartnersAsync(row.IssuerTaxId);
        if (cardCodes.Count == 0)
            return Blocked(id, string.Format(UnknownIssuerMessage, row.IssuerTaxId));

        // O mesmo parceiro que a tela de inclusão escolhe ao importar o XML. Antes de procurar nota: com produtor rural, a nota
        // viva do SAP é a contra-nota, que não se adota.
        var producer = await ruralProducers.StaysInSiagroAsync(
            new PurchaseInvoice { BranchCode = row.BranchCode, CardCode = cardCodes[0] });

        // Nota efetiva apontada pelo add-on. O DocEntry sozinho não basta (cada tabela do SAP tem a sua sequência): a
        // identidade é conferida. Nota cancelada não se adota.
        var posted = row is { SapDocEntry: not null, SapIsDraft: false };
        var identified = false;
        if (posted && await ReadSapAsync(() => reader.FindAdoptableAsync(row.SapDocEntry!.Value, ct)) is { } pointed
            && MatchesIdentity(row, pointed, cardCodes))
        {
            identified = true;
            if (pointed.IsLive)
                return producer ? Blocked(id, CounterNoteInSapMessage) : await AdoptAsync(id, pointed.DocEntry, pointed.DocNum, ct);
        }

        // Pela chave e pelo número: acha a nota lançada à mão, fora do add-on. Todos os parceiros do CNPJ: o mesmo
        // emitente pode ser cliente e fornecedor.
        var live = await LiveNotesAsync(cardCodes, row, ct);
        if (producer && live.Count > 0)
            return Blocked(id, CounterNoteInSapMessage);
        if (live.Count > 1)
            return Blocked(id, string.Format(DuplicateLiveNotesMessage,
                string.Join(", ", live.Select(n => n.DocNum).Order())));
        if (live.Count == 1)
            return await AdoptAsync(id, live[0].DocEntry, live[0].DocNum, ct);

        // O add-on diz que está lançada e a nota não apareceu: lançar de novo poderia duplicar.
        if (posted && !identified)
            return Blocked(id, PostedNoteNotFoundMessage);

        // Sem a releitura (add-on fora do ar) não dá para saber: quem recusa é a busca do XML.
        if (document?.XmlTypeId == SapAddonReceivedCodes.XmlTypeNfeSummary)
            return Blocked(id, SummaryOnlyMessage);

        var warning = row is { SapIsDraft: true, SapDocEntry: { } draft } ? string.Format(DraftWarning, draft) : null;
        var mode = producer ? ReceivedDfeEntryMode.Producer : ReceivedDfeEntryMode.Post;
        return new ReceivedDfeEntryPreviewDto(id, mode.ToString(), null, null, null, warning);
    }

    /// <summary>
    /// Relê o documento no add-on e grava na cópia, como a cópia incremental faz. Add-on fora do ar ou linha que sumiu:
    /// nulo, e a prévia segue com o que a cópia tem.
    /// </summary>
    private async Task<SapReceivedDocumentRow?> RefreshAsync(ReceivedDfe row, CancellationToken ct)
    {
        if (source is not { IsAvailable: true } || row.AddonDocumentId is not { } addonId) return null;

        SapReceivedDocumentRow? document;
        try
        {
            document = (await source.DocumentsByIdAsync([addonId], ct)).FirstOrDefault();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Falha ao reler o documento {Document} do add-on fiscal.", addonId);
            return null;
        }

        if (document is null) return null;

        SapReceivedDocumentSyncService.ApplyHeader(row, document, mirrorSap: true);
        await db.Context.SaveChangesAsync(ct);
        return document;
    }

    private async Task<ReceivedDfeEntryPreviewDto> AdoptAsync(int id, int docEntry, int docNum, CancellationToken ct)
    {
        // Ainda não há documento desta NF-e: qualquer documento com a nota é "outro".
        return await SapPurchaseInvoicePostService.AnotherDocumentRefusalAsync(db.Context, docEntry, docNum, Guid.Empty, ct)
            is { } refusal
            ? Blocked(id, refusal)
            : new ReceivedDfeEntryPreviewDto(id, nameof(ReceivedDfeEntryMode.Adopt), docEntry, docNum, null, null);
    }

    /// <summary>Parceiros do SAP com o CNPJ/CPF do emitente, na ordem em que a importação do XML os acha.</summary>
    internal async Task<IReadOnlyList<string>> IssuerPartnersAsync(string? taxId) =>
        await ReadSapAsync(() => Task.FromResult<IReadOnlyList<string>>(
            PurchaseInvoicesImportXmlService.CardCodesByTaxId(partners, taxId).ToList()));

    /// <summary>As notas vivas do SAP que são desta NF-e, por chave e por número, em todos os parceiros do emitente.</summary>
    internal async Task<List<SapPurchaseInvoiceRef>> LiveNotesAsync(IReadOnlyList<string> cardCodes, ReceivedDfe row,
        CancellationToken ct)
    {
        var notes = new List<SapPurchaseInvoiceRef>();
        foreach (var cardCode in cardCodes)
        {
            notes.AddRange(await ReadSapAsync(() => reader.AllLiveByAccessKeyAsync(cardCode, row.AccessKey, ct)));
            if (row.Number is { } number)
                notes.AddRange(await ReadSapAsync(() =>
                    reader.FindLiveBySupplierNoteAsync(cardCode, number, row.Series ?? "", ct)));
        }

        // A de mesmo número com outra chave é outra NF-e: não se adota nem conta como duplicidade.
        return notes.Where(n => MatchesIdentity(row, n.CardCode, n.AccessKey, n.Serial, n.SeriesStr, cardCodes))
            .DistinctBy(n => n.DocEntry).OrderBy(n => n.DocEntry).ToList();
    }

    /// <summary>Falha do banco do SAP é recusa: nunca decide às cegas.</summary>
    internal async Task<T> ReadSapAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao consultar o banco do SAP na entrada da NF-e recebida.");
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    /// <summary>
    /// A nota do SAP é a desta NF-e? Fornecedor entre os parceiros do emitente e a mesma chave de acesso; nota sem chave,
    /// o mesmo número e série. Não diz se a nota está viva: quem chama confere <see cref="SapAdoptableNote.IsLive"/>.
    /// </summary>
    public static bool MatchesIdentity(ReceivedDfe row, SapAdoptableNote note, IReadOnlyCollection<string> issuerCardCodes) =>
        MatchesIdentity(row, note.CardCode, note.AccessKey, note.Serial, note.SeriesStr, issuerCardCodes);

    private static bool MatchesIdentity(ReceivedDfe row, string? cardCode, string? accessKey, int? serial, string? series,
        IReadOnlyCollection<string> issuerCardCodes)
    {
        if (!issuerCardCodes.Any(c => string.Equals(c.Trim(), cardCode?.Trim(), StringComparison.OrdinalIgnoreCase)))
            return false;

        var key = string.Concat((accessKey ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
        if (key.Length > 0)
            return string.Equals(key, row.AccessKey, StringComparison.Ordinal);

        return row.Number is { } number && serial == number
               && SapPurchaseInvoiceReader.NormalizeSeries(series) == SapPurchaseInvoiceReader.NormalizeSeries(row.Series);
    }

    private static ReceivedDfeEntryPreviewDto Blocked(int id, string message) =>
        new(id, nameof(ReceivedDfeEntryMode.Blocked), null, null, message, null);
}
