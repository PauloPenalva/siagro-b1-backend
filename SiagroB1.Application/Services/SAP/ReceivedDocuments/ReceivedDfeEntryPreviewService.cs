using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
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
    public const string SummaryOnlyMessage = "O add-on fiscal ainda não tem o XML completo desta NF-e (só o resumo).";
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

        // Nota efetiva apontada pelo add-on. Cancelada ou inexistente em OPCH não se adota: segue como não lançada.
        if (row.SapDocEntry is { } posted && !row.SapIsDraft
            && await ReadSapAsync(() => reader.FindAdoptableAsync(posted, ct)) is { IsLive: true } note)
            return await AdoptAsync(id, note.DocEntry, note.DocNum, ct);

        var cardCodes = await IssuerPartnersAsync(row.IssuerTaxId);
        if (cardCodes.Count == 0)
            return Blocked(id, string.Format(UnknownIssuerMessage, row.IssuerTaxId));

        // A nota lançada à mão, fora do add-on. Todos os parceiros do CNPJ: o mesmo emitente pode ser cliente e fornecedor.
        var live = await LiveNotesAsync(cardCodes, row, ct);
        if (live.Count > 1)
            return Blocked(id, string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, row.Number, row.Series,
                live[0].DocNum, string.Join(", ", live.Skip(1).Select(n => n.DocNum))));
        if (live.Count == 1)
            return await AdoptAsync(id, live[0].DocEntry, live[0].DocNum, ct);

        // O mesmo parceiro que a tela de inclusão escolhe ao importar o XML.
        var producer = await ruralProducers.StaysInSiagroAsync(
            new PurchaseInvoice { BranchCode = row.BranchCode, CardCode = cardCodes[0] });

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
        var linked = await SapPurchaseInvoicePostService.LinkedToAnotherDocumentQuery(db.Context, docEntry, Guid.Empty)
            .Select(p => new { p.InvoiceNumber }).FirstOrDefaultAsync(ct);
        if (linked is null)
            return new ReceivedDfeEntryPreviewDto(id, nameof(ReceivedDfeEntryMode.Adopt), docEntry, docNum, null, null);

        return Blocked(id, string.Format(CultureInfo.InvariantCulture,
            SapPurchaseInvoicePostService.NoteOfAnotherDocumentMessage, docNum,
            string.IsNullOrWhiteSpace(linked.InvoiceNumber) ? "sem número" : linked.InvoiceNumber.Trim()));
    }

    /// <summary>Parceiros do SAP com o CNPJ/CPF do emitente, na ordem em que a importação do XML os acha.</summary>
    private async Task<IReadOnlyList<string>> IssuerPartnersAsync(string? taxId) =>
        await ReadSapAsync(() => Task.FromResult<IReadOnlyList<string>>(
            PurchaseInvoicesImportXmlService.CardCodesByTaxId(partners, taxId).ToList()));

    private async Task<List<SapPurchaseInvoiceRef>> LiveNotesAsync(IReadOnlyList<string> cardCodes, ReceivedDfe row,
        CancellationToken ct)
    {
        var notes = new List<SapPurchaseInvoiceRef>();
        if (row.Number is not { } number) return notes;

        foreach (var cardCode in cardCodes)
            notes.AddRange(await ReadSapAsync(() => reader.FindLiveBySupplierNoteAsync(cardCode, number, row.Series ?? "", ct)));

        return notes.OrderBy(n => n.DocEntry).ToList();
    }

    /// <summary>Falha do banco do SAP é recusa: nunca decide às cegas.</summary>
    private async Task<T> ReadSapAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao consultar o banco do SAP na prévia da entrada.");
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    private static ReceivedDfeEntryPreviewDto Blocked(int id, string message) =>
        new(id, nameof(ReceivedDfeEntryMode.Blocked), null, null, message, null);
}
