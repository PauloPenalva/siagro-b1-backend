using System.Globalization;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Adoção (GAC-1226 A2): o fiscal já lançou no SAP a nota de entrada da NF-e recebida; o Siagro cria o documento dele
/// espelhando a nota, já Confirmado, sem gravar nada no SAP. Só registrada em SAPB1.
/// </summary>
public class ReceivedDfeAdoptService(IUnitOfWork db, ReceivedDfeEntryPreviewService preview, SapPurchaseInvoiceReader reader,
    ReceivedDfeXmlService xmlService, PurchaseInvoicesCreateService create, PurchaseInvoicesConfirmService confirm,
    PurchaseInvoicesDeleteService delete, PurchaseFutureDeliveryRules futureDelivery, NfeNumberReservationService locks,
    TimeProvider clock,
    ILogger<ReceivedDfeAdoptService> logger)
{
    public const string CancelledNoteMessage = "A nota {0} do SAP está cancelada.";
    public const string OtherSupplierMessage = "A nota {0} do SAP é de outro fornecedor ({1}).";
    public const string OtherBranchMessage = "A nota {0} do SAP é de outra filial.";
    public const string TotalMismatchMessage =
        "A nota {0} do SAP não confere com a NF-e: total no SAP R$ {1:N2}, total da NF-e R$ {2:N2}.";
    public const string NoItemLinesMessage = "A nota {0} do SAP não tem linhas com produto.";
    /// <summary>A prévia respondeu lançar ou produtor rural: a nota deixou de existir entre a prévia da tela e a adoção.</summary>
    public const string NothingToAdoptMessage = "Nenhuma nota de entrada ativa no SAP para adotar nesta NF-e.";
    public const string OtherXmlMessage = "O XML guardado no add-on fiscal é de outra NF-e.";

    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.UnitOfMeasureCode"/>.</summary>
    private const int UnitMaxLength = 4;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Cabeçalho da NF-e: do XML ou, só com o resumo no add-on, da linha da caixa.</summary>
    private sealed record Header(string? Number, string? Series, DateTime? IssueDate, string? IssuerName, decimal Total,
        byte[]? Xml, string? FileName);

    /// <returns>A chave do documento de entrada criado.</returns>
    public async Task<Guid> ExecuteAsync(int receivedDfeId, string userName, CancellationToken ct = default)
    {
        // Duas adoções da mesma linha teriam documentos (e travas nfe:{Key}) diferentes: a da linha da caixa é que as separa,
        // e "já tem entrada" é conferido debaixo dela. A do documento, que ainda não existe, é a que a confirmação espera.
        var documentKey = Guid.NewGuid();
        await using var held = await FiscalCoverageManualGuard.LockAsync(locks, RowLockKey(receivedDfeId), documentKey);

        var decision = await preview.ExecuteAsync(receivedDfeId, ct);
        if (decision is not { Mode: nameof(ReceivedDfeEntryMode.Adopt), SapDocEntry: { } docEntry })
            throw new DefaultException(decision.Message ?? NothingToAdoptMessage);

        var row = await db.Context.ReceivedDfes.FirstAsync(x => x.Id == receivedDfeId, ct);
        var cardCodes = await preview.IssuerPartnersAsync(row.IssuerTaxId);
        var note = await preview.ReadSapAsync(() => reader.FindAdoptableAsync(docEntry, ct))
                   ?? throw new DefaultException(ReceivedDfeEntryPreviewService.PostedNoteNotFoundMessage);
        EnsureIsTheNote(row, note, cardCodes);

        // Todas as leituras antes de criar: uma falha delas não deixa documento para trás.
        var sapLines = await preview.ReadSapAsync(() => reader.ReadAdoptableLinesAsync(docEntry, ct));
        var lines = sapLines.Where(l => SapPurchaseInvoiceReadBack.HasDocumentLine(l.ItemCode)).ToList();
        var header = await ReadHeaderAsync(row, ct);
        await EnsureTotalAsync(note, sapLines, header.Total, ct);
        if (lines.Count == 0)
            throw new DefaultException(string.Format(NoItemLinesMessage, note.DocNum));

        var uoms = await preview.ReadSapAsync(() =>
            reader.InventoryUomsAsync(lines.Select(l => l.ItemCode!.Trim()).ToList(), ct));
        var taxes = SapPurchaseInvoiceReadBack.DocumentLines(
            await preview.ReadSapAsync(() => reader.ReadLineTaxesAsync(docEntry, ct)));
        var otherNotes = (await preview.LiveNotesAsync(cardCodes, row, ct)).Where(n => n.DocEntry != docEntry).ToList();

        var invoice = Build(documentKey, row, note, header, lines, uoms);
        await futureDelivery.ApplySapRoleAsync(invoice, note.IsReserve, lines.Select(l => l.Cfop));
        await using var motherLock = await SetMotherAsync(invoice, docEntry, ct);
        try
        {
            await create.ExecuteAsync(invoice, userName);
            // Depois de criar: a criação descarta o que é do SAP.
            ApplySapReadBack(invoice, note, taxes, otherNotes);
            await db.SaveChangesAsync();
            await confirm.ConfirmAdoptedAsync(documentKey, note.DocEntry, note.DocNum, userName);
        }
        catch
        {
            await DiscardAsync(documentKey, userName);
            throw;
        }

        await RefreshCoverageAsync(invoice);
        return documentKey;
    }

    /// <summary>
    /// A NF mãe da remessa (GAC-1226 parte B): a primeira referência da nota (PCH21) que leva a uma NF mãe válida no Siagro. Sem
    /// nenhuma, a remessa é adotada assim mesmo, com o aviso: a nota já está no SAP.
    /// </summary>
    /// <returns>A trava da mãe, até o fim da adoção: um cancelamento dela no mesmo instante não veria esta remessa.</returns>
    private async Task<IAsyncDisposable?> SetMotherAsync(PurchaseInvoice invoice, int docEntry, CancellationToken ct)
    {
        if (invoice.FutureDeliveryRole != PurchaseFutureDeliveryRole.Remittance)
            return null;

        var references = await preview.ReadSapAsync(() => reader.ReadNoteReferencesAsync(docEntry, ct));
        foreach (var candidate in await futureDelivery.MotherCandidatesAsync(invoice, references))
        {
            var held = await FiscalCoverageManualGuard.LockAsync(locks, candidate);
            var valid = false;
            try
            {
                // A conferência pode ler o CNPJ dos parceiros no SAP: a falha dela recusa, não vale por "mãe inválida".
                valid = await preview.ReadSapAsync(() => futureDelivery.TrySetMotherAsync(invoice, candidate));
            }
            finally
            {
                if (!valid)
                    await held.DisposeAsync();
            }

            if (valid)
                return held;
        }

        return null;
    }

    /// <summary>
    /// Chave da trava da linha da caixa. O formato fixo (só o Id muda) nunca coincide com a chave aleatória de um documento.
    /// </summary>
    internal static Guid RowLockKey(int receivedDfeId) => new(receivedDfeId, 0x4446, 0x4531, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>A nota é relida depois da prévia: ela pode ter mudado, e a recusa diz o que não confere.</summary>
    private static void EnsureIsTheNote(ReceivedDfe row, SapAdoptableNote note, IReadOnlyList<string> cardCodes)
    {
        if (!note.IsLive)
            throw new DefaultException(string.Format(CancelledNoteMessage, note.DocNum));

        if (!cardCodes.Any(c => string.Equals(c.Trim(), note.CardCode?.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new DefaultException(string.Format(OtherSupplierMessage, note.DocNum, note.CardCode?.Trim()));

        if (!ReceivedDfeEntryPreviewService.MatchesIdentity(row, note, cardCodes))
            throw new DefaultException(ReceivedDfeEntryPreviewService.PostedNoteNotFoundMessage);

        // O código da filial é o BPLId do SAP, como no lançamento (SapPurchaseInvoiceDraftBuilder). Sem BPLId: empresa sem
        // multifilial.
        if (note.BranchId is { } branchId
            && !(int.TryParse(row.BranchCode.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                 && code == branchId))
            throw new DefaultException(string.Format(OtherBranchMessage, note.DocNum));
    }

    private async Task<Header> ReadHeaderAsync(ReceivedDfe row, CancellationToken ct)
    {
        byte[] content;
        string fileName;
        try
        {
            (content, fileName) = await xmlService.GetAsync(row.Id, ct);
        }
        catch (ReceivedDfeSummaryOnlyException)
        {
            return new Header(row.Number?.ToString(CultureInfo.InvariantCulture), row.Series, row.IssueDate?.DateTime,
                row.IssuerName, row.TotalValue ?? 0m, null, null);
        }

        var nfe = SupplierNfeXmlReader.Read(content);
        if (!string.Equals(nfe.AccessKey, row.AccessKey, StringComparison.Ordinal))
            throw new DefaultException(OtherXmlMessage);

        var ns = nfe.InfNfe.Name.Namespace;
        string? Text(params string[] path) =>
            path.Aggregate((XElement?)nfe.InfNfe, (e, name) => e?.Element(ns + name))?.Value.Trim();

        // A data é a do emitente, sem converter para o fuso do servidor.
        DateTime? issued = DateTimeOffset.TryParse(Text("ide", "dhEmi") ?? Text("ide", "dEmi"), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date.DateTime
            : row.IssueDate?.DateTime;
        var total = decimal.TryParse(Text("total", "ICMSTot", "vNF"), NumberStyles.Number, CultureInfo.InvariantCulture,
            out var value)
            ? value
            : row.TotalValue ?? 0m;

        return new Header(Text("ide", "nNF") ?? row.Number?.ToString(CultureInfo.InvariantCulture),
            Text("ide", "serie") ?? row.Series, issued, Text("emit", "xNome") ?? row.IssuerName, total, content, fileName);
    }

    /// <summary>
    /// Total da nota × vNF, na regra do lançamento (<see cref="SapPurchaseInvoiceTotalCheck"/>): o <c>DocTotal</c> do SAP vem
    /// líquido da retenção e sem as linhas de utilização sem cobrança (remessa); as duas voltam antes de comparar.
    /// </summary>
    private async Task EnsureTotalAsync(SapAdoptableNote note, IReadOnlyList<SapAdoptableLine> lines, decimal nfeTotal,
        CancellationToken ct)
    {
        var usages = lines.Where(l => l.Usage is not null).Select(l => l.Usage!.Value).Distinct().ToList();
        var freeOfCharge = await preview.ReadSapAsync(() => reader.FreeOfChargeUsagesAsync(usages, ct));

        var sapTotal = (note.DocTotal ?? 0m) + (note.WithheldTotal ?? 0m)
                       + lines.Where(l => l.Usage is { } usage && freeOfCharge.Contains(usage)).Sum(l => l.LineTotal);
        if (Math.Abs(sapTotal - nfeTotal) > SapAmountTolerance.Of(lines.Select(l => l.Quantity)))
            throw new DefaultException(string.Format(PtBr, TotalMismatchMessage, note.DocNum, sapTotal, nfeTotal));
    }

    private static PurchaseInvoice Build(Guid key, ReceivedDfe row, SapAdoptableNote note, Header header,
        IReadOnlyList<SapAdoptableLine> lines, IReadOnlyDictionary<string, string?> uoms)
    {
        var invoice = new PurchaseInvoice
        {
            Key = key, IssuerType = DocumentIssuerType.ThirdParty, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, BranchCode = row.BranchCode,
            // O parceiro da nota do SAP: o mesmo CNPJ pode ter mais de um.
            CardCode = note.CardCode!.Trim(), CardName = header.IssuerName,
            ChaveNFe = row.AccessKey, TaxDocumentNumber = header.Number, TaxDocumentSeries = header.Series,
            // A entrada é a data em que o fiscal lançou, não o dia da adoção: decide o mês do estoque fiscal.
            IssueDate = header.IssueDate, PostingDate = note.DocDate ?? header.IssueDate,
            TotalDocumentValue = header.Total, XmlData = header.Xml, XmlFileName = header.FileName,
        };

        // Chaves crescentes na ordem do SAP: a leitura do imposto casa as linhas por produto e chave
        // (SapPurchaseInvoiceDraftBuilder.Ordered), e com chaves aleatórias trocaria duas linhas do mesmo produto.
        var keys = lines.Select(_ => Guid.NewGuid()).Order().ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var itemCode = line.ItemCode!.Trim();
            invoice.AddItem(new PurchaseInvoiceItem
            {
                Key = keys[i], ItemCode = itemCode, ItemName = line.ItemName, Quantity = line.Quantity,
                UnitPrice = line.Price, UnitOfMeasureCode = Unit(line.Unit) ?? Unit(uoms.GetValueOrDefault(itemCode)),
                UsageCode = line.Usage,
            });
        }

        return invoice;
    }

    /// <summary>A unidade, se cabe na coluna; nula, a criação recusa pedindo a unidade da linha.</summary>
    private static string? Unit(string? unit) => unit?.Trim() is { Length: > 0 and <= UnitMaxLength } fits ? fits : null;

    /// <summary>O que o lançamento lê de volta da nota: o imposto de cada linha e os avisos.</summary>
    private void ApplySapReadBack(PurchaseInvoice invoice, SapAdoptableNote note, IReadOnlyList<SapPurchaseLineTaxes> taxes,
        IReadOnlyList<SapPurchaseInvoiceRef> otherNotes)
    {
        var now = clock.GetLocalNow().DateTime;
        if (!SapPurchaseInvoiceReadBack.TryApplyTaxes(SapPurchaseInvoiceDraftBuilder.Ordered(invoice.Items), taxes))
        {
            logger.LogWarning("Imposto da nota de entrada {DocEntry} não gravado no documento adotado {Key}.", note.DocEntry,
                invoice.Key);
            PurchaseInvoiceSapTracking.SetPending(invoice, SapPurchaseInvoicePostService.TaxReadFailedMessage, now);
        }

        if (otherNotes.Count > 0)
            PurchaseInvoiceSapTracking.SetPending(invoice,
                SapPurchaseInvoicePostService.TwoLiveNotesText(invoice, note.DocNum, otherNotes), now);

        PurchaseFutureDeliveryRules.WarnIfMotherMissing(invoice, now);
    }

    /// <summary>
    /// A adoção falhou: apaga o documento Pendente que ela criou (o vínculo da caixa sai junto). Nunca lança: a falha que o
    /// usuário precisa ver é a original.
    /// </summary>
    private async Task DiscardAsync(Guid key, string userName)
    {
        try
        {
            // O contexto guarda o que não foi gravado: a exclusão tem de partir do banco.
            db.Context.ChangeTracker.Clear();
            if (await db.Context.PurchaseInvoices.AsNoTracking().AnyAsync(x => x.Key == key))
                await delete.ExecuteUnderLockAsync(key, userName);
        }
        catch (Exception e)
        {
            logger.LogError(e, "O documento de entrada {Key} de uma adoção que falhou não pôde ser apagado.", key);
        }
    }

    /// <summary>O documento já está confirmado: uma falha aqui fica para a próxima rodada da cópia, que recalcula.</summary>
    private Task RefreshCoverageAsync(PurchaseInvoice invoice) =>
        ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, invoice, logger);
}
