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
using SiagroB1.Infra.Context;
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
/// Resultado incerto (timeout na criação ou na efetivação, ou a gravação do Siagro que falhou depois da nota): o pedido
/// fica Unknown e a próxima tentativa começa pela sonda (<see cref="ProbePreviousAttemptAsync"/>), com a referência e o
/// esboço DAQUELA tentativa: nota viva que bate linha a linha → adota (nada criado nem efetivado); esboço aberto → nunca
/// efetivado, sempre trocado (exclusão guardada + esboço novo do documento atual); nada → cria outro só depois do tempo
/// mínimo da venda. Nunca duas notas para um documento.
/// </para>
/// </remarks>
public class SapPurchaseInvoicePostService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, SapServiceLayerOptions options, SapPurchaseInvoiceReader reader,
    IBusinessPartnerService partners, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapPurchaseInvoicePostService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null)
    : IPurchaseInvoiceErpDocument
{
    public const string BusyMessage = "Este documento está sendo lançado ou estornado no SAP. Aguarde e tente de novo.";

    /// <summary>Marca (em <see cref="Exception.Data"/>) da recusa "trava do documento ocupada" (BE-M5).</summary>
    private const string BusyMark = "SiagroB1.Sap.PurchaseInvoice.Busy";

    /// <summary>A recusa da trava do documento ocupada: <see cref="BusyMessage"/> com a marca de "ocupado".</summary>
    public static DefaultException BusyRefusal()
    {
        var refusal = new DefaultException(BusyMessage);
        refusal.Data[BusyMark] = true;
        return refusal;
    }

    /// <summary>
    /// A recusa é a da trava do documento ocupada (Confirmar/Estornar em andamento)? Pela marca, nunca pelo texto (BE-M5):
    /// outra recusa com o mesmo texto não é "ocupado".
    /// </summary>
    public static bool IsBusy(Exception e) => e.Data[BusyMark] is true;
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

    /// <summary>Criação do esboço sem resposta e nada achado no SAP: o esboço ainda pode aparecer.</summary>
    public const string CreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da nota de entrada. Aguarde alguns minutos e confirme de novo.";

    /// <summary>A nota viva de uma tentativa anterior não bate com o documento (editado depois dela): {DocNum, NF, série, total}.</summary>
    public const string NoteMismatchMessage =
        "A nota de entrada {0} já lançada no SAP para este documento é a NF {1} série {2}, total {3:C2}: ajuste o documento ou cancele a nota no SAP.";

    /// <summary>Cancelamento da nota sem resposta do SAP e a nota relida ainda viva (ou ilegível): nada foi desfeito.</summary>
    public const string CancelUnconfirmedMessage =
        "O SAP não confirmou o cancelamento da nota de entrada. Use Atualizar situação e tente de novo.";

    /// <summary>Excluir o documento Pendente com uma nota viva de uma tentativa anterior: recusa.</summary>
    public const string LiveNoteOnDeleteMessage =
        "Há uma nota de entrada lançada no SAP para este documento: confirme o documento ou cancele a nota no SAP antes de excluir.";

    /// <summary>Cancelar o documento Pendente com uma nota viva de uma tentativa anterior: recusa ({0} = DocNum da nota).</summary>
    public const string LiveNoteOnCancelMessage =
        "Este documento tem a nota de entrada {0} lançada no SAP por uma tentativa anterior: confirme o documento (a nota é adotada) e depois cancele, ou cancele a nota no SAP.";

    /// <summary>
    /// A nota foi cancelada no SAP e a gravação do Siagro falhou depois: o documento continua Confirmado apontando a nota
    /// cancelada. É a recusa mostrada ao usuário e o aviso gravado no documento ({0} = DocNum da nota).
    /// </summary>
    public const string CancelNotSavedMessage =
        "A nota de entrada {0} foi cancelada no SAP, mas o Siagro não conseguiu gravar o documento. Estorne ou cancele o documento de novo para concluir: a nota já cancelada no SAP é reconhecida, sem cancelar outra vez.";

    /// <summary>
    /// Excluir/Cancelar o documento Pendente: o esboço aberto da tentativa anterior não pôde ser apagado por uma procura ou
    /// resposta que falhou — o SAP não recusou ({0} = motivo).
    /// </summary>
    public const string DraftNotDeletedMessage =
        "O esboço da nota de entrada deixado no SAP por uma tentativa anterior não pôde ser apagado ({0}): aguarde alguns minutos e tente de novo.";

    /// <summary>
    /// Excluir/Cancelar o documento Pendente: o SAP RECUSOU apagar o esboço que sobrou de uma tentativa anterior. {0} =
    /// esboço, {1} = o motivo do SAP, {2} = o verbo da operação ("exclua", "cancele").
    /// </summary>
    public const string LeftoverDraftDeleteRefusedMessage =
        "O SAP recusou apagar o esboço {0} de uma tentativa anterior: {1}. Apague o esboço no SAP e {2} de novo.";

    /// <summary>
    /// Excluir/Cancelar o documento Pendente: o resultado da tentativa anterior ainda é incerto (pedido recente sem
    /// resposta, ou o esboço que pode ter virado nota) — nada foi apagado nem desfeito.
    /// </summary>
    public const string LeftoverUnconfirmedMessage =
        "O SAP ainda não confirmou o resultado de uma tentativa anterior de lançar a nota de entrada deste documento: aguarde alguns minutos e tente de novo.";

    /// <summary>
    /// O SAP RECUSOU apagar o esboço que sobrou de uma tentativa anterior: o Confirmar não cria outro por cima. {0} = esboço,
    /// {1} = o motivo do SAP.
    /// </summary>
    public const string DraftDeleteRefusedMessage =
        "O SAP recusou apagar o esboço {0} de uma tentativa anterior: {1}. Apague o esboço no SAP e confirme de novo.";

    /// <summary>A nota viva da tentativa anterior já é a nota de outro documento do Siagro: nunca adotada. {DocNum, número interno}.</summary>
    public const string NoteOfAnotherDocumentMessage =
        "A nota de entrada {0} do SAP já está vinculada ao documento {1} do Siagro: confira no SAP antes de confirmar este.";

    /// <summary>
    /// Só adoção (sincronização, "Atualizar situação") e a sonda não achou nota viva de uma tentativa anterior deste
    /// documento: nada é lançado — o lançamento novo é do Confirmar do usuário.
    /// </summary>
    public const string AdoptOnlyNoLiveNoteMessage =
        "Nenhuma nota de entrada viva de uma tentativa anterior deste documento foi achada no SAP para adotar: nada foi lançado.";

    /// <summary>Outro documento do Siagro com a nota <paramref name="docEntry"/>; estática para o teste de tradução.</summary>
    internal static IQueryable<PurchaseInvoice> LinkedToAnotherDocumentQuery(AppDbContext db, int docEntry, Guid documentKey) =>
        db.PurchaseInvoices.AsNoTracking().Where(p => p.SapDocEntry == docEntry && p.Key != documentKey);

    /// <summary>Erro gravado no pedido de criação incerto que o tempo mínimo provou não ter acontecido.</summary>
    private const string CreateDidNotHappenError =
        "A criação do esboço não aconteceu no SAP: nada achado pela referência depois do tempo mínimo.";

    private const SapRequestDocumentType RequestType = SapRequestDocumentType.PurchaseInvoice;

    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.Cfop"/> (VARCHAR(4)); o teste confere com o modelo do EF.</summary>
    internal const int CfopMaxLength = 4;

    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.SapTaxCode"/> (VARCHAR(8)).</summary>
    internal const int SapTaxCodeMaxLength = 8;

    /// <summary>Tamanho de <c>CstIcms</c>, <c>CstPis</c> e <c>CstCofins</c> (VARCHAR(3)).</summary>
    internal const int CstMaxLength = 3;

    /// <summary>
    /// Tolerância da quantidade na conferência da adoção (H1): o Siagro guarda 3 casas e o SAP arredonda nas casas da empresa
    /// (2 é comum); uma edição de 0,01 ou mais continua diferente.
    /// </summary>
    internal const decimal QuantityTolerance = 0.005m;

    /// <summary>
    /// Marca (em <see cref="Exception.Data"/>) da recusa <see cref="UnconfirmedMessage"/> da exclusão guardada que achou o
    /// esboço já virado nota (ou não conseguiu conferir depois do DELETE). Quem chama reconhece o caso pela marca, nunca
    /// pelo texto (G4). A exceção continua sendo uma <c>DefaultException</c> comum para quem não olha a marca.
    /// </summary>
    private const string DraftBecameNoteMark = "SiagroB1.Sap.PurchaseInvoice.DraftBecameNote";

    /// <summary>
    /// Marca da recusa <see cref="UnconfirmedMessage"/> da sonda que não conseguiu ler o SAP. No Confirmar a mensagem é a
    /// de sempre; Cancelar e Excluir a trocam pela recusa de leitura (G1).
    /// </summary>
    private const string ProbeReadFailedMark = "SiagroB1.Sap.PurchaseInvoice.ProbeReadFailed";

    private static DefaultException Marked(string mark)
    {
        var refusal = new DefaultException(UnconfirmedMessage);
        refusal.Data[mark] = true;
        return refusal;
    }

    private static bool HasMark(Exception e, string mark) => e.Data[mark] is true;

    /// <summary>Motivo gravado quando o DELETE do esboço falhou sem recusa do SAP (sem resposta, rede).</summary>
    internal const string DeleteUnansweredReason = "o SAP não respondeu ao pedido de exclusão do esboço";

    /// <summary>Por que a exclusão guardada não apagou o esboço; <paramref name="RefusedBySap"/> = o SAP avaliou e recusou o DELETE.</summary>
    private sealed record NotDeleted(string Reason, bool RefusedBySap);

    /// <summary>
    /// O que a tentativa anterior deste documento deixou no SAP (<see cref="ProbePreviousAttemptAsync"/>).
    /// </summary>
    /// <param name="Create">O pedido de criação do ciclo aberto: a referência dele é a que a sonda usou.</param>
    /// <param name="DraftEntry">O esboço do ciclo: o do pedido ou, sem ele (timeout na criação), o achado pela referência.</param>
    /// <param name="LiveNote">A nota VIVA do ciclo (relida em OPCH pelo DocEntry); cancelada nunca aparece aqui.</param>
    /// <param name="DraftState">Situação do esboço pelo DocEntry; <see cref="SapDraftState.NotFound"/> sem esboço conhecido.</param>
    internal sealed record PreviousAttempt(SapDocumentRequest Create, int? DraftEntry, SapPurchaseInvoiceRef? LiveNote,
        SapDraftState DraftState);

    /// <summary>O núcleo de efetivar e adotar da venda (<see cref="SapDraftConversionCore"/>), sem registro próprio no DI.</summary>
    private readonly SapDraftConversionCore _core = new(sap, log, clock, logger, draftKeyLookup);

    /// <summary>Pedido de efetivação, esboço e nota do <see cref="PostAsync"/> desta requisição, até a gravação do Siagro.</summary>
    private Posted? _posted;

    private sealed record Posted(Guid RequestKey, int? DraftEntry, int DocEntry);

    /// <summary>Pedido e nota do <see cref="CancelAsync"/> desta requisição, até a gravação do Siagro.</summary>
    private Cancelled? _cancelled;

    private sealed record Cancelled(Guid RequestKey, int DocEntry, int? DocNum);

    public async Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey)
    {
        try
        {
            return await emissionLock.AcquireEmissionLockAsync(purchaseInvoiceKey);
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            throw BusyRefusal();
        }
    }

    public async Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) =>
        gate.IsSapB1 && PurchaseInvoiceSapTracking.IsTrackedKind(invoice)
                     && await gate.IsThirdPartyEntryActiveAsync(invoice.BranchCode);

    public async Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines,
        bool adoptOnly = false)
    {
        // Antes de qualquer leitura: sem poder gravar no SAP, nada a conferir.
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(lines);

        // A tentativa anterior ANTES da duplicidade: depois de uma gravação do Siagro que falhou, a nota viva do SAP é a
        // DESTE documento (adotada no PostAsync), não uma duplicidade.
        var attempt = await ProbePreviousAttemptAsync(invoice);
        // Só adoção (sincronização, "Atualizar situação"): sem a nota viva da tentativa anterior, nada a confirmar.
        if (adoptOnly && attempt?.LiveNote is null)
            throw new DefaultException(AdoptOnlyNoLiveNoteMessage);
        if (attempt is not null)
            await EnsureAttemptCanContinueAsync(invoice, ordered, attempt);

        // Adoção (F3/F4): a nota já existe e acabou de ser conferida contra o documento (número, série, linhas, total,
        // não vinculada a outro documento). As regras que só valem para CRIAR (unidade de estoque, data, montagem do
        // esboço) não barram a nota que já está lá, e outra nota viva digitada à mão não recusa: o PostAsync adota a do
        // documento e confirma com o aviso que cita as duas (TwoLiveNotesMessage).
        if (attempt?.LiveNote is not null)
            return;

        // Em SAPB1 o parceiro vem do banco do SAP: falha dele é a mesma recusa de leitura das outras.
        var supplierTaxId = (await ReadSapAsync(() => partners.GetByIdAsync(invoice.CardCode!)))?.TaxId;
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

    public async Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName,
        bool adoptOnly = false)
    {
        _posted = null;
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // Leituras ANTES de criar: uma falha delas não deixa esboço para trás.
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(lines);
        var branch = await BranchAsync(invoice);
        var vehicleState = await VehicleStateAsync(invoice.TruckCode);
        var freeOfCharge = await FreeOfChargeAsync(ordered);
        var target = TargetOf(invoice);

        // A tentativa anterior (resultado incerto ou gravação do Siagro que falhou) decide antes de criar outro esboço.
        var previous = await ProbePreviousAttemptAsync(invoice);
        // Só adoção (K1): a nota pode ter sumido depois do EnsureCanPostAsync — recusa ANTES de qualquer pedido ou escrita.
        if (adoptOnly && previous?.LiveNote is null)
            throw new DefaultException(AdoptOnlyNoLiveNoteMessage);
        if (previous is { } attempt)
        {
            await EnsureAttemptCanContinueAsync(invoice, ordered, attempt);
            if (attempt.LiveNote is { } live)
            {
                await AdoptAsync(invoice, ordered, attempt, live, userName);
                return;
            }

            if (attempt is { DraftState: SapDraftState.Open, DraftEntry: { } open })
            {
                // F1: esboço aberto de tentativa anterior NUNCA é efetivado (o documento Pendente pode ter mudado em
                // qualquer campo): exclusão guardada e esboço novo montado do documento atual.
                if (await ReplaceLeftoverDraftAsync(invoice, ordered, target, attempt, open, userName))
                    return;
            }
            else if (attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown)
            {
                // Passado o tempo mínimo (EnsureAttemptCanContinueAsync) sem esboço nem nota: a criação não aconteceu.
                await _core.CloseQuietlyAsync(attempt.Create.Key, SapRequestStatus.Failed, error: CreateDidNotHappenError);
            }
        }

        var reference = SapDocumentRequestLog.NewReference();
        var draft = SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, branch, reference, vehicleState);
        var draftEntry = await CreateDraftAsync(target, draft, ordered, freeOfCharge, reference, userName);
        await ConvertAndReadBackAsync(invoice, ordered, target, draftEntry, reference, userName);
    }

    /// <summary>
    /// Efetiva o esboço pelo núcleo (com a duplicidade reconferida imediatamente antes) e lê de volta. O lançamento fica
    /// memorizado assim que a nota é achada: o que lançar depois disso deixa o rastro "nota existe, Siagro não gravou".
    /// </summary>
    private async Task ConvertAndReadBackAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        SapDraftTarget target, int draftEntry, string reference, string userName)
    {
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

        _posted = new Posted(requestKey, draftEntry, found.DocEntry);
        await ReadBackAsync(invoice, ordered, requestKey, draftEntry, found);
    }

    // ---------- tentativa anterior (resultado incerto) ----------

    private static SapDraftTarget TargetOf(PurchaseInvoice invoice) =>
        new(invoice.Key, invoice.CardCode, SapMarketingDocument.PurchaseInvoice, NoDraftMessage, UnconfirmedMessage,
            BusinessErrorOnly: true);

    /// <summary>
    /// O que a tentativa anterior deixou no SAP, pela referência e pelo esboço DELA (do registro de pedidos, que sobrevive
    /// ao rollback do Siagro), nunca pela referência da tentativa nova. Sem ciclo aberto: nulo. Só leitura. Toda nota
    /// achada é relida em OPCH pelo DocEntry e só vale viva. Falha de qualquer leitura → <see cref="UnconfirmedMessage"/>.
    /// </summary>
    internal async Task<PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice invoice)
    {
        try
        {
            var create = await log.LastOpenCreateAsync(invoice.Key, RequestType);
            if (create is null)
                return null;

            var target = TargetOf(invoice);
            var reference = create.Reference;
            // Timeout na criação: o esboço, se nasceu, só se acha pela referência.
            var draftEntry = create.SapDraftEntry
                             ?? (await sap.FindDraftByReferenceAsync(reference, invoice.CardCode,
                                 SapMarketingDocument.PurchaseInvoice))?.DocEntry;

            if (await LiveNoteOfAttemptAsync(target, draftEntry, reference) is { } live)
                return new PreviousAttempt(create, draftEntry ?? live.DraftKey, live, SapDraftState.Closed);

            if (draftEntry is not { } entry)
                return new PreviousAttempt(create, null, null, SapDraftState.NotFound);

            return new PreviousAttempt(create, entry, null, await sap.GetDraftStateAsync(entry));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao sondar a tentativa anterior da nota de entrada do documento {Key}.", invoice.Key);
            throw Marked(ProbeReadFailedMark);
        }
    }

    /// <summary>
    /// A nota viva do ciclo: pelo draftKey (primeira viva) quando o esboço é conhecido e, sem ela, pela referência. Cada
    /// candidata é relida por DocEntry e só vale com <see cref="SapPurchaseInvoiceRef.IsLive"/> — a busca pela referência
    /// devolve a original cancelada quando ela é a única.
    /// </summary>
    private async Task<SapPurchaseInvoiceRef?> LiveNoteOfAttemptAsync(SapDraftTarget target, int? draftEntry, string reference)
    {
        if (draftEntry is { } entry && draftKeyLookup is not null
            && (await draftKeyLookup.FindPurchaseInvoicesByDraftKeyAsync(entry))?.LiveInvoices is [var first, ..]
            && await reader.FindByDocEntryAsync(first.DocEntry) is { IsLive: true } byDraftKey)
            return byDraftKey;

        if (await _core.FindByReferenceAsync(target, reference) is { } byReference
            && await reader.FindByDocEntryAsync(byReference.DocEntry) is { IsLive: true } live)
            return live;

        return null;
    }

    /// <summary>
    /// Recusas da tentativa anterior, antes de qualquer efeito: nota viva que não bate com o documento; pedido incerto
    /// ainda dentro do tempo mínimo (<see cref="SapSalesInvoiceDraftService.HasSettled"/>, o mesmo da venda) — efetivação
    /// incerta → <see cref="UnconfirmedMessage"/>; criação incerta sem esboço → <see cref="CreateUnconfirmedMessage"/>.
    /// </summary>
    private async Task EnsureAttemptCanContinueAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        PreviousAttempt attempt)
    {
        if (attempt.LiveNote is { } live)
        {
            if (await AdoptionRefusalAsync(invoice, ordered, live) is { } refusal)
                throw new DefaultException(refusal);
            return;
        }

        SapDocumentRequest? conversion;
        try
        {
            conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
                attempt.Create.Reference);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler o pedido de efetivação anterior do documento {Key}.", invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            throw new DefaultException(UnconfirmedMessage);

        if (attempt.DraftState != SapDraftState.Open
            && attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
            && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock))
            throw new DefaultException(CreateUnconfirmedMessage);
    }

    /// <summary>
    /// O que impede adotar a nota viva da tentativa anterior; nulo = pode adotar. Já vinculada a outro documento do Siagro
    /// → <see cref="NoteOfAnotherDocumentMessage"/>. Número, série e cada linha (F2: mesma quantidade de linhas e, pela
    /// posição/LineNum, item aparado sem caixa, quantidade e total da linha na tolerância) mais o total pela regra da Task 4
    /// (<see cref="SapPurchaseInvoiceTotalCheck"/>) → senão <see cref="NoteMismatchMessage"/>. Falha de leitura →
    /// <see cref="UnconfirmedMessage"/>, como a sonda.
    /// </summary>
    private async Task<string?> AdoptionRefusalAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        SapPurchaseInvoiceRef note)
    {
        string? otherDocument;
        IReadOnlySet<int> freeOfCharge;
        IReadOnlyList<SapPurchaseLineAmount> sapLines;
        try
        {
            // Projeção com a linha inteira: documento sem número interno (nulo) continua sendo "outro documento" (H3).
            otherDocument = (await LinkedToAnotherDocumentQuery(db.Context, note.DocEntry, invoice.Key)
                .Select(p => new { p.InvoiceNumber }).FirstOrDefaultAsync()) is { } linked
                ? string.IsNullOrWhiteSpace(linked.InvoiceNumber) ? "sem número" : linked.InvoiceNumber.Trim()
                : null;
            freeOfCharge = await FreeOfChargeAsync(ordered);
            sapLines = await reader.ReadLineAmountsAsync(note.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a nota {DocEntry} da tentativa anterior do documento {Key}.", note.DocEntry,
                invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (otherDocument is not null)
        {
            var refusal = string.Format(NoteOfAnotherDocumentMessage, note.DocNum, otherDocument);
            // BE-M6: a sincronização repete a conferência a cada rodada; o alerta só quando o aviso ainda não diz isso.
            logger.Log(AlreadyWarned(invoice, refusal) ? LogLevel.Debug : LogLevel.Error,
                "Nota de entrada {DocEntry} da tentativa anterior do documento {Key} já é do documento {Other}.",
                note.DocEntry, invoice.Key, otherDocument);
            return refusal;
        }

        if (SameSupplierAndKey(invoice, note)
            && SameNumber(invoice, note.Serial) && SameSeries(invoice, note.SeriesStr) && SameLines(ordered, sapLines)
            // Sempre (P3): as tolerâncias por linha podem somar; com DocTotal nulo no banco do SAP é a única conferência
            // do total. Com DocTotal, a regra da Task 4 repete esta e compara o cabeçalho.
            && SameLineSums(ordered, sapLines)
            && (note.DocTotal is not { } docTotal || SapPurchaseInvoiceTotalCheck.Evaluate(
                new SapDocumentResult(note.DocEntry, note.DocNum, docTotal, note.Serial, note.SeriesStr,
                    sapLines.Select(l => new SapDocumentLineResult(null, null, l.LineTotal)).ToList()),
                ordered, freeOfCharge) is null))
            return null;

        var mismatch = string.Format(NoteMismatchMessage, note.DocNum, note.Serial, note.SeriesStr?.Trim(), note.DocTotal ?? 0m);
        logger.Log(AlreadyWarned(invoice, mismatch) ? LogLevel.Debug : LogLevel.Warning,
            "Nota de entrada {DocEntry} da tentativa anterior do documento {Key} não bate com o documento.",
            note.DocEntry, invoice.Key);
        return mismatch;
    }

    /// <summary>O aviso gravado no documento já traz esta recusa (a sincronização a anexa ao aviso de nota viva).</summary>
    private static bool AlreadyWarned(PurchaseInvoice invoice, string refusal) =>
        invoice.SapPendingReason?.Contains(refusal, StringComparison.Ordinal) == true;

    /// <summary>
    /// H2: o fornecedor da nota é o do documento (aparado, sem caixa) e, quando a nota tem a chave de acesso
    /// (<c>U_ChaveAcesso</c>), ela é a do documento (sem espaços dos dois lados).
    /// </summary>
    private static bool SameSupplierAndKey(PurchaseInvoice invoice, SapPurchaseInvoiceRef note) =>
        string.Equals(note.CardCode?.Trim(), invoice.CardCode?.Trim(), StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(note.AccessKey)
            || string.Equals(WithoutSpaces(note.AccessKey), WithoutSpaces(invoice.ChaveNFe), StringComparison.Ordinal));

    private static string WithoutSpaces(string? value) =>
        string.Concat((value ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));

    /// <summary>
    /// Linha a linha como multiconjunto (H1), sem depender da ordem: cada linha do documento casa com uma linha do SAP
    /// ainda não usada de mesmo item (aparado, sem caixa), quantidade na <see cref="QuantityTolerance"/> e total da linha na
    /// tolerância de R$ 0,01. Mesma quantidade de linhas dos dois lados.
    /// </summary>
    private static bool SameLines(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines)
    {
        if (sapLines.Count != ordered.Count)
            return false;

        var unused = sapLines.ToList();
        foreach (var line in ordered)
        {
            var match = unused.FindIndex(sapLine =>
                string.Equals(sapLine.ItemCode?.Trim(), line.ItemCode?.Trim(), StringComparison.OrdinalIgnoreCase)
                && sapLine.Quantity is { } quantity && Math.Abs(quantity - line.Quantity) <= QuantityTolerance
                && sapLine.LineTotal is { } lineTotal
                && Math.Abs(lineTotal - line.Total) <= SapSalesInvoiceDraftService.TotalTolerance);
            if (match < 0)
                return false;
            unused.RemoveAt(match);
        }

        return true;
    }

    /// <summary>Σ <c>LineTotal</c> do SAP × Σ das linhas do documento (todas, com e sem cobrança), na tolerância de R$ 0,01.</summary>
    private static bool SameLineSums(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines) =>
        Math.Abs(sapLines.Sum(l => l.LineTotal ?? 0m) - ordered.Sum(l => l.Total)) <= SapSalesInvoiceDraftService.TotalTolerance;

    private static bool SameNumber(PurchaseInvoice invoice, int? serial) =>
        int.TryParse(invoice.TaxDocumentNumber?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        && serial == number;

    private static bool SameSeries(PurchaseInvoice invoice, string? series) =>
        NormalizeSeries(invoice.TaxDocumentSeries) == NormalizeSeries(series);

    private static string NormalizeSeries(string? series)
    {
        var trimmed = (series ?? string.Empty).Trim().TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>
    /// Adota a nota viva da tentativa anterior: nada é criado nem efetivado. O pedido de efetivação incerto do ciclo é o da
    /// adoção (sem ele, um novo com a referência do ciclo); a leitura de volta é a de sempre.
    /// </summary>
    private async Task AdoptAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        PreviousAttempt attempt, SapPurchaseInvoiceRef note, string userName)
    {
        var reference = attempt.Create.Reference;
        var previous = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType, reference);
        var requestKey = previous is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            ? previous.Key
            : await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference, userName, RequestType);
        var draftEntry = attempt.DraftEntry ?? note.DraftKey;

        logger.LogWarning("Nota de entrada {DocEntry} da tentativa {Reference} adotada pelo documento {Key}, sem novo lançamento.",
            note.DocEntry, reference, invoice.Key);
        _posted = new Posted(requestKey, draftEntry, note.DocEntry);
        await ReadBackAsync(invoice, ordered, requestKey, draftEntry,
            new SapDocumentResult(note.DocEntry, note.DocNum, note.DocTotal ?? 0m, note.Serial, note.SeriesStr, []));
    }

    /// <summary>
    /// Esboço aberto de tentativa anterior (nunca efetivado, F1): apagado pela exclusão guardada (nunca apaga uma nota).
    /// Apagou → false (quem chama cria outro do documento atual). O esboço virou nota (antes ou depois do DELETE) → a nota é tratada
    /// como nota viva: adotada (true) se bate, senão <see cref="NoteMismatchMessage"/>. Não apagou → recusa.
    /// </summary>
    private async Task<bool> ReplaceLeftoverDraftAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        SapDraftTarget target, PreviousAttempt attempt, int draftEntry, string userName)
    {
        var reference = attempt.Create.Reference;
        logger.LogWarning("Esboço {DraftEntry} da tentativa {Reference} do documento {Key} sobrou aberto: será trocado.",
            draftEntry, reference, invoice.Key);
        var deleteKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
        NotDeleted? notDeleted;
        try
        {
            notDeleted = await DiscardDraftDetailedAsync(target, draftEntry, reference, userName);
        }
        catch (DefaultException e) when (HasMark(e, DraftBecameNoteMark))
        {
            // Unknown: o ciclo segue aberto (o pedido de efetivação Unknown com a nota já foi gravado).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: UnconfirmedMessage);
            if (await ProbePreviousAttemptAsync(invoice) is { LiveNote: { } live } again && again.Create.Key == attempt.Create.Key)
            {
                if (await AdoptionRefusalAsync(invoice, ordered, live) is { } refusal)
                    throw new DefaultException(refusal);
                await AdoptAsync(invoice, ordered, again, live, userName);
                return true;
            }

            throw;
        }
        catch
        {
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: UnconfirmedMessage);
            throw;
        }

        if (notDeleted is not null)
        {
            // O esboço velho continua lá: não cria outro por cima. Recusa do SAP → o motivo dele e o que fazer (H3); procura
            // ou resposta que falhou → "aguarde e confirme de novo" (fica para a limpeza ou a próxima tentativa).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Failed, draftEntry, error: notDeleted.Reason);
            throw new DefaultException(notDeleted.RefusedBySap
                ? string.Format(DraftDeleteRefusedMessage, draftEntry, notDeleted.Reason.TrimEnd('.', ' '))
                : UnconfirmedMessage);
        }

        await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, draftEntry);
        return false;
    }

    public async Task PostSavedAsync(PurchaseInvoice invoice)
    {
        if (_posted is not { } posted)
            return;

        _posted = null;
        // Quietly: o documento já tem a nota e é ele quem bloqueia um novo lançamento; o pedido é só registro.
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Succeeded, posted.DraftEntry, posted.DocEntry);
    }

    public async Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure)
    {
        if (_posted is not { } posted)
            return false;

        _posted = null;
        // A nota existe no SAP e o documento não a tem: Unknown (com a nota) faz a próxima tentativa adotá-la, nunca lançar.
        logger.LogError(failure, "Nota de entrada {DocEntry} lançada no SAP, mas o documento {Key} não foi gravado.",
            posted.DocEntry, invoice.Key);
        // BR-C1b: o pedido (a faixa do documento) leva só a mensagem de negócio; o texto técnico (EF, banco) fica no log.
        await _core.CloseQuietlyAsync(posted.RequestKey, SapRequestStatus.Unknown, posted.DraftEntry, posted.DocEntry,
            SaveFailedMessage);
        return true;
    }

    // ---------- estornar, cancelar, excluir (spec §6.3, §6.4) ----------

    /// <summary>
    /// <c>PurchaseInvoices(n)/Cancel</c> da nota do documento. O pedido <c>CancelInvoice</c> leva a referência do ciclo
    /// (<see cref="SapDocumentRequestLog.LastOpenCreateAsync"/>, a mesma que a sonda do Confirmar lê): Succeeded, ele
    /// ENCERRA o ciclo e o próximo Confirmar nunca sonda a nota cancelada. Recusa do SAP (título pago, período fechado):
    /// Failed com a mensagem do SAP, relança. Sem resposta: relê OPCH — cancelada (<c>'Y'</c>) vale como sucesso; viva ou
    /// ilegível → Unknown e <see cref="CancelUnconfirmedMessage"/>. A resposta "-5002 já cancelada" o cliente da Service
    /// Layer só aceita depois de reler <c>Cancelled = tYES</c>; aqui ela chega como sucesso (a próxima tentativa depois de
    /// uma gravação do Siagro que falhou cai nela).
    /// </summary>
    public async Task CancelAsync(PurchaseInvoice invoice, string userName)
    {
        _cancelled = null;
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        var docEntry = invoice.SapDocEntry
                       ?? throw new InvalidOperationException("Documento de entrada sem nota no SAP para cancelar.");

        // Sem ciclo aberto (ex.: o cancelamento anterior deu certo no SAP e o Siagro não gravou): referência nova.
        var reference = (await log.LastOpenCreateAsync(invoice.Key, RequestType))?.Reference
                        ?? SapDocumentRequestLog.NewReference();
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CancelInvoice, reference, userName, RequestType);

        try
        {
            await sap.CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, docEntry);
        }
        catch (DefaultException e)
        {
            // O SAP avaliou e recusou: a nota continua viva; a mensagem dele fica na faixa do documento.
            await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, docEntry: docEntry, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "SAP não confirmou o cancelamento da nota de entrada {DocEntry} do documento {Key}.",
                docEntry, invoice.Key);
            if (!await IsCancelledInSapAsync(docEntry))
            {
                // BR-C1b: a faixa mostra só a mensagem de negócio; a exceção foi para o log acima.
                await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, docEntry: docEntry,
                    error: CancelUnconfirmedMessage);
                throw new DefaultException(CancelUnconfirmedMessage);
            }
        }

        // É esta linha que encerra o ciclo para a sonda do Confirmar. Quietly: a nota JÁ está cancelada e o documento tem de
        // acompanhar; se o registro falhar, o ciclo fica aberto e a sonda relê a nota cancelada (nunca a adota) e cria outra.
        await _core.CloseQuietlyAsync(requestKey, SapRequestStatus.Succeeded, docEntry: docEntry);
        _cancelled = new Cancelled(requestKey, docEntry, invoice.SapDocNum);
        logger.LogWarning("Nota de entrada {DocEntry} do documento {Key} cancelada no SAP.", docEntry, invoice.Key);
    }

    /// <summary>Releitura de OPCH depois de um cancelamento sem resposta: só <c>'Y'</c> conta; falha da leitura = não.</summary>
    private async Task<bool> IsCancelledInSapAsync(int docEntry)
    {
        try
        {
            return (await reader.FindByDocEntryAsync(docEntry))?.Canceled == "Y";
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao reler a nota de entrada {DocEntry} depois do cancelamento sem resposta.", docEntry);
            return false;
        }
    }

    /// <summary>
    /// A nota foi cancelada no SAP e a gravação do Siagro falhou (o chamador já fez o rollback): o documento continua
    /// Confirmado apontando a nota cancelada. Rastro em dois lugares: o pedido <c>CancelInvoice</c> (continua Succeeded —
    /// a nota ESTÁ cancelada — com o motivo no erro) e o aviso no documento, gravado à parte. Se até o aviso falhar, a
    /// sincronização (nota cancelada no SAP com o documento Confirmado) ou o próximo Estornar/Cancelar concluem.
    /// </summary>
    public async Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure)
    {
        if (_cancelled is not { } cancelled)
            return;

        _cancelled = null;
        var message = string.Format(CancelNotSavedMessage, cancelled.DocNum ?? cancelled.DocEntry);
        logger.LogError(failure, "Nota de entrada {DocEntry} cancelada no SAP, mas o documento {Key} não foi gravado.",
            cancelled.DocEntry, invoice.Key);
        // BR-C1b: só a mensagem de negócio no pedido; o texto técnico da falha foi para o log acima.
        await _core.CloseQuietlyAsync(cancelled.RequestKey, SapRequestStatus.Succeeded, docEntry: cancelled.DocEntry,
            error: message);

        try
        {
            // O rollback não desfaz o rastreador: descarta tudo e grava só o aviso, relendo o documento.
            db.Context.ChangeTracker.Clear();
            var reloaded = await db.Context.PurchaseInvoices.FirstAsync(i => i.Key == invoice.Key);
            // Commit ambíguo (G5): o banco gravou e o cliente recebeu erro — o documento já não aponta a nota (estornado ou
            // cancelado de verdade). Nada a avisar nele.
            if (reloaded.SapDocEntry != cancelled.DocEntry)
                return;
            PurchaseInvoiceSapTracking.SetPending(reloaded, message, clock.GetLocalNow().DateTime);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível gravar o aviso de nota cancelada no documento {Key}.", invoice.Key);
        }
        finally
        {
            db.Context.ChangeTracker.Clear();
        }
    }

    /// <summary>Excluir o documento Pendente (spec §6.4): o resto da tentativa anterior sai; nota viva → <see cref="LiveNoteOnDeleteMessage"/>.</summary>
    public Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName) =>
        ClearLeftoverAsync(invoice, userName, _ => LiveNoteOnDeleteMessage, "exclua");

    /// <summary>
    /// Cancelar o documento Pendente (G1): o mesmo do Excluir; nota viva de tentativa anterior → <see cref="LiveNoteOnCancelMessage"/>
    /// (cancelar deixaria no SAP uma nota viva sem documento e a chave livre para outro).
    /// </summary>
    public Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName) =>
        ClearLeftoverAsync(invoice, userName, live => string.Format(LiveNoteOnCancelMessage, live.DocNum), "cancele");

    /// <summary>
    /// O resto da tentativa anterior de um documento Pendente que vai sair (Excluir/Cancelar). Sem ciclo aberto, nada
    /// (nenhuma leitura no SAP). Com ciclo: escrita bloqueada recusa; a sonda (só leitura) decide — falha de leitura →
    /// <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/> (nunca segue às cegas); nota viva →
    /// <paramref name="liveNoteRefusal"/>; pedido incerto ainda dentro do tempo mínimo → <see cref="LeftoverUnconfirmedMessage"/>;
    /// esboço aberto → apagado pela exclusão guardada (pedido <c>DeleteDraft</c> com a referência do ciclo; virou nota
    /// antes/depois do DELETE → <paramref name="liveNoteRefusal"/>, ou <see cref="LeftoverUnconfirmedMessage"/> se não deu
    /// para conferir; o SAP recusou o DELETE → <see cref="LeftoverDraftDeleteRefusedMessage"/> com
    /// <paramref name="retryVerb"/>; procura/resposta que falhou → <see cref="DraftNotDeletedMessage"/>). Os textos nunca
    /// mandam "confirmar" nem citam a outra operação (P1).
    /// </summary>
    /// <param name="retryVerb">O verbo da operação no "… de novo" ("exclua", "cancele").</param>
    private async Task ClearLeftoverAsync(PurchaseInvoice invoice, string userName,
        Func<SapPurchaseInvoiceRef, string> liveNoteRefusal, string retryVerb)
    {
        if (await log.LastOpenCreateAsync(invoice.Key, RequestType) is null)
            return;

        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        if (await ProbeForLeftoverAsync(invoice) is not { } attempt)
            return;
        if (attempt.LiveNote is { } live)
            throw new DefaultException(liveNoteRefusal(live));

        // Efetivação (ou criação sem esboço) incerta e recente: pode estar acontecendo agora; nada é apagado.
        var conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
            attempt.Create.Reference);
        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            throw new DefaultException(LeftoverUnconfirmedMessage);
        if (attempt.DraftState != SapDraftState.Open
            && attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
            && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock))
            throw new DefaultException(LeftoverUnconfirmedMessage);

        if (attempt is not { DraftState: SapDraftState.Open, DraftEntry: { } draftEntry })
            return;

        var reference = attempt.Create.Reference;
        var deleteKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, RequestType);
        NotDeleted? notDeleted;
        try
        {
            notDeleted = await DiscardDraftDetailedAsync(TargetOf(invoice), draftEntry, reference, userName);
        }
        catch (DefaultException e) when (HasMark(e, DraftBecameNoteMark))
        {
            // O esboço virou nota (ou não deu para conferir): o ciclo segue aberto; nota viva → a recusa dela.
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: UnconfirmedMessage);
            if (await ProbeForLeftoverAsync(invoice) is { LiveNote: { } becameLive })
                throw new DefaultException(liveNoteRefusal(becameLive));
            throw new DefaultException(LeftoverUnconfirmedMessage);
        }
        catch
        {
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Unknown, draftEntry, error: UnconfirmedMessage);
            throw;
        }

        if (notDeleted is not null)
        {
            // O esboço velho continua lá. Recusa do SAP → o motivo dele e o que fazer; procura ou resposta que falhou →
            // texto neutro (fica para a limpeza ou a próxima tentativa).
            await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Failed, draftEntry, error: notDeleted.Reason);
            throw new DefaultException(notDeleted.RefusedBySap
                ? string.Format(LeftoverDraftDeleteRefusedMessage, draftEntry, notDeleted.Reason.TrimEnd('.', ' '), retryVerb)
                : string.Format(DraftNotDeletedMessage, notDeleted.Reason.TrimEnd('.', ' ')));
        }

        await _core.CloseQuietlyAsync(deleteKey, SapRequestStatus.Succeeded, draftEntry);
    }

    /// <summary>
    /// RR1: só o ciclo mais recente conta, e só quando ainda há algo pendente no SAP — nota viva, esboço aberto, efetivação
    /// ou criação incerta dentro do tempo mínimo. Ciclo que nada mais fecha (criação que expirou sem esboço, esboço que
    /// sumiu) não trava. Sem ciclo aberto, nenhuma leitura no SAP; escrita bloqueada ou leitura que falha → recusa (não
    /// dá para conferir).
    /// </summary>
    public async Task<bool> HasPendingAttemptAsync(PurchaseInvoice invoice)
    {
        if (await log.LastOpenCreateAsync(invoice.Key, RequestType) is null)
            return false;

        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        if (await ProbeForLeftoverAsync(invoice) is not { } attempt)
            return false;
        if (attempt.LiveNote is not null || attempt.DraftState == SapDraftState.Open)
            return true;

        var conversion = await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
            attempt.Create.Reference);
        if (conversion is { Status: SapRequestStatus.Pending or SapRequestStatus.Unknown }
            && !SapSalesInvoiceDraftService.HasSettled(conversion, clock))
            return true;

        return attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown
               && !SapSalesInvoiceDraftService.HasSettled(attempt.Create, clock);
    }

    /// <summary>A sonda para Excluir/Cancelar: falha de leitura vira a recusa de leitura do SAP (G1).</summary>
    private async Task<PreviousAttempt?> ProbeForLeftoverAsync(PurchaseInvoice invoice)
    {
        try
        {
            return await ProbePreviousAttemptAsync(invoice);
        }
        catch (DefaultException e) when (HasMark(e, ProbeReadFailedMark))
        {
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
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
            // Timeout/queda: o esboço pode ter sido criado. Procura pela referência na hora; achou, segue com ele.
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço da nota de entrada {Reference}.", reference);
            SapDocumentResult? found = null;
            try
            {
                found = await sap.FindDraftByReferenceAsync(reference, target.CardCode, SapMarketingDocument.PurchaseInvoice);
            }
            catch (Exception lookup)
            {
                logger.LogError(lookup, "Falha ao procurar o esboço {Reference} depois da criação sem resposta.", reference);
            }

            if (found is null)
            {
                // Unknown, nunca Failed: a próxima tentativa sonda pela referência e espera o tempo mínimo.
                // BR-C1b: só a mensagem de negócio; a exceção foi para o log acima.
                await _core.CloseQuietlyAsync(createKey, SapRequestStatus.Unknown, error: CreateUnconfirmedMessage);
                throw new DefaultException(CreateUnconfirmedMessage);
            }

            created = found;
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
    private async Task<string?> DiscardDraftAsync(SapDraftTarget target, int draftEntry, string reference, string userName) =>
        (await DiscardDraftDetailedAsync(target, draftEntry, reference, userName))?.Reason;

    /// <summary>
    /// <see cref="DiscardDraftAsync"/> dizendo também se o SAP RECUSOU o DELETE (<see cref="NotDeleted.RefusedBySap"/>:
    /// <c>DefaultException</c> do cliente) ou se foi uma procura/resposta que falhou. Esboço virado nota →
    /// a recusa marcada <see cref="DraftBecameNoteMark"/>.
    /// </summary>
    private async Task<NotDeleted?> DiscardDraftDetailedAsync(SapDraftTarget target, int draftEntry, string reference,
        string userName)
    {
        var (readBefore, before) = await NoteOfDraftAsync(target, draftEntry, reference);
        if (!readBefore)
            return new NotDeleted("não foi possível conferir no SAP se o esboço já virou nota; nada apagado.", false);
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
            // Recusa do SAP: o motivo dele (de negócio). Qualquer outra falha (sem resposta, rede): texto de negócio — o
            // motivo vai ao pedido e à mensagem do usuário, e o técnico ficou no log acima (BR-C1b).
            return e is DefaultException
                ? new NotDeleted(e.Message, true)
                : new NotDeleted(DeleteUnansweredReason, false);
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
                    // BR-M3: o número que o usuário vê no SAP é o DocNum; o DocEntry fica no pedido (SapDocEntry) e no log.
                    : $"{UnconfirmedMessage} (o esboço {draftEntry} já tinha virado a nota {note.DocNum ?? note.DocEntry} no SAP, {when})");
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível registrar a nota do esboço {DraftEntry} do documento {Key}.", draftEntry,
                target.DocumentKey);
        }

        throw Marked(DraftBecameNoteMark);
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
        {
            logger.LogError("Efetivação recusada pelo SAP e o esboço {DraftEntry} do documento {Key} não foi apagado: {Reason}",
                draftEntry, invoice.Key, notDeleted);
            return;
        }

        // BE-M1: esboço apagado e nunca efetivado — o ciclo está resolvido e fecha para todos os leitores (sonda do
        // Confirmar, Cancelar/Excluir, sincronização, limpeza): o próprio CreateDraft do ciclo fecha Failed, sem linha nova
        // — a efetivação recusada continua o pedido mais recente e a faixa do documento segue mostrando a recusa do SAP.
        try
        {
            if (await log.LastOfReferenceAsync(invoice.Key, SapRequestOperation.CreateDraft, RequestType, reference) is { } create)
                await _core.CloseQuietlyAsync(create.Key, SapRequestStatus.Failed);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Ciclo do esboço {DraftEntry} do documento {Key} não fechado depois da recusa da efetivação.",
                draftEntry, invoice.Key);
        }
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
        int? draftEntry, SapDocumentResult found)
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
            // Failed: a nota cancelada nunca é adotada por uma tentativa seguinte (nem é "a nota lançada" desta).
            _posted = null;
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

    /// <summary>
    /// Linha do SAP casada pela posição (LineNum = posição em <c>Ordered</c>) conferindo o item ou, sem ela, pelo conteúdo
    /// (item, quantidade e total — BE-I3b); sem casar todas, nada é gravado. Texto que não cabe na coluna fica vazio e o
    /// resultado é false (BE-C1). Também a releitura do imposto pela sincronização (<see cref="SapPurchaseInvoiceSyncService"/>).
    /// </summary>
    internal static bool TryApplyTaxes(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        // LineNum repetido nas linhas lidas: não há como casar com segurança — aviso, nunca exceção.
        if (taxes.Select(t => t.LineNum).Distinct().Count() != taxes.Count)
            return false;

        if (taxes.Count != ordered.Count)
            return false;

        // Pela posição (LineNum = posição em Ordered) e, sem ela, pelo conteúdo (BE-I3b): linha removida e recriada no
        // documento muda a ordem, e a adoção já casou as linhas como multiconjunto.
        if ((MatchByPosition(ordered, taxes) ?? MatchByContent(ordered, taxes)) is not { } matched)
            return false;

        // BE-C1: nenhum texto do SAP vira exceção de banco depois de a nota existir. O que não cabe na coluna (ou não se
        // reconhece) fica vazio e o resultado é "não lido por inteiro" — quem chama confirma com o aviso do imposto.
        var complete = true;
        foreach (var (line, sapLine) in matched)
        {
            line.Cfop = Fit(sapLine.Cfop, CfopMaxLength, ref complete);
            line.SapTaxCode = Fit(sapLine.TaxCode, SapTaxCodeMaxLength, ref complete);
            if (IcmsCstOf(sapLine.CstIcms) is { } icms)
            {
                line.CstIcms = icms.Cst;
                if (icms.Origin is { } origin)
                    line.GoodsOrigin = origin;
            }
            else
            {
                line.CstIcms = null;
                complete = false;
            }
            line.CstPis = Fit(sapLine.CstPis, CstMaxLength, ref complete);
            line.CstCofins = Fit(sapLine.CstCofins, CstMaxLength, ref complete);
            (line.IcmsBase, line.IcmsRate, line.IcmsValue) = Fit(sapLine.Icms, ref complete);
            (line.PisBase, line.PisRate, line.PisValue) = Fit(sapLine.Pis, ref complete);
            (line.CofinsBase, line.CofinsRate, line.CofinsValue) = Fit(sapLine.Cofins, ref complete);
        }

        return complete;
    }

    private static bool SameItem(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Linha i do documento ↔ LineNum i do SAP, conferindo o item; nulo se alguma não casa.</summary>
    private static List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>? MatchByPosition(
        IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        var byLine = taxes.ToDictionary(t => t.LineNum);
        var matched = new List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!byLine.TryGetValue(i, out var sapLine) || !SameItem(sapLine.ItemCode, ordered[i].ItemCode))
                return null;
            matched.Add((ordered[i], sapLine));
        }

        return matched;
    }

    /// <summary>
    /// Como a adoção (<see cref="SameLines"/>): cada linha do documento com uma linha do SAP ainda não usada de mesmo item,
    /// quantidade na <see cref="QuantityTolerance"/> e total na tolerância de R$ 0,01; nulo se alguma não casa.
    /// </summary>
    private static List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>? MatchByContent(
        IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        var unused = taxes.ToList();
        var matched = new List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>();
        foreach (var line in ordered)
        {
            var index = unused.FindIndex(t => SameItem(t.ItemCode, line.ItemCode)
                                              && t.Quantity is { } quantity && Math.Abs(quantity - line.Quantity) <= QuantityTolerance
                                              && t.LineTotal is { } total
                                              && Math.Abs(total - line.Total) <= SapSalesInvoiceDraftService.TotalTolerance);
            if (index < 0)
                return null;
            matched.Add((line, unused[index]));
            unused.RemoveAt(index);
        }

        return matched;
    }

    /// <summary>Maior alíquota que cabe em DECIMAL(7,4) (exclusiva).</summary>
    private const decimal RateLimit = 1_000m;

    /// <summary>Maior base/valor que cabe em DECIMAL(18,2) (exclusivo).</summary>
    private const decimal AmountLimit = 10_000_000_000_000_000m;

    /// <summary>
    /// RR7: base, alíquota e valor do SAP nas colunas do Siagro (DECIMAL(18,2) e DECIMAL(7,4)); o que não cabe fica 0 e
    /// <paramref name="complete"/> = false — nunca uma exceção de banco depois de a nota existir.
    /// </summary>
    private static (decimal Base, decimal Rate, decimal Value) Fit(SapTaxAmount tax, ref bool complete)
    {
        var amountBase = FitNumber(tax.Base, AmountLimit, ref complete);
        var rate = FitNumber(tax.Rate, RateLimit, ref complete);
        var value = FitNumber(tax.Value, AmountLimit, ref complete);
        return (amountBase, rate, value);
    }

    private static decimal FitNumber(decimal value, decimal limit, ref bool complete)
    {
        if (Math.Abs(value) < limit)
            return value;
        complete = false;
        return 0m;
    }

    /// <summary>O texto aparado, se cabe em <paramref name="maxLength"/>; senão nulo e <paramref name="complete"/> = false.</summary>
    private static string? Fit(string? value, int maxLength, ref bool complete)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (trimmed is null || trimmed.Length <= maxLength)
            return trimmed;
        complete = false;
        return null;
    }

    /// <summary>
    /// <c>PCH1.CSTCode</c> no formato do Siagro (BE-C1). O SAP grava "&lt;origem&gt;.&lt;CST&gt;" ("0.51", "0.90"; conferido no
    /// SAP de teste, até 4 caracteres); o Siagro guarda, como o XML do fornecedor e o motor fiscal, o CST (2 dígitos, ou o
    /// CSOSN de 3) em <c>CstIcms</c> e a origem à parte, em <c>GoodsOrigin</c>. Sem ponto, só dígitos que cabem na coluna
    /// valem como estão. Nulo/vazio → (nulo, nulo) — é um valor, não falha. Qualquer outra coisa → nulo (não reconhecido).
    /// </summary>
    internal static (string? Cst, byte? Origin)? IcmsCstOf(string? sapCst)
    {
        if (string.IsNullOrWhiteSpace(sapCst))
            return (null, null);

        var text = sapCst.Trim();
        var dot = text.IndexOf('.');
        if (dot < 0)
            return IsDigits(text) && text.Length is >= 2 and <= CstMaxLength ? (text, null) : null;

        var origin = text[..dot];
        var cst = text[(dot + 1)..];
        if (!IsDigits(cst) || cst.Length is < 2 or > CstMaxLength)
            return null;
        if (origin.Length == 0)
            return (cst, null);
        // Origem da mercadoria: um dígito de 0 a 8 (tabela A do CST).
        return origin.Length == 1 && origin[0] is >= '0' and <= '8' ? (cst, (byte)(origin[0] - '0')) : null;
    }

    private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);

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

        var reason = TwoLiveNotesText(invoice, docNum, others);
        logger.LogError("Documento {Key}: {Reason}", invoice.Key, reason);
        PurchaseInvoiceSapTracking.SetPending(invoice, reason, now);
    }

    /// <summary>O aviso de duas notas vivas: a do documento (<paramref name="docNum"/>) e as outras.</summary>
    internal static string TwoLiveNotesText(PurchaseInvoice invoice, int? docNum, IEnumerable<SapPurchaseInvoiceRef> others) =>
        string.Format(TwoLiveNotesMessage, invoice.TaxDocumentNumber?.Trim(), invoice.TaxDocumentSeries?.Trim(), docNum,
            string.Join(", ", others.Select(n => n.DocNum)));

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

    /// <summary>Utilizações sem cobrança (<c>OUSG.FreeChrgBP = 'Y'</c>) das linhas.</summary>
    private Task<IReadOnlySet<int>> FreeOfChargeAsync(IReadOnlyList<PurchaseInvoiceItem> ordered)
    {
        var usages = ordered.Where(l => l.UsageCode is not null).Select(l => l.UsageCode!.Value).ToList();
        return ReadSapAsync(() => reader.FreeOfChargeUsagesAsync(usages));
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
