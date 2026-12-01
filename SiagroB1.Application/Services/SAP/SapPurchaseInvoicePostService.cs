using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Confirmar o Documento de Entrada acompanhado em SAPB1 lança a nota do fornecedor no SAP (GAC-1226 fatia 3, spec §6.2):
/// esboço <c>oPurchaseInvoices</c> pela Service Layer, conferência do total, efetivação pelo núcleo da venda
/// (<see cref="SapDraftConversionCore"/>) e leitura de volta, por SQL, do que o SAP calculou (OPCH/PCH1/PCH4).
/// </summary>
/// <remarks>
/// <b>O SAP aceita número repetido do mesmo fornecedor</b> (conferido no SAP de teste): a procura em OPCH antes de criar e
/// de novo imediatamente antes de efetivar é a única proteção contra duas notas. Nota cancelada (<c>'Y'</c>) e linha de
/// estorno (<c>'C'</c>) nunca são duplicidade nem "a nota" do documento — inclusive a que o núcleo devolver como achada
/// (a busca pela referência/draftKey devolve a original cancelada quando ela é a única).
/// <para>
/// Todo esboço que esta classe apaga é procurado como nota (referência e draftKey) ANTES e DEPOIS do DELETE: o SAP apaga
/// até esboço já efetivado. Nota achada → nada é apagado (ou, se já foi, o pedido de efetivação fica Unknown com a nota) e
/// a recusa é "não confirmou": nunca apagar-e-recriar uma nota viva.
/// </para>
/// <para>
/// Esta classe NÃO toma a trava do documento dentro de <see cref="PostAsync"/>: quem a toma é o Confirmar, por
/// <see cref="LockAsync"/>, antes de ler o documento — a trava é de sessão e não é reentrante.
/// </para>
/// <para>
/// O resultado incerto (timeout na criação ou na efetivação) só deixa o pedido Unknown e recusa com
/// <see cref="UnconfirmedMessage"/>; a sonda que adota a nota de uma tentativa anterior entra na frente de
/// <see cref="PostAsync"/> numa tarefa seguinte.
/// </para>
/// </remarks>
public class SapPurchaseInvoicePostService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, SapServiceLayerOptions options, SapPurchaseInvoiceReader reader,
    IBusinessPartnerService partners, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapPurchaseInvoicePostService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null)
    : IPurchaseInvoiceErpDocument
{
    public const string BusyMessage = "Este documento está sendo lançado ou estornado no SAP. Aguarde e tente de novo.";
    public const string DuplicateMessage = "A nota {0}/{1} deste fornecedor já está lançada no SAP (nota de entrada {2}).";
    public const string TwoLiveNotesMessage =
        "Há mais de uma nota de entrada viva no SAP para a nota {0}/{1} deste fornecedor: o Siagro ficou com a {2}; confira e cancele no SAP a(s) outra(s): {3}.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou o lançamento da nota de entrada. Aguarde alguns minutos e confirme de novo: o Siagro confere no SAP antes de lançar outra vez.";
    public const string NoDraftMessage = "O esboço da nota de entrada não existe mais no SAP: confirme de novo.";
    public const string SaveFailedMessage =
        "A nota de entrada foi lançada no SAP, mas o Siagro não conseguiu gravar a confirmação. Confirme de novo para concluir: a nota existente é adotada, sem lançar outra.";
    public const string TaxReadFailedMessage =
        "A nota de entrada foi lançada no SAP, mas o imposto não pôde ser lido: use Atualizar situação.";

    /// <summary>A nota que o SAP devolveu para o esboço está cancelada: nunca é a nota do documento.</summary>
    public const string CancelledNoteMessage =
        "A nota de entrada {0} achada no SAP para este documento está cancelada: confira no SAP e confirme de novo.";

    private const SapRequestDocumentType RequestType = SapRequestDocumentType.PurchaseInvoice;

    /// <summary>O núcleo de efetivar e adotar da venda (<see cref="SapDraftConversionCore"/>), sem registro próprio no DI.</summary>
    private readonly SapDraftConversionCore _core = new(sap, log, clock, logger, draftKeyLookup);

    /// <summary>Pedido de efetivação, esboço e nota do <see cref="PostAsync"/> desta requisição, até a gravação do Siagro.</summary>
    private Posted? _posted;

    private sealed record Posted(Guid RequestKey, int DraftEntry, int DocEntry);

    public async Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(purchaseInvoiceKey);
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            throw new DefaultException(BusyMessage);
        }
    }

    public async Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) =>
        gate.IsSapB1 && PurchaseInvoiceSapTracking.IsTrackedKind(invoice)
                     && await gate.IsThirdPartyEntryActiveAsync(invoice.BranchCode);

    public async Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines)
    {
        // Antes de qualquer leitura: sem poder gravar no SAP, nada a conferir.
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(lines);
        var supplierTaxId = (await partners.GetByIdAsync(invoice.CardCode!))?.TaxId;
        var itemCodes = ordered.Where(l => !string.IsNullOrWhiteSpace(l.ItemCode)).Select(l => l.ItemCode!.Trim()).ToList();
        var uoms = await ReadSapAsync(() => reader.InventoryUomsAsync(itemCodes));

        SapPurchaseInvoicePostingRules.Ensure(invoice, ordered, supplierTaxId, uoms,
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        // As recusas de formato do esboço (número/série não numéricos, filial sem depósito) também antes de qualquer
        // efeito: o esboço é montado de prova, com uma referência que não vai a lugar nenhum.
        SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, await BranchAsync(invoice), SapDocumentRequestLog.NewReference(),
            null);

        await EnsureNoDuplicateAsync(invoice);
    }

    public async Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName)
    {
        _posted = null;
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // Leituras ANTES de criar: uma falha delas não deixa esboço para trás.
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(lines);
        var branch = await BranchAsync(invoice);
        var vehicleState = await VehicleStateAsync(invoice.TruckCode);
        var usages = ordered.Where(l => l.UsageCode is not null).Select(l => l.UsageCode!.Value).ToList();
        var freeOfCharge = await ReadSapAsync(() => reader.FreeOfChargeUsagesAsync(usages));

        var reference = SapDocumentRequestLog.NewReference();
        var draft = SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, branch, reference, vehicleState);
        var target = new SapDraftTarget(invoice.Key, invoice.CardCode, SapMarketingDocument.PurchaseInvoice, NoDraftMessage,
            UnconfirmedMessage);

        var draftEntry = await CreateDraftAsync(target, draft, ordered, freeOfCharge, reference, userName);

        // Imediatamente antes de efetivar (Review Focus 2): a mesma procura de duplicidade. Achou → esboço apagado, recusa.
        async Task RecheckDuplicateAsync()
        {
            var duplicates = await LiveNotesAsync(invoice);
            if (duplicates.Count == 0)
                return;

            logger.LogWarning("Nota {Number}/{Series} do fornecedor {CardCode} digitada no SAP antes da efetivação do esboço {DraftEntry}.",
                invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.CardCode, draftEntry);
            var deleteKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
            string? notDeleted;
            try
            {
                notDeleted = await DiscardDraftAsync(target, draftEntry, reference, userName);
            }
            catch
            {
                await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: UnconfirmedMessage);
                throw;
            }

            await _core.CloseQuietlyAsync(deleteKey, notDeleted is null ? SapRequestStatus.Succeeded : SapRequestStatus.Failed,
                draftEntry, error: notDeleted);
            throw new DefaultException(DuplicateText(invoice, duplicates));
        }

        Guid requestKey;
        SapDocumentResult found;
        try
        {
            (requestKey, found) = await _core.ConvertDraftAsync(target, draftEntry, reference, userName, RecheckDuplicateAsync);
        }
        catch (DefaultException)
        {
            await DiscardRefusedConversionAsync(invoice, target, draftEntry, reference, userName);
            throw;
        }

        await ReadBackAsync(invoice, ordered, requestKey, draftEntry, found);
        _posted = new Posted(requestKey, draftEntry, found.DocEntry);
    }

    public async Task PostSavedAsync(PurchaseInvoice invoice)
    {
        if (_posted is not { } posted)
            return;

        _posted = null;
        // Quietly: o documento já tem a nota e é ele quem bloqueia um novo lançamento; o pedido é só registro.
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Succeeded, posted.DraftEntry, posted.DocEntry);
    }

    public async Task PostNotSavedAsync(PurchaseInvoice invoice, Exception failure)
    {
        if (_posted is not { } posted)
            return;

        _posted = null;
        // A nota existe no SAP e o documento não a tem: Unknown (com a nota) faz a próxima tentativa adotá-la, nunca lançar.
        logger.LogError(failure, "Nota de entrada {DocEntry} lançada no SAP, mas o documento {Key} não foi gravado.",
            posted.DocEntry, invoice.Key);
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Unknown, posted.DraftEntry, posted.DocEntry,
            $"{SaveFailedMessage} ({failure.Message})");
    }

    // ---------- criação, duplicidade, exclusão ----------

    /// <summary>Cria o esboço e confere o total. Recusa do SAP: pedido Failed; sem resposta: Unknown ("não confirmou").</summary>
    private async Task<int> CreateDraftAsync(SapDraftTarget target, SapDraftRequest draft,
        IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlySet<int> freeOfCharge, string reference, string userName)
    {
        var createKey = await log.OpenAsync(target.DocumentKey, SapRequestOperation.CreateDraft, reference, userName, RequestType);

        SapDocumentResult created;
        try
        {
            created = await sap.CreateDraftAsync(draft);
        }
        catch (DefaultException e)
        {
            // Recusa do SAP: nada foi criado lá; a mensagem fica no pedido para a faixa do documento.
            await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Failed, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            // Timeout/queda: o esboço pode ter sido criado. Unknown, nunca Failed.
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço da nota de entrada {Reference}.", reference);
            await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Unknown, error: $"{UnconfirmedMessage} ({e.Message})");
            throw new DefaultException(UnconfirmedMessage);
        }

        // Utilização sem cobrança (remessa): DocTotal 0 com LineTotal cheio (sondagem §4.1).
        var mismatch = SapPurchaseInvoiceTotalCheck.Evaluate(created, ordered, freeOfCharge);
        if (mismatch is not null)
        {
            string? notDeleted;
            try
            {
                notDeleted = await DiscardDraftAsync(target, created.DocEntry, reference, userName);
            }
            catch
            {
                // O esboço existiu: a linha do pedido o registra (a efetivação achada fica no pedido de efetivação).
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Succeeded, created.DocEntry, error: mismatch);
                throw;
            }

            if (notDeleted is null)
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Failed, created.DocEntry, error: mismatch);
            else
                // Esboço existe e o documento não: Succeeded com o esboço o deixa para a limpeza de órfãos.
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Succeeded, created.DocEntry,
                    error: $"{mismatch} O esboço não foi apagado no SAP: {notDeleted}");
            throw new DefaultException(mismatch);
        }

        // Estrito (como na venda): é por esta linha que se acha a referência do esboço.
        await log.CloseAsync(createKey, SapRequestStatus.Succeeded, draftEntry: created.DocEntry);
        return created.DocEntry;
    }

    /// <summary>
    /// Apaga um esboço deste documento sem nunca apagar uma nota viva: procura a nota do esboço (referência e draftKey)
    /// antes e depois do DELETE. Devolve nulo se apagou, ou o motivo de não ter apagado (recusa/falha do SAP, ou a
    /// procura de antes falhou — o esboço fica para a limpeza de órfãos). Nota achada (antes ou depois), ou procura de
    /// depois falhada: registra um pedido de efetivação Unknown com o esboço (e a nota) e recusa com
    /// <see cref="UnconfirmedMessage"/>.
    /// </summary>
    private async Task<string?> DiscardDraftAsync(SapDraftTarget target, int draftEntry, string reference, string userName)
    {
        var (readBefore, before) = await NoteOfDraftAsync(target, draftEntry, reference);
        if (!readBefore)
            return "não foi possível conferir no SAP se o esboço já virou nota; nada apagado.";
        if (before is not null)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, before, "antes da exclusão");

        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} da nota de entrada do documento {Key} não foi apagado no SAP.", draftEntry,
                target.DocumentKey);
            return e.Message;
        }

        var (readAfter, after) = await NoteOfDraftAsync(target, draftEntry, reference);
        if (!readAfter)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, null, "depois da exclusão");
        if (after is not null)
            await RecordConvertedDraftAsync(target, draftEntry, reference, userName, after, "depois da exclusão");

        logger.LogWarning("Esboço {DraftEntry} da nota de entrada do documento {Key} apagado no SAP.", draftEntry,
            target.DocumentKey);
        return null;
    }

    /// <summary>A nota do esboço pela referência e pelo draftKey; falha da procura → (false, null).</summary>
    private async Task<(bool Read, SapDocumentResult? Note)> NoteOfDraftAsync(SapDraftTarget target, int draftEntry,
        string reference)
    {
        try
        {
            return (true, await _core.FindByReferenceAsync(target, reference) ?? await _core.FindByDraftKeyAsync(target, draftEntry));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar a nota do esboço {DraftEntry} ({Reference}) no SAP.", draftEntry, reference);
            return (false, null);
        }
    }

    /// <summary>
    /// O esboço virou (ou pode ter virado) nota sem o Siagro saber: um pedido de efetivação Unknown com o esboço e a nota é
    /// o que faz a próxima tentativa, a sincronização e a limpeza procurarem a nota antes de lançar de novo. Recusa.
    /// </summary>
    private async Task RecordConvertedDraftAsync(SapDraftTarget target, int draftEntry, string reference, string userName,
        SapDocumentResult? note, string when)
    {
        logger.LogError("Esboço {DraftEntry} do documento {Key}: nota {DocEntry} achada (ou procura falhou) {When}.",
            draftEntry, target.DocumentKey, note?.DocEntry, when);
        try
        {
            var key = await log.OpenAsync(target.DocumentKey, SapRequestOperation.ConvertDraft, reference, userName, RequestType);
            await _core.CloseQuietlyAsync(key, SapRequestStatus.Unknown, draftEntry, note?.DocEntry,
                note is null
                    ? $"{UnconfirmedMessage} (não foi possível conferir se o esboço {draftEntry} virou nota {when})"
                    : $"{UnconfirmedMessage} (o esboço {draftEntry} já tinha virado a nota {note.DocEntry} no SAP, {when})");
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível registrar a nota do esboço {DraftEntry} do documento {Key}.", draftEntry,
                target.DocumentKey);
        }

        throw new DefaultException(UnconfirmedMessage);
    }

    /// <summary>
    /// Recusa DEFINITIVA da efetivação (o núcleo fechou o pedido desta referência como Failed): o esboço é apagado,
    /// melhor esforço. Qualquer outra recusa do núcleo (incerto, esboço fechado fora, sem esboço, duplicidade já tratada)
    /// não apaga nada.
    /// </summary>
    private async Task DiscardRefusedConversionAsync(PurchaseInvoice invoice, SapDraftTarget target, int draftEntry,
        string reference, string userName)
    {
        SapDocumentRequest? conversion;
        try
        {
            conversion = await log.LastAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler o pedido de efetivação do documento {Key}; esboço {DraftEntry} mantido.",
                invoice.Key, draftEntry);
            return;
        }

        if (conversion is not { Status: SapRequestStatus.Failed } || conversion.Reference != reference)
            return;

        var notDeleted = await DiscardDraftAsync(target, draftEntry, reference, userName);
        if (notDeleted is not null)
            logger.LogError("Efetivação recusada pelo SAP e o esboço {DraftEntry} do documento {Key} não foi apagado: {Reason}",
                draftEntry, invoice.Key, notDeleted);
    }

    private async Task EnsureNoDuplicateAsync(PurchaseInvoice invoice)
    {
        var duplicates = await LiveNotesAsync(invoice);
        if (duplicates.Count > 0)
            throw new DefaultException(DuplicateText(invoice, duplicates));
    }

    /// <summary>Notas vivas em OPCH do mesmo fornecedor, número, série e modelo (canceladas e estornos ignorados).</summary>
    private Task<IReadOnlyList<SapPurchaseInvoiceRef>> LiveNotesAsync(PurchaseInvoice invoice)
    {
        // Número numérico garantido pelas regras e pelo esboço de prova de EnsureCanPostAsync.
        var number = int.Parse(invoice.TaxDocumentNumber!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
        return ReadSapAsync(() => reader.FindLiveBySupplierNoteAsync(invoice.CardCode!, number, invoice.TaxDocumentSeries!.Trim()));
    }

    private static string DuplicateText(PurchaseInvoice invoice, IReadOnlyList<SapPurchaseInvoiceRef> notes) =>
        string.Format(DuplicateMessage, invoice.TaxDocumentNumber!.Trim(), invoice.TaxDocumentSeries!.Trim(),
            string.Join(", ", notes.Select(n => n.DocNum)));

    // ---------- leitura de volta ----------

    /// <summary>
    /// Grava no documento a nota e o imposto que o SAP calculou (PCH1/PCH4). A nota existe: falha da leitura ou linha que
    /// não casa não impedem a confirmação — ficam como aviso. Nota cancelada nunca é a nota do documento: recusa.
    /// </summary>
    private async Task ReadBackAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered, Guid requestKey,
        int draftEntry, SapDocumentResult found)
    {
        SapPurchaseInvoiceRef? note = null;
        IReadOnlyList<SapPurchaseLineTaxes>? taxes = null;
        try
        {
            note = await reader.FindByDocEntryAsync(found.DocEntry);
            taxes = await reader.ReadLineTaxesAsync(found.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Nota de entrada {DocEntry} lançada, mas a leitura do imposto no SAP falhou.", found.DocEntry);
        }

        if (note is { IsLive: false })
        {
            var message = string.Format(CancelledNoteMessage, note.DocNum);
            logger.LogError("Nota de entrada {DocEntry} achada para o esboço {DraftEntry} está cancelada ({Canceled}).",
                found.DocEntry, draftEntry, note.Canceled);
            // Failed: a nota cancelada nunca é adotada por uma tentativa seguinte.
            await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, found.DocEntry, message);
            throw new DefaultException(message);
        }

        invoice.SapDraftEntry = draftEntry;
        invoice.SapDocEntry = found.DocEntry;
        invoice.SapDocNum = note?.DocNum ?? found.DocNum;

        var now = clock.GetLocalNow().DateTime;
        PurchaseInvoiceSapTracking.ClearPending(invoice);
        if (note is null || taxes is null || !TryApplyTaxes(ordered, taxes))
        {
            logger.LogWarning("Imposto da nota de entrada {DocEntry} não gravado no documento {Key}.", found.DocEntry, invoice.Key);
            PurchaseInvoiceSapTracking.SetPending(invoice, TaxReadFailedMessage, now);
        }

        await WarnOtherLiveNotesAsync(invoice, found.DocEntry, invoice.SapDocNum, now);
    }

    /// <summary>Linha do SAP casada pela posição (LineNum = posição em <c>Ordered</c>) conferindo o item; tudo ou nada.</summary>
    private static bool TryApplyTaxes(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        var byLine = taxes.ToDictionary(t => t.LineNum);
        var matched = new List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!byLine.TryGetValue(i, out var sapLine)
                || !string.Equals(sapLine.ItemCode?.Trim(), ordered[i].ItemCode?.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            matched.Add((ordered[i], sapLine));
        }

        if (taxes.Count != ordered.Count)
            return false;

        foreach (var (line, sapLine) in matched)
        {
            line.Cfop = sapLine.Cfop;
            line.SapTaxCode = sapLine.TaxCode;
            line.CstIcms = sapLine.CstIcms;
            line.CstPis = sapLine.CstPis;
            line.CstCofins = sapLine.CstCofins;
            (line.IcmsBase, line.IcmsRate, line.IcmsValue) = (sapLine.Icms.Base, sapLine.Icms.Rate, sapLine.Icms.Value);
            (line.PisBase, line.PisRate, line.PisValue) = (sapLine.Pis.Base, sapLine.Pis.Rate, sapLine.Pis.Value);
            (line.CofinsBase, line.CofinsRate, line.CofinsValue) = (sapLine.Cofins.Base, sapLine.Cofins.Rate, sapLine.Cofins.Value);
        }

        return true;
    }

    /// <summary>
    /// Depois da leitura: outra nota viva do mesmo fornecedor/número/série além da nossa (lançada à mão tarde demais para
    /// a reconferência). A nossa existe: confirma, com o aviso dizendo as duas. Falha da leitura só vai para o log.
    /// </summary>
    private async Task WarnOtherLiveNotesAsync(PurchaseInvoice invoice, int docEntry, int? docNum, DateTime now)
    {
        IReadOnlyList<SapPurchaseInvoiceRef> live;
        try
        {
            live = await LiveNotesAsync(invoice);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Nota de entrada {DocEntry} lançada sem conferir outras notas vivas da mesma nota.", docEntry);
            return;
        }

        var others = live.Where(n => n.DocEntry != docEntry).ToList();
        if (others.Count == 0)
            return;

        var reason = string.Format(TwoLiveNotesMessage, invoice.TaxDocumentNumber!.Trim(), invoice.TaxDocumentSeries!.Trim(),
            docNum, string.Join(", ", others.Select(n => n.DocNum)));
        logger.LogError("Documento {Key}: {Reason}", invoice.Key, reason);
        PurchaseInvoiceSapTracking.SetPending(invoice, reason, now);
    }

    // ---------- leituras ----------

    /// <summary>Leitura do banco do SAP: falha de conexão/tempo vira a recusa de negócio, sem nada lançado.</summary>
    private async Task<T> ReadSapAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao ler o banco do SAP para a nota de entrada.");
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }

    private Task<Branch> BranchAsync(PurchaseInvoice invoice) =>
        db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == invoice.BranchCode);

    /// <summary>UF do veículo do documento (o mesmo campo que a venda envia).</summary>
    private async Task<string?> VehicleStateAsync(string? truckCode)
    {
        if (string.IsNullOrWhiteSpace(truckCode))
            return null;

        var truck = await db.Context.Trucks.AsNoTracking().Include(t => t.State).FirstOrDefaultAsync(t => t.Code == truckCode);
        return truck?.State?.Abbreviation;
    }
}
