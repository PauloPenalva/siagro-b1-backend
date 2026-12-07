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
using SiagroB1.Infra.Sap;
using PreviousAttempt = SiagroB1.Application.Services.SAP.SapPurchaseInvoicePostService.PreviousAttempt;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Emitir NF-e" da devolução de compra em SAPB1 (GAC-1226 fatia 5, spec §6.2): sob a trava <c>nfe:{Key}</c>, cria o
/// esboço <c>oPurchaseCreditNotes</c> baseado na nota de entrada de origem (<see cref="SapPurchaseReturnDraftBuilder"/>,
/// retenção da PCH5 da origem), confere o total líquido da retenção, efetiva e lê de volta número, série, imposto
/// (RPC1/RPC4) e retenção (RPC5). O add-on fiscal transmite a NF-e; a devolução continua Pendente com a NF-e em
/// processamento até a rodada (ou o "Atualizar situação") ver a autorização.
/// </summary>
/// <remarks>
/// O ciclo no SAP é o da contra-nota (<see cref="SapPurchaseInvoiceDocumentCycle"/> com o tipo
/// <see cref="SapMarketingDocument.PurchaseCreditNote"/>): nunca duas notas de crédito para uma devolução — nota viva que
/// confere é adotada; esboço que sobrou é trocado; pedido incerto recente espera o tempo mínimo.
/// </remarks>
public class SapPurchaseReturnIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, SapServiceLayerOptions options, SapPurchaseInvoiceReader reader,
    NfeNumberReservationService emissionLock, TimeProvider clock, ILogger<SapPurchaseReturnIssueService> logger,
    SapPurchaseReturnBalance balance, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapCounterNoteStatusApplier? statusApplier = null)
{
    public const string NotPurchaseReturnMessage = SapCounterNoteIssueService.OnlyCounterNoteMessage;
    public const string NotPendingMessage = SapCounterNoteIssueService.NotPendingMessage;
    public const string AlreadyInSapMessage = "A devolução deste documento já existe no SAP (nota de crédito {0}).";
    public const string OriginNotLiveMessage =
        "A nota de entrada {0} da origem não está viva no SAP: a devolução não pode ser emitida.";
    public const string WithholdingReadFailedMessage =
        "Não foi possível ler a retenção da nota de entrada {0} no SAP: tente de novo.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou a criação da devolução. Aguarde alguns minutos e emita de novo: o Siagro confere no SAP antes de criar outra.";
    public const string CreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da devolução. Aguarde alguns minutos e emita de novo.";
    public const string NoDraftMessage = "O esboço da devolução não existe mais no SAP: emita de novo.";
    public const string SaveFailedMessage =
        "A devolução foi criada no SAP, mas o Siagro não conseguiu gravá-la no documento. Emita de novo para concluir: a nota existente é adotada, sem criar outra.";
    public const string NoteMismatchMessage =
        "A nota de crédito {0} já criada no SAP para esta devolução não confere com o documento (total {1:C2}): cancele a nota no SAP.";
    public const string TaxReadFailedMessage =
        "A devolução foi criada no SAP, mas o imposto e a retenção não puderam ser lidos: use Atualizar situação.";
    public const string TotalMismatchMessage =
        "O total calculado pelo SAP ({0:C2}) difere do total da devolução ({1:C2}). NF-e não emitida.";

    /// <summary>O esboço voltou com desconto no cabeçalho (herdado da retenção da origem): {0} = o desconto.</summary>
    public const string HeaderDiscountMessage =
        "O SAP aplicou um desconto de {0:C2} no cabeçalho da devolução (herdado da nota de entrada). NF-e não emitida.";

    /// <summary>A nota de crédito achada para o esboço está cancelada ({0} = DocNum).</summary>
    public const string CancelledNoteMessage =
        "A nota de crédito {0} achada no SAP para esta devolução está cancelada: confira no SAP e emita de novo.";

    /// <summary>O SAP recusou apagar o esboço que sobrou: {0} = esboço, {1} = motivo do SAP.</summary>
    public const string DraftDeleteRefusedMessage =
        "O SAP recusou apagar o esboço {0} de uma tentativa anterior da devolução: {1}. Apague o esboço no SAP e emita de novo.";

    public const string AdoptOnlyNoLiveNoteMessage =
        "Nenhuma devolução viva de uma tentativa anterior deste documento foi achada no SAP para adotar: nada foi criado.";

    public const string CancelUnconfirmedMessage =
        "O SAP não confirmou o cancelamento da devolução. Use Atualizar situação e tente de novo.";

    private const SapMarketingDocument Kind = SapMarketingDocument.PurchaseCreditNote;

    private static readonly SapPurchaseInvoiceCycleTexts CycleTexts = new(UnconfirmedMessage, NoDraftMessage,
        CreateUnconfirmedMessage, SaveFailedMessage, CancelledNoteMessage, DraftDeleteRefusedMessage, AdoptOnlyNoLiveNoteMessage,
        CancelUnconfirmedMessage);

    /// <summary>O ciclo da nota de crédito de entrada (ORPC) com os textos da devolução, sem DI.</summary>
    private readonly SapPurchaseInvoiceDocumentCycle _cycle =
        new(db, sap, log, options, reader, clock, logger, draftKeyLookup, CycleTexts, Kind);

    /// <summary>A devolução carregada com as linhas, a origem com as linhas e as utilizações sem cobrança.</summary>
    private sealed record Issuing(PurchaseInvoice Return, IReadOnlyList<PurchaseInvoiceItem> Ordered, PurchaseInvoice Origin,
        IReadOnlySet<int> FreeOfCharge, DateOnly Today);

    /// <summary>Devolução acompanhada (tipo da devolução, origem lançada no SAP, filial ligada)? Lê só o Siagro.</summary>
    public async Task<bool> AppliesToAsync(Guid key)
    {
        var document = await db.Context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key);
        return document is not null && await IsTrackedReturnAsync(document);
    }

    /// <param name="series">Ignorada: a sequência da filial numera a nota de crédito.</param>
    public async Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series = null)
    {
        // Antes de qualquer leitura: sem poder gravar no SAP, nada a conferir.
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // A trava antes de ler o documento: a segunda requisição de um duplo clique leria o documento ainda sem a nota.
        await using var _ = await SapPurchaseNfeIssueSteps.LockAsync(emissionLock, key);
        _cycle.ForgetPosted();

        var document = await db.Context.PurchaseInvoices.Include(i => i.Items).FirstOrDefaultAsync(i => i.Key == key)
                       ?? throw new NotFoundException("Documento de entrada não encontrado.");
        if (!await IsTrackedReturnAsync(document))
            throw new DefaultException(NotPurchaseReturnMessage);

        var issuing = await EnsurePreconditionsAsync(document);
        var target = _cycle.TargetOf(document);

        // Retenção da origem (PCH5) antes de qualquer escrita: sem ela a devolução sairia errada (spec §6.4).
        var withholding = await ReadOriginWithholdingAsync(issuing.Return.Key, issuing.Origin);

        // O esboço montado ANTES de qualquer escrita: as recusas de formato não deixam nada para trás.
        var reference = SapDocumentRequestLog.NewReference();
        var draft = await BuildDraftAsync(issuing, reference, withholding.Codes);

        var attempt = await _cycle.ProbePreviousAttemptAsync(document);
        if (attempt is not null)
        {
            await _cycle.EnsureAttemptCanContinueAsync(document, attempt, live => AdoptionRefusalAsync(issuing, live));
            if (attempt.LiveNote is { } live)
            {
                await AdoptAsync(issuing, attempt, live, withholding.Codes, userName);
                return await AfterSavedAsync(document);
            }
        }

        // Sem nota a adotar: o saldo do SAP vale (antes de qualquer escrita, inclusive trocar o esboço que sobrou).
        await EnsureSapBalanceAsync(issuing);

        // A devolução nova entra no estoque fiscal hoje: mês fechado recusa antes de qualquer escrita no SAP.
        await SapPurchaseNfeIssueSteps.EnsureStockMonthOpenAsync(db, document.BranchCode, issuing.Today);
        if (attempt is not null)
        {
            if (attempt is { DraftState: SapDraftState.Open, DraftEntry: { } open })
            {
                if (await _cycle.ReplaceLeftoverDraftAsync(document, target, attempt, open, userName,
                        found => AdoptionRefusalAsync(issuing, found),
                        found => AdoptAsync(issuing, attempt, found, withholding.Codes, userName)))
                    return await AfterSavedAsync(document);
            }
            else if (attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown)
            {
                await _cycle.CloseCreateDidNotHappenAsync(attempt);
            }
        }

        var draftEntry = await _cycle.CreateDraftAsync(target, draft,
            created => created.TotalDiscount is { } discount && discount != 0m
                ? string.Format(HeaderDiscountMessage, discount)
                : SapPurchaseInvoiceTotalCheck.Evaluate(created, issuing.Ordered, issuing.FreeOfCharge,
                    TotalMismatchMessage, created.WTAmount ?? 0m), reference, userName);
        var (requestKey, converted) = await _cycle.ConvertAsync(document, target, draftEntry, reference, userName, null);
        await StoreAsync(issuing, requestKey, draftEntry, converted, issuing.Today, withholding.Codes, userName);
        return await AfterSavedAsync(document);
    }

    /// <summary>
    /// Só adoção, para quem JÁ segura <c>nfe:{Key}</c> (Task 10): a nota de crédito viva de uma tentativa anterior que
    /// confere é gravada como na emissão. Sem ela (ou devolução que já não está Pendente sem nota) → false, nada criado.
    /// </summary>
    internal async Task<bool> AdoptPreviousAsync(PurchaseInvoice returnInvoice, string userName)
    {
        _cycle.ForgetPosted();
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var document = await db.Context.PurchaseInvoices.Include(i => i.Items)
            .FirstOrDefaultAsync(i => i.Key == returnInvoice.Key);
        if (document is not { InvoiceStatus: InvoiceStatus.Pending, SapDocEntry: null, NfeStatus: NfeStatus.None }
            || !PurchaseInvoiceSapTracking.IsPurchaseReturnKind(document))
            return false;

        if (await _cycle.ProbePreviousAttemptAsync(document) is not { LiveNote: { } live } attempt)
            return false;

        var origin = await OriginAsync(document)
                     ?? throw new DefaultException(SapPurchaseReturnDraftMessages.OriginNotInSap);
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(document.Items.ToList());
        var issuing = new Issuing(document, ordered, origin, await FreeOfChargeAsync(ordered, origin),
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        try
        {
            await _cycle.EnsureAttemptCanContinueAsync(document, attempt, found => AdoptionRefusalAsync(issuing, found));
        }
        catch (DefaultException e) when (e.Message != UnconfirmedMessage)
        {
            // Recusa de negócio antes de qualquer escrita (não confere, já de outro documento): a rodada a deixa visível no
            // documento com o número da nota, como a da contra-nota. Falha de leitura (UnconfirmedMessage) sobe como é.
            throw new SapCounterNoteIssueService.AdoptionRefusedException(live.DocNum, e.Message);
        }

        var withholding = await ReadOriginWithholdingAsync(document.Key, origin);
        await AdoptAsync(issuing, attempt, live, withholding.Codes, userName);
        return true;
    }

    /// <summary>Retenção (PCH5) da nota de entrada de origem; falha → <see cref="WithholdingReadFailedMessage"/>.</summary>
    private async Task<SapWithholdingRead> ReadOriginWithholdingAsync(Guid returnKey, PurchaseInvoice origin)
    {
        var originEntry = origin.SapDocEntry!.Value;
        try
        {
            return await reader.ReadWithholdingAsync(SapMarketingDocument.PurchaseInvoice, originEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler a PCH5 da nota de entrada {DocEntry} da origem da devolução {Key}.", originEntry,
                returnKey);
            throw new DefaultException(string.Format(WithholdingReadFailedMessage, origin.SapDocNum ?? originEntry));
        }
    }

    // ---------- portão e pré-condições (spec §6.2 passo 1) ----------

    private async Task<bool> IsTrackedReturnAsync(PurchaseInvoice document) =>
        gate.IsSapB1 && PurchaseInvoiceSapTracking.IsPurchaseReturnKind(document)
                     && document.PurchaseInvoiceOriginKey is { } originKey
                     && await PurchaseInvoiceSapTracking.OriginInSapQuery(db.Context.PurchaseInvoices.AsNoTracking(), originKey)
                         .AnyAsync()
                     && await gate.IsActiveAsync(document.BranchCode);

    private Task<PurchaseInvoice?> OriginAsync(PurchaseInvoice document) =>
        db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items)
            .FirstOrDefaultAsync(i => i.Key == document.PurchaseInvoiceOriginKey && i.SapDocEntry != null);

    /// <summary>Todas antes de qualquer escrita. Falha de leitura do SAP → <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>.</summary>
    private async Task<Issuing> EnsurePreconditionsAsync(PurchaseInvoice document)
    {
        if (document.InvoiceStatus != InvoiceStatus.Pending)
            throw new DefaultException(NotPendingMessage);
        if (document.SapDocEntry is not null || document.NfeStatus != NfeStatus.None)
            throw new DefaultException(string.Format(AlreadyInSapMessage, document.SapDocNum ?? document.SapDocEntry));

        var origin = await OriginAsync(document)
                     ?? throw new DefaultException(SapPurchaseReturnDraftMessages.OriginNotInSap);
        var originEntry = origin.SapDocEntry!.Value;
        var opch = await _cycle.ReadSapAsync(() => reader.FindByDocEntryAsync(originEntry));
        if (opch is not { IsLive: true })
            throw new DefaultException(string.Format(OriginNotLiveMessage, origin.SapDocNum ?? originEntry));
        if (PurchaseInvoiceSapTracking.IsCounterNoteKind(origin) && origin.NfeStatus != NfeStatus.Authorized)
            throw new DefaultException(PurchaseInvoicesNfeReturnCreateService.CounterNoteNotAuthorizedMessage);

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(document.Items.ToList());
        foreach (var line in ordered)
            if (line.PurchaseInvoiceItemOriginKey is null)
                throw new DefaultException($"O item {line.ItemCode} da devolução não aponta um item da entrada.");

        // Saldo do Siagro (spec §6.1), sem a própria devolução. O do SAP fica para o caminho que CRIA uma nota nova
        // (EnsureSapBalanceAsync): a nota de uma tentativa anterior a adotar está viva na RPC1 e contaria como devolvida por fora.
        await PurchaseInvoiceNfeReturnBalance.EnsureWithinAsync(db.Context, document, ordered);

        return new Issuing(document, ordered, origin, await FreeOfChargeAsync(ordered, origin),
            SapSalesInvoiceIssueService.BrasiliaToday(clock));
    }

    /// <summary>
    /// Saldo devolvível no SAP (spec §6.1), só antes de criar uma nota nova: nenhuma nota viva desta devolução a adotar, e
    /// a própria devolução ainda sem <c>SapDocEntry</c>.
    /// </summary>
    private Task EnsureSapBalanceAsync(Issuing issuing) =>
        balance.EnsureWithinAsync(issuing.Origin, issuing.Ordered.GroupBy(l => l.PurchaseInvoiceItemOriginKey!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity)), issuing.Return.Key);

    /// <summary>
    /// Utilizações sem cobrança das linhas da devolução e das linhas de origem: o esboço decide pela da origem, a
    /// conferência do total pela da devolução (as duas iguais quando a devolução nasce do "Devolver").
    /// </summary>
    private Task<IReadOnlySet<int>> FreeOfChargeAsync(IReadOnlyList<PurchaseInvoiceItem> ordered, PurchaseInvoice origin) =>
        _cycle.FreeOfChargeAsync(ordered.Concat(origin.Items).ToList());

    /// <summary>
    /// O esboço da devolução. O texto cita a nota que o fornecedor recebeu (spec, ruling C2): o Terceiro pelo próprio número
    /// e data; a contra-nota pela nota do produtor (sem ela, a própria contra-nota).
    /// </summary>
    private async Task<SapDraftRequest> BuildDraftAsync(Issuing issuing, string reference, IReadOnlyList<string> codes)
    {
        var origin = issuing.Origin;
        var cited = origin;
        if (PurchaseInvoiceSapTracking.IsCounterNoteKind(origin)
            && await db.Context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(p => p.Key == origin.ProducerInvoiceKey)
                is { } producer)
            cited = producer;

        var baseLines = await _cycle.ReadSapAsync(() => reader.ReadBaseLinesAsync(origin.SapDocEntry!.Value));
        var originLines = issuing.Ordered
            .Select(l => origin.Items.FirstOrDefault(o => o.Key == l.PurchaseInvoiceItemOriginKey))
            .OfType<PurchaseInvoiceItem>().Distinct().ToList();
        var lineNums = SapPurchaseBaseLineMap.MapBaseLines(origin, originLines, baseLines);

        return SapPurchaseReturnDraftBuilder.Build(issuing.Return, issuing.Ordered, origin, lineNums,
            await _cycle.BranchAsync(issuing.Return.BranchCode), reference,
            await _cycle.VehicleStateAsync(issuing.Return.TruckCode), issuing.Today, codes, issuing.FreeOfCharge,
            cited.TaxDocumentNumber ?? string.Empty, cited.IssueDate ?? cited.PostingDate ?? DateTime.MinValue,
            ReasonOf(issuing.Return.Comments));
    }

    /// <summary>
    /// O motivo da devolução: o "Devolver" o grava nas observações depois de <c>"Motivo: "</c>. Sem o marcador, nulo (o
    /// texto do esboço sai sem motivo).
    /// </summary>
    internal static string? ReasonOf(string? comments)
    {
        const string marker = "Motivo: ";
        var index = comments?.LastIndexOf(marker, StringComparison.Ordinal) ?? -1;
        return index < 0 ? null : comments![(index + marker.Length)..].Trim();
    }

    // ---------- tentativa anterior ----------

    /// <summary>
    /// O que impede adotar a nota de crédito viva da tentativa anterior; nulo = pode adotar. Fornecedor, as linhas e o
    /// total pela regra do esboço → senão <see cref="NoteMismatchMessage"/>. Falha de leitura → <see cref="UnconfirmedMessage"/>.
    /// </summary>
    private async Task<string?> AdoptionRefusalAsync(Issuing issuing, SapPurchaseInvoiceRef note)
    {
        IReadOnlyList<SapPurchaseLineAmount> sapLines;
        try
        {
            sapLines = await reader.ReadLineAmountsAsync(Kind, note.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a nota de crédito {DocEntry} da tentativa anterior da devolução {Key}.",
                note.DocEntry, issuing.Return.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (string.Equals(note.CardCode?.Trim(), issuing.Return.CardCode?.Trim(), StringComparison.OrdinalIgnoreCase)
            && SapPurchaseInvoiceReadBack.SameLines(issuing.Ordered, sapLines)
            && SapPurchaseInvoiceReadBack.SameLineSums(issuing.Ordered, sapLines)
            && (note.DocTotal is not { } docTotal || SapPurchaseInvoiceTotalCheck.Evaluate(
                new SapDocumentResult(note.DocEntry, note.DocNum, docTotal, note.Serial, note.SeriesStr,
                    sapLines.Select(l => new SapDocumentLineResult(null, null, l.LineTotal)).ToList(),
                    WTAmount: note.WithheldTotal),
                issuing.Ordered, issuing.FreeOfCharge, TotalMismatchMessage, note.WithheldTotal ?? 0m) is null))
            return null;

        logger.LogWarning("Nota de crédito {DocEntry} da tentativa anterior da devolução {Key} não confere com o documento.",
            note.DocEntry, issuing.Return.Key);
        return string.Format(NoteMismatchMessage, note.DocNum, note.DocTotal ?? 0m);
    }

    /// <summary>Adota a nota viva da tentativa anterior com a data DA NOTA (sem ela, hoje); o mês dessa data precisa estar aberto.</summary>
    private async Task AdoptAsync(Issuing issuing, PreviousAttempt attempt, SapPurchaseInvoiceRef live,
        IReadOnlyList<string> codes, string userName)
    {
        var day = live.DocDate is { } docDate ? DateOnly.FromDateTime(docDate) : issuing.Today;
        await SapPurchaseNfeIssueSteps.EnsureStockMonthOpenAsync(db, issuing.Return.BranchCode, day);
        var requestKey = await _cycle.AdoptionRequestAsync(issuing.Return, attempt, live, userName);
        await StoreAsync(issuing, requestKey, attempt.DraftEntry ?? live.DraftKey,
            new SapDocumentResult(live.DocEntry, live.DocNum, live.DocTotal ?? 0m, live.Serial, live.SeriesStr, []), day,
            codes, userName);
    }

    // ---------- leitura de volta e gravação (spec §6.2 passo 5) ----------

    /// <summary>
    /// Grava a nota, número e série, imposto por linha (RPC1/RPC4), os códigos de retenção enviados e a retenção da RPC5,
    /// num SaveChanges só; a devolução continua Pendente com a NF-e em processamento. Falha da leitura do imposto grava
    /// assim mesmo, com o aviso. Falha da gravação → o pedido fica Unknown com a nota e <see cref="SaveFailedMessage"/>.
    /// </summary>
    private async Task StoreAsync(Issuing issuing, Guid requestKey, int? draftEntry, SapDocumentResult found,
        DateOnly postingDay, IReadOnlyList<string> codes, string userName)
    {
        var document = issuing.Return;
        SapPurchaseInvoiceRef? orpc = null;
        IReadOnlyList<SapPurchaseLineTaxes>? taxes = null;
        SapWithholdingRead? withholding = null;
        try
        {
            orpc = await reader.FindByDocEntryAsync(Kind, found.DocEntry);
            taxes = await reader.ReadLineTaxesAsync(Kind, found.DocEntry);
            withholding = await reader.ReadWithholdingAsync(Kind, found.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Devolução {DocEntry} criada no SAP, mas a leitura do imposto/retenção falhou.", found.DocEntry);
        }

        if (orpc is { IsLive: false })
        {
            var message = string.Format(CancelledNoteMessage, orpc.DocNum);
            await _cycle.FailPostedAsync(requestKey, draftEntry, found.DocEntry, message);
            throw new DefaultException(message);
        }

        document.SapDraftEntry = draftEntry;
        document.SapDocEntry = found.DocEntry;
        document.SapDocNum = orpc?.DocNum ?? found.DocNum;
        var serial = found.SequenceSerial ?? orpc?.Serial;
        var seriesString = found.SeriesString ?? orpc?.SeriesStr;
        document.TaxDocumentNumber = serial is { } number ? SapTaxDocumentFormat.Number(number) : null;
        document.TaxDocumentSeries = string.IsNullOrWhiteSpace(seriesString) ? null : SapTaxDocumentFormat.Series(seriesString);
        var day = postingDay.ToDateTime(TimeOnly.MinValue);
        document.IssueDate = day;
        document.PostingDate = day;
        document.NfeStatus = NfeStatus.Processing;
        document.NfeStatusCode = null;
        document.NfeStatusReason = SapSalesInvoiceIssueService.SentReason;
        // Só exibição: os códigos que foram ao SAP (os da PCH5 da origem); sem eles, "Sem retenção".
        document.SapWithholdingCodes = codes.Count == 0
            ? PurchaseInvoiceSapWithholding.NoneMarker
            : PurchaseInvoiceSapWithholding.Normalize(string.Join(',', codes));
        document.SapWithheldAmount = withholding?.Amount;
        document.UpdatedBy = userName;
        document.UpdatedAt = clock.GetLocalNow().DateTime;
        // Em SAPB1 a retenção é do SAP: nada de Funrural por linha no Siagro (como na contra-nota).
        foreach (var line in issuing.Ordered)
            PurchaseInvoiceFunrural.Clear(line);

        PurchaseInvoiceSapTracking.ClearPending(document);
        if (orpc is null || taxes is null || withholding is null || !SapPurchaseInvoiceReadBack.TryApplyTaxes(issuing.Ordered, taxes))
        {
            logger.LogWarning("Imposto/retenção da devolução {DocEntry} não gravados no documento {Key}.", found.DocEntry,
                document.Key);
            PurchaseInvoiceSapTracking.SetPending(document, TaxReadFailedMessage, clock.GetLocalNow().DateTime);
        }

        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            await _cycle.PostNotSavedAsync(document, e);
            throw new DefaultException(SaveFailedMessage);
        }

        await _cycle.PostSavedAsync();
    }

    private Task<NfeIssueOutcomeDto> AfterSavedAsync(PurchaseInvoice document) =>
        SapPurchaseNfeIssueSteps.AfterSavedAsync(db, statusApplier, logger, document, "devolução");
}
