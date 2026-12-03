using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Infra.Sap;
using PreviousAttempt = SiagroB1.Application.Services.SAP.SapPurchaseInvoicePostService.PreviousAttempt;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Emitir NF-e" da contra-nota do produtor em SAPB1 (GAC-1226 fatia 4, spec §6.3): sob a trava <c>nfe:{Key}</c>, cria o
/// esboço <c>oPurchaseInvoices</c> (<see cref="SapCounterNoteDraftBuilder"/>, sequência da filial, retenção por linha),
/// confere o total líquido da retenção (<see cref="SapCounterNoteTotalCheck"/>), efetiva e lê de volta número, série,
/// imposto (PCH1/PCH4) e retenção (PCH5). O add-on fiscal do SAP transmite a NF-e; o documento continua Pendente com a
/// NF-e em processamento até a rodada (ou o "Atualizar situação") ver a autorização e confirmar.
/// </summary>
/// <remarks>
/// O ciclo no SAP (sonda da tentativa anterior, criação, exclusão guardada, efetivação, memória até a gravação) é o mesmo
/// do Terceiro (<see cref="SapPurchaseInvoiceDocumentCycle"/>), com os textos da contra-nota ("emita de novo"). Nunca duas
/// contra-notas para um documento: nota viva de uma tentativa anterior que confere é adotada; esboço que sobrou é trocado;
/// pedido incerto recente espera o tempo mínimo da venda. Sem reconferência de duplicidade antes de efetivar: a contra-nota
/// é numerada pelo SAP, não há número digitado que repetir.
/// </remarks>
public class SapCounterNoteIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapPurchaseInvoiceReader reader, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapCounterNoteIssueService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapCounterNoteStatusApplier? statusApplier = null) : IPurchaseInvoiceNfeIssuer
{
    public const string OnlyCounterNoteMessage = "Em SAPB1 só a contra-nota do produtor é emitida pelo Siagro.";
    public const string NotPendingMessage = "Somente documento pendente pode ser emitido.";
    public const string AlreadyInSapMessage = "A contra-nota deste documento já existe no SAP (nota de entrada {0}).";

    /// <summary>NF-e com situação e sem nota no SAP gravada: não há número de nota a citar.</summary>
    public const string NfeAlreadyStartedMessage =
        "A NF-e da contra-nota deste documento já foi enviada: use Atualizar situação.";

    /// <summary>A nota viva da tentativa anterior já é a nota de outro documento do Siagro: nunca adotada. {DocNum, número interno}.</summary>
    public const string NoteOfAnotherDocumentMessage =
        "A nota de entrada {0} do SAP já está vinculada ao documento {1} do Siagro: confira no SAP antes de emitir a contra-nota deste.";
    /// <summary>
    /// Nota viva no SAP com a chave da NF-e do produtor que não é deste documento (digitada por fora do Siagro, por
    /// exemplo): {0} = DocNum. Também recusa o "Gerar contra-nota" em SAPB1.
    /// </summary>
    public const string LiveNoteWithProducerKeyMessage =
        "Já existe nota de entrada viva no SAP com a chave desta NF-e do produtor (nota de entrada {0}): a contra-nota duplicaria a entrada.";

    public const string ProducerNotReadyMessage =
        "A nota do produtor precisa estar confirmada, com a chave de 44 dígitos e fora do SAP para emitir a contra-nota.";

    /// <summary>Sem o número do produtor o <c>Comments</c> do esboço sairia "REF. A NF  DO DIA".</summary>
    public const string ProducerNumberMissingMessage =
        "A nota do produtor está sem número: informe o número da nota do produtor para emitir a contra-nota.";

    public const string UnknownWithholdingMessage = "Os códigos de retenção {0} não existem ou estão inativos no SAP.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou a criação da contra-nota. Aguarde alguns minutos e emita de novo: o Siagro confere no SAP antes de criar outra.";
    public const string CreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da contra-nota. Aguarde alguns minutos e emita de novo.";
    public const string NoDraftMessage = "O esboço da contra-nota não existe mais no SAP: emita de novo.";
    public const string SaveFailedMessage =
        "A contra-nota foi criada no SAP, mas o Siagro não conseguiu gravá-la no documento. Emita de novo para concluir: a nota existente é adotada, sem criar outra.";

    /// <summary>A nota viva de uma tentativa anterior não confere com o documento: {DocNum, total}.</summary>
    public const string NoteMismatchMessage =
        "A nota de entrada {0} já criada no SAP para esta contra-nota não confere com o documento (total {1:C2}): cancele a nota no SAP.";

    public const string TaxReadFailedMessage =
        "A contra-nota foi criada no SAP, mas o imposto e a retenção não puderam ser lidos: use Atualizar situação.";

    /// <summary>A nota que o SAP devolveu para o esboço está cancelada: nunca é a contra-nota do documento ({0} = DocNum).</summary>
    public const string CancelledNoteMessage =
        "A nota de entrada {0} achada no SAP para esta contra-nota está cancelada: confira no SAP e emita de novo.";

    /// <summary>O SAP RECUSOU apagar o esboço que sobrou de uma tentativa anterior: {0} = esboço, {1} = o motivo do SAP.</summary>
    public const string DraftDeleteRefusedMessage =
        "O SAP recusou apagar o esboço {0} de uma tentativa anterior da contra-nota: {1}. Apague o esboço no SAP e emita de novo.";

    /// <summary>Só adoção (a rodada) e nenhuma nota viva de uma tentativa anterior: nada é criado.</summary>
    public const string AdoptOnlyNoLiveNoteMessage =
        "Nenhuma contra-nota viva de uma tentativa anterior deste documento foi achada no SAP para adotar: nada foi criado.";

    /// <summary>Cancelamento da nota sem resposta do SAP e a nota relida ainda viva (ou ilegível).</summary>
    public const string CancelUnconfirmedMessage =
        "O SAP não confirmou o cancelamento da contra-nota. Use Atualizar situação e tente de novo.";

    /// <summary>Tamanho da chave de acesso da NF-e.</summary>
    private const int AccessKeyLength = 44;

    private static readonly SapPurchaseInvoiceCycleTexts CycleTexts = new(UnconfirmedMessage, NoDraftMessage,
        CreateUnconfirmedMessage, SaveFailedMessage, CancelledNoteMessage, DraftDeleteRefusedMessage, AdoptOnlyNoLiveNoteMessage,
        CancelUnconfirmedMessage);

    /// <summary>O ciclo da nota de entrada no SAP com os textos da contra-nota, sem DI.</summary>
    private readonly SapPurchaseInvoiceDocumentCycle _cycle =
        new(db, sap, log, options, reader, clock, logger, draftKeyLookup, CycleTexts);

    public bool RequiresSeries => false;

    /// <summary>O documento já carregado com as linhas, a nota do produtor e as utilizações sem cobrança.</summary>
    private sealed record Issuing(PurchaseInvoice Note, IReadOnlyList<PurchaseInvoiceItem> Ordered, PurchaseInvoice Producer,
        IReadOnlySet<int> FreeOfCharge, DateOnly Today);

    public async Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series)
    {
        // Antes de qualquer leitura: sem poder gravar no SAP, nada a conferir.
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // A trava antes de ler o documento: a segunda requisição de um duplo clique leria o documento ainda sem a nota.
        await using var _ = await LockAsync(key);
        _cycle.ForgetPosted();

        var note = await db.Context.PurchaseInvoices.Include(i => i.Items).FirstOrDefaultAsync(i => i.Key == key)
                   ?? throw new NotFoundException("Documento de entrada não encontrado.");
        if (!await IsTrackedCounterNoteAsync(note))
            throw new DefaultException(OnlyCounterNoteMessage);

        var issuing = await EnsurePreconditionsAsync(note);
        var target = _cycle.TargetOf(note);

        // O esboço montado ANTES de qualquer escrita: as recusas de formato (filial sem sequência/depósito, nota do produtor
        // sem data) não deixam nada para trás. A referência é a da criação nova, se houver.
        var reference = SapDocumentRequestLog.NewReference();
        var draft = SapCounterNoteDraftBuilder.Build(note, issuing.Ordered, issuing.Producer,
            await _cycle.BranchAsync(note.BranchCode), reference, await _cycle.VehicleStateAsync(note.TruckCode),
            issuing.Today, issuing.FreeOfCharge);

        // A tentativa anterior (resultado incerto ou gravação do Siagro que falhou) decide antes de criar outro esboço.
        var attempt = await _cycle.ProbePreviousAttemptAsync(note);
        if (attempt is not null)
        {
            await _cycle.EnsureAttemptCanContinueAsync(note, attempt, live => AdoptionRefusalAsync(issuing, live));
            if (attempt.LiveNote is { } live)
            {
                // A adoção confere o mês da data da nota (AdoptAsync), não o de hoje.
                await AdoptAsync(issuing, attempt, live, userName);
                return await AfterSavedAsync(note);
            }
        }

        // Sem nota a adotar, a contra-nota nova entra no estoque fiscal hoje (DocDate do esboço): o mês fechado recusa ANTES
        // de qualquer escrita no SAP (spec §6.3 passo 1) — nem o esboço que sobrou é apagado.
        await EnsureStockMonthOpenAsync(note, issuing.Today);
        if (attempt is not null)
        {
            if (attempt is { DraftState: SapDraftState.Open, DraftEntry: { } open })
            {
                // Esboço aberto de tentativa anterior NUNCA é efetivado (o documento Pendente pode ter mudado): exclusão
                // guardada e esboço novo do documento atual.
                if (await _cycle.ReplaceLeftoverDraftAsync(note, target, attempt, open, userName,
                        found => AdoptionRefusalAsync(issuing, found),
                        found => AdoptAsync(issuing, attempt, found, userName)))
                    return await AfterSavedAsync(note);
            }
            else if (attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown)
            {
                // Passado o tempo mínimo sem esboço nem nota: a criação incerta não aconteceu.
                await _cycle.CloseCreateDidNotHappenAsync(attempt);
            }
        }

        // Depois da tentativa anterior (a nota dela já foi adotada acima): outra nota viva com a chave do produtor é uma
        // entrada que já existe no SAP, digitada por fora (nota do produtor confirmada antes do deploy ou com a filial
        // desligada fica sem SapDocEntry) — a contra-nota duplicaria o grão (spec §2).
        await EnsureNoLiveNoteWithProducerKeyAsync(reader, note.CardCode, issuing.Producer.ChaveNFe,
            attempt?.LiveNote?.DocEntry ?? note.SapDocEntry);

        var draftEntry = await _cycle.CreateDraftAsync(target, draft,
            created => SapCounterNoteTotalCheck.Evaluate(created, issuing.Ordered, issuing.FreeOfCharge), reference, userName);
        var (requestKey, converted) = await _cycle.ConvertAsync(note, target, draftEntry, reference, userName, null);
        await StoreAsync(issuing, requestKey, draftEntry, converted, issuing.Today, userName);
        return await AfterSavedAsync(note);
    }

    /// <summary>
    /// Só adoção, para a rodada (Task 11), que JÁ segura <c>nfe:{Key}</c>: a nota viva de uma tentativa anterior que
    /// confere é gravada como na emissão. Sem ela (ou documento que já não está Pendente sem nota) → false, nada criado nem
    /// gravado. Nota viva que não confere → a recusa (<see cref="NoteMismatchMessage"/>).
    /// </summary>
    internal async Task<bool> AdoptPreviousAsync(PurchaseInvoice note, string userName)
    {
        _cycle.ForgetPosted();
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var invoice = await db.Context.PurchaseInvoices.Include(i => i.Items).FirstOrDefaultAsync(i => i.Key == note.Key);
        if (invoice is not { InvoiceStatus: InvoiceStatus.Pending, SapDocEntry: null, NfeStatus: NfeStatus.None }
            || !PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice))
            return false;

        if (await _cycle.ProbePreviousAttemptAsync(invoice) is not { LiveNote: { } live } attempt)
            return false;

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(invoice.Items.ToList());
        var producer = await ProducerAsync(invoice)
                       ?? throw new DefaultException(ProducerNotReadyMessage);
        var issuing = new Issuing(invoice, ordered, producer, await _cycle.FreeOfChargeAsync(ordered),
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        try
        {
            await _cycle.EnsureAttemptCanContinueAsync(invoice, attempt, found => AdoptionRefusalAsync(issuing, found));
            await EnsureStockMonthOpenAsync(invoice, AdoptionDay(issuing, live));
        }
        catch (DefaultException e) when (e.Message != UnconfirmedMessage)
        {
            // Recusa de negócio antes de qualquer escrita (não confere, já de outro documento, mês fechado): a rodada a deixa
            // visível no documento com o número da nota. Falha de leitura (UnconfirmedMessage) não é recusa: sobe como é.
            throw new AdoptionRefusedException(live.DocNum, e.Message);
        }

        await AdoptAsync(issuing, attempt, live, userName);
        return true;
    }

    /// <summary>A adoção da rodada recusada antes de qualquer escrita: a recusa e o número (DocNum) da nota viva no SAP.</summary>
    internal sealed class AdoptionRefusedException(int docNum, string message) : DefaultException(message)
    {
        public int DocNum => docNum;
    }

    // ---------- trava e portão ----------

    private async Task<IAsyncDisposable> LockAsync(Guid key)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            throw SapPurchaseInvoicePostService.BusyRefusal();
        }
    }

    /// <summary>Contra-nota acompanhada: SAPB1, o tipo da contra-nota e a filial ligada.</summary>
    private async Task<bool> IsTrackedCounterNoteAsync(PurchaseInvoice note) =>
        gate.IsSapB1 && PurchaseInvoiceSapTracking.IsCounterNoteKind(note) && await gate.IsActiveAsync(note.BranchCode);

    // ---------- pré-condições (spec §6.3 passo 1) ----------

    /// <summary>Todas antes de qualquer escrita, na ordem da spec. Falha de leitura do SAP → <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>.</summary>
    private async Task<Issuing> EnsurePreconditionsAsync(PurchaseInvoice note)
    {
        if (note.InvoiceStatus != InvoiceStatus.Pending)
            throw new DefaultException(NotPendingMessage);

        if (note.SapDocEntry is not null)
            throw new DefaultException(string.Format(AlreadyInSapMessage, note.SapDocNum ?? note.SapDocEntry));
        if (note.NfeStatus != NfeStatus.None)
            throw new DefaultException(NfeAlreadyStartedMessage);

        var producer = await ProducerAsync(note);
        if (producer is not { InvoiceStatus: InvoiceStatus.Confirmed, SapDocEntry: null } || !IsAccessKey(producer.ChaveNFe))
            throw new DefaultException(ProducerNotReadyMessage);
        if (string.IsNullOrWhiteSpace(producer.TaxDocumentNumber?.Trim().TrimStart('0')))
            throw new DefaultException(ProducerNumberMissingMessage);

        // Vazio também barra aqui: PricedWithholding com retenção e sem códigos não tem como montar a linha.
        if (!PurchaseInvoiceSapWithholding.IsChosen(note.SapWithholdingCodes))
            throw new DefaultException(PurchaseInvoiceSapWithholding.NotChosenMessage);

        var codes = PurchaseInvoiceSapWithholding.Codes(note.SapWithholdingCodes);
        if (codes.Count > 0)
        {
            var active = await _cycle.ReadSapAsync(() => reader.ActiveWithholdingCodesAsync(codes));
            var missing = codes.Where(c => !active.Contains(c)).ToList();
            if (missing.Count > 0)
                throw new DefaultException(string.Format(UnknownWithholdingMessage, string.Join(", ", missing)));
        }

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(note.Items.ToList());
        var itemCodes = ordered.Where(l => !string.IsNullOrWhiteSpace(l.ItemCode)).Select(l => l.ItemCode!.Trim()).ToList();
        var uoms = await _cycle.ReadSapAsync(() => reader.InventoryUomsAsync(itemCodes));
        SapPurchaseInvoicePostingRules.EnsureLines(ordered, uoms);

        return new Issuing(note, ordered, producer, await _cycle.FreeOfChargeAsync(ordered),
            SapSalesInvoiceIssueService.BrasiliaToday(clock));
    }

    /// <summary>
    /// O mês do estoque fiscal da data em que a contra-nota entra: hoje (DocDate do esboço novo) ou, na adoção, a data da
    /// nota adotada. Por isso fica depois da tentativa anterior, e não entre as pré-condições.
    /// </summary>
    private Task EnsureStockMonthOpenAsync(PurchaseInvoice note, DateOnly day) =>
        new FiscalStockPeriodGuard(db).EnsureOpenIfDatedAsync(note.BranchCode, day.ToDateTime(TimeOnly.MinValue));

    /// <summary>
    /// Nota viva no SAP do fornecedor com a chave da NF-e do produtor (fora <paramref name="exceptDocEntry"/>, a nota do
    /// próprio documento) → <see cref="LiveNoteWithProducerKeyMessage"/>. Falha de leitura →
    /// <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>. Usada pelo "Emitir NF-e" e pelo "Gerar contra-nota".
    /// </summary>
    internal static async Task EnsureNoLiveNoteWithProducerKeyAsync(SapPurchaseInvoiceReader reader, string? cardCode,
        string? producerKey, int? exceptDocEntry = null)
    {
        SapPurchaseInvoiceRef? live;
        try
        {
            live = await reader.LiveByAccessKeyAsync((cardCode ?? string.Empty).Trim(), WithoutSpaces(producerKey),
                exceptDocEntry);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }

        if (live is not null)
            throw new DefaultException(string.Format(LiveNoteWithProducerKeyMessage, live.DocNum));
    }

    private Task<PurchaseInvoice?> ProducerAsync(PurchaseInvoice note) =>
        db.Context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(p => p.Key == note.ProducerInvoiceKey);

    private static bool IsAccessKey(string? key)
    {
        var digits = WithoutSpaces(key);
        return digits.Length == AccessKeyLength && digits.All(char.IsAsciiDigit);
    }

    private static string WithoutSpaces(string? value) =>
        string.Concat((value ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));

    // ---------- tentativa anterior ----------

    /// <summary>
    /// O que impede adotar a nota viva da tentativa anterior; nulo = pode adotar. Já vinculada a outro documento do Siagro
    /// → <see cref="NoteOfAnotherDocumentMessage"/>. Fornecedor, <c>U_ChaveAcesso</c> = chave
    /// do produtor, as linhas (<see cref="SapPurchaseInvoiceReadBack.SameLines"/>/<see cref="SapPurchaseInvoiceReadBack.SameLineSums"/>)
    /// e o total pela regra do esboço (<see cref="SapCounterNoteTotalCheck"/>, com <c>DocTotal</c> e <c>WTSum</c> da OPCH)
    /// → senão <see cref="NoteMismatchMessage"/>. Falha de leitura → <see cref="UnconfirmedMessage"/>, como a sonda.
    /// </summary>
    private async Task<string?> AdoptionRefusalAsync(Issuing issuing, SapPurchaseInvoiceRef note)
    {
        // A mesma conferência da fatia 3, no banco do Siagro (fora do try da leitura do SAP: falha daqui não é "o SAP não
        // confirmou"): documento sem número interno continua sendo "outro documento".
        var otherDocument = (await SapPurchaseInvoicePostService.LinkedToAnotherDocumentQuery(db.Context, note.DocEntry,
                issuing.Note.Key).Select(p => new { p.InvoiceNumber }).FirstOrDefaultAsync()) is { } linked
            ? string.IsNullOrWhiteSpace(linked.InvoiceNumber) ? "sem número" : linked.InvoiceNumber.Trim()
            : null;
        if (otherDocument is not null)
        {
            logger.LogWarning("Nota de entrada {DocEntry} da tentativa anterior da contra-nota {Key} já é do documento {Other}.",
                note.DocEntry, issuing.Note.Key, otherDocument);
            return string.Format(NoteOfAnotherDocumentMessage, note.DocNum, otherDocument);
        }

        IReadOnlyList<SapPurchaseLineAmount> sapLines;
        try
        {
            sapLines = await reader.ReadLineAmountsAsync(note.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a nota {DocEntry} da tentativa anterior da contra-nota {Key}.", note.DocEntry,
                issuing.Note.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (string.Equals(note.CardCode?.Trim(), issuing.Note.CardCode?.Trim(), StringComparison.OrdinalIgnoreCase)
            && WithoutSpaces(note.AccessKey) == WithoutSpaces(issuing.Producer.ChaveNFe)
            && SapPurchaseInvoiceReadBack.SameLines(issuing.Ordered, sapLines)
            && SapPurchaseInvoiceReadBack.SameLineSums(issuing.Ordered, sapLines)
            && (note.DocTotal is not { } docTotal || SapCounterNoteTotalCheck.Evaluate(
                new SapDocumentResult(note.DocEntry, note.DocNum, docTotal, note.Serial, note.SeriesStr,
                    sapLines.Select(l => new SapDocumentLineResult(null, null, l.LineTotal)).ToList(),
                    WTAmount: note.WithheldTotal),
                issuing.Ordered, issuing.FreeOfCharge) is null))
            return null;

        logger.LogWarning("Nota de entrada {DocEntry} da tentativa anterior da contra-nota {Key} não confere com o documento.",
            note.DocEntry, issuing.Note.Key);
        return string.Format(NoteMismatchMessage, note.DocNum, note.DocTotal ?? 0m);
    }

    /// <summary>
    /// Adota a nota viva da tentativa anterior: nada é criado nem efetivado; a gravação é a de sempre, com a data DA NOTA
    /// (<c>OPCH.DocDate</c>; sem ela, hoje) como emissão e lançamento — e é o mês dessa data que precisa estar aberto.
    /// </summary>
    private async Task AdoptAsync(Issuing issuing, PreviousAttempt attempt, SapPurchaseInvoiceRef live, string userName)
    {
        var day = AdoptionDay(issuing, live);
        await EnsureStockMonthOpenAsync(issuing.Note, day);
        var requestKey = await _cycle.AdoptionRequestAsync(issuing.Note, attempt, live, userName);
        await StoreAsync(issuing, requestKey, attempt.DraftEntry ?? live.DraftKey,
            new SapDocumentResult(live.DocEntry, live.DocNum, live.DocTotal ?? 0m, live.Serial, live.SeriesStr, []), day,
            userName);
    }

    /// <summary>A data da nota adotada (<c>OPCH.DocDate</c>); sem ela, hoje.</summary>
    private static DateOnly AdoptionDay(Issuing issuing, SapPurchaseInvoiceRef live) =>
        live.DocDate is { } docDate ? DateOnly.FromDateTime(docDate) : issuing.Today;

    // ---------- leitura de volta e gravação (spec §6.3 passo 5) ----------

    /// <summary>
    /// Grava a nota, o número e a série da sequência, o imposto por linha e a retenção lidos do SAP, num SaveChanges só; o
    /// documento continua Pendente com a NF-e em processamento. A nota existe: falha da leitura do imposto/retenção grava
    /// assim mesmo, com o aviso. Nota cancelada nunca é a contra-nota: recusa. Falha da gravação → o pedido fica Unknown
    /// com a nota (a próxima emissão a adota) e <see cref="SaveFailedMessage"/>.
    /// </summary>
    /// <param name="postingDay">Emissão e lançamento: hoje na emissão nova; a data da nota na adoção.</param>
    private async Task StoreAsync(Issuing issuing, Guid requestKey, int? draftEntry, SapDocumentResult found,
        DateOnly postingDay, string userName)
    {
        var note = issuing.Note;
        SapPurchaseInvoiceRef? opch = null;
        IReadOnlyList<SapPurchaseLineTaxes>? taxes = null;
        SapWithholdingRead? withholding = null;
        try
        {
            opch = await reader.FindByDocEntryAsync(found.DocEntry);
            taxes = await reader.ReadLineTaxesAsync(found.DocEntry);
            withholding = await reader.ReadWithholdingAsync(found.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Contra-nota {DocEntry} criada no SAP, mas a leitura do imposto/retenção falhou.", found.DocEntry);
        }

        if (opch is { IsLive: false })
        {
            var message = string.Format(CancelledNoteMessage, opch.DocNum);
            logger.LogError("Nota de entrada {DocEntry} achada para o esboço {DraftEntry} da contra-nota está cancelada ({Canceled}).",
                found.DocEntry, draftEntry, opch.Canceled);
            await _cycle.FailPostedAsync(requestKey, draftEntry, found.DocEntry, message);
            throw new DefaultException(message);
        }

        note.SapDraftEntry = draftEntry;
        note.SapDocEntry = found.DocEntry;
        note.SapDocNum = opch?.DocNum ?? found.DocNum;
        var serial = found.SequenceSerial ?? opch?.Serial;
        var seriesString = found.SeriesString ?? opch?.SeriesStr;
        note.TaxDocumentNumber = serial is { } number ? SapTaxDocumentFormat.Number(number) : null;
        note.TaxDocumentSeries = string.IsNullOrWhiteSpace(seriesString) ? null : SapTaxDocumentFormat.Series(seriesString);
        var day = postingDay.ToDateTime(TimeOnly.MinValue);
        note.IssueDate = day;
        note.PostingDate = day;
        note.NfeStatus = NfeStatus.Processing;
        note.NfeStatusCode = null;
        note.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
        note.SapWithheldAmount = withholding?.Amount;
        note.UpdatedBy = userName;
        note.UpdatedAt = clock.GetLocalNow().DateTime;

        PurchaseInvoiceSapTracking.ClearPending(note);
        if (opch is null || taxes is null || withholding is null || !SapPurchaseInvoiceReadBack.TryApplyTaxes(issuing.Ordered, taxes))
        {
            logger.LogWarning("Imposto/retenção da contra-nota {DocEntry} não gravados no documento {Key}.", found.DocEntry, note.Key);
            PurchaseInvoiceSapTracking.SetPending(note, TaxReadFailedMessage, clock.GetLocalNow().DateTime);
        }

        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            // A nota existe no SAP e o documento não a tem: o pedido fica Unknown com a nota, e a próxima emissão a adota.
            await _cycle.PostNotSavedAsync(note, e);
            throw new DefaultException(SaveFailedMessage);
        }

        await _cycle.PostSavedAsync();
    }

    /// <summary>
    /// Ainda sob a trava: uma leitura da situação da NF-e logo depois (spec §6.3 passo 6), melhor esforço — a falha só vai
    /// para o log (a rodada lê de novo). Devolve o desfecho do documento relido.
    /// </summary>
    private async Task<NfeIssueOutcomeDto> AfterSavedAsync(PurchaseInvoice note)
    {
        if (statusApplier is not null)
        {
            try
            {
                await statusApplier.ApplyAsync(note, heldLock: true);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Situação da NF-e da contra-nota {Key} não lida logo depois da emissão.", note.Key);
            }
        }

        db.Context.ChangeTracker.Clear();
        var saved = await db.Context.PurchaseInvoices.AsNoTracking().FirstAsync(i => i.Key == note.Key);
        return NfeIssueOutcomeDto.From(saved);
    }
}
