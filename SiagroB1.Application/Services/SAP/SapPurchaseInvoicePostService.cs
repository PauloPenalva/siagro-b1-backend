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
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Confirmar o Documento de Entrada acompanhado em SAPB1 lança a nota do fornecedor no SAP (GAC-1226 fatia 3, spec §6.2):
/// esboço <c>oPurchaseInvoices</c> pela Service Layer, conferência do total, efetivação pelo núcleo da venda
/// (<see cref="SapDraftConversionCore"/>) e leitura de volta, por SQL, do que o SAP calculou (OPCH/PCH1/PCH4).
/// O ciclo no SAP (sonda, criação, exclusão guardada, efetivação, cancelamento) é o <see cref="SapPurchaseInvoiceDocumentCycle"/>
/// e a leitura de volta, o <see cref="SapPurchaseInvoiceReadBack"/>; aqui ficam as regras do Terceiro (duplicidade,
/// o que impede adotar, número/série/fornecedor/chave).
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
    ILogger<SapPurchaseInvoicePostService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapRuralProducerNoteRule? ruralProducers = null)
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

    /// <summary>
    /// Outro documento do Siagro com a nota de entrada (OPCH) <paramref name="docEntry"/>; estática para o teste de tradução.
    /// A devolução de compra guarda em <c>SapDocEntry</c> o DocEntry da ORPC, sequência própria do SAP: o mesmo número
    /// numa devolução não é esta nota e fica de fora (GAC-1226 fatia 5).
    /// </summary>
    internal static IQueryable<PurchaseInvoice> LinkedToAnotherDocumentQuery(AppDbContext db, int docEntry, Guid documentKey) =>
        db.PurchaseInvoices.AsNoTracking().Where(p => p.SapDocEntry == docEntry && p.Key != documentKey && !p.IsNfeReturn);

    /// <summary>
    /// <see cref="NoteOfAnotherDocumentMessage"/> quando a nota já é de outro documento não cancelado do Siagro; senão nulo.
    /// O Cancelar tira o <c>SapDocEntry</c> do documento: o cancelado nunca aparece aqui.
    /// </summary>
    internal static async Task<string?> AnotherDocumentRefusalAsync(AppDbContext db, int docEntry, int docNum,
        Guid documentKey, CancellationToken ct = default)
    {
        // Projeção com a linha inteira: documento sem número interno (nulo) continua sendo "outro documento" (H3).
        var linked = await LinkedToAnotherDocumentQuery(db, docEntry, documentKey)
            .Select(p => new { p.InvoiceNumber }).FirstOrDefaultAsync(ct);
        return linked is null
            ? null
            : string.Format(CultureInfo.InvariantCulture, NoteOfAnotherDocumentMessage, docNum,
                string.IsNullOrWhiteSpace(linked.InvoiceNumber) ? "sem número" : linked.InvoiceNumber.Trim());
    }

    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.Cfop"/>; ver <see cref="SapPurchaseInvoiceReadBack.CfopMaxLength"/>.</summary>
    internal const int CfopMaxLength = SapPurchaseInvoiceReadBack.CfopMaxLength;

    /// <summary>Ver <see cref="SapPurchaseInvoiceReadBack.SapTaxCodeMaxLength"/>.</summary>
    internal const int SapTaxCodeMaxLength = SapPurchaseInvoiceReadBack.SapTaxCodeMaxLength;

    /// <summary>Ver <see cref="SapPurchaseInvoiceReadBack.CstMaxLength"/>.</summary>
    internal const int CstMaxLength = SapPurchaseInvoiceReadBack.CstMaxLength;

    /// <summary>Ver <see cref="SapPurchaseInvoiceReadBack.QuantityTolerance"/>.</summary>
    internal const decimal QuantityTolerance = SapPurchaseInvoiceReadBack.QuantityTolerance;

    /// <summary>Ver <see cref="SapPurchaseInvoiceReadBack.TryApplyTaxes"/> (também a releitura pela sincronização).</summary>
    internal static bool TryApplyTaxes(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes) =>
        SapPurchaseInvoiceReadBack.TryApplyTaxes(ordered, taxes);

    /// <summary>Ver <see cref="SapPurchaseInvoiceReadBack.IcmsCstOf"/>.</summary>
    internal static (string? Cst, byte? Origin)? IcmsCstOf(string? sapCst) => SapPurchaseInvoiceReadBack.IcmsCstOf(sapCst);

    /// <summary>
    /// O que a tentativa anterior deste documento deixou no SAP (<see cref="ProbePreviousAttemptAsync"/>).
    /// </summary>
    /// <param name="Create">O pedido de criação do ciclo aberto: a referência dele é a que a sonda usou.</param>
    /// <param name="DraftEntry">O esboço do ciclo: o do pedido ou, sem ele (timeout na criação), o achado pela referência.</param>
    /// <param name="LiveNote">A nota VIVA do ciclo (relida em OPCH pelo DocEntry); cancelada nunca aparece aqui.</param>
    /// <param name="DraftState">Situação do esboço pelo DocEntry; <see cref="SapDraftState.NotFound"/> sem esboço conhecido.</param>
    internal sealed record PreviousAttempt(SapDocumentRequest Create, int? DraftEntry, SapPurchaseInvoiceRef? LiveNote,
        SapDraftState DraftState);

    /// <summary>Os textos do Terceiro ("confirme de novo") no ciclo.</summary>
    private static readonly SapPurchaseInvoiceCycleTexts CycleTexts = new(UnconfirmedMessage, NoDraftMessage,
        CreateUnconfirmedMessage, SaveFailedMessage, CancelledNoteMessage, DraftDeleteRefusedMessage, AdoptOnlyNoLiveNoteMessage,
        CancelUnconfirmedMessage);

    /// <summary>Os textos do Excluir/Cancelar do documento Pendente do Terceiro.</summary>
    private static readonly SapPurchaseInvoiceCycleLeftoverTexts LeftoverTexts = new(LiveNoteOnDeleteMessage,
        LeftoverDraftDeleteRefusedMessage, DraftNotDeletedMessage, LeftoverUnconfirmedMessage);

    /// <summary>O ciclo da nota de entrada no SAP (sonda, criação, exclusão guardada, efetivação, cancelamento), sem DI.</summary>
    private readonly SapPurchaseInvoiceDocumentCycle _cycle =
        new(db, sap, log, options, reader, clock, logger, draftKeyLookup, CycleTexts);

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

    /// <summary>
    /// Lança no SAP? O Terceiro de produtor rural na filial que emite contra-nota fica só no Siagro (fatia 4, spec §6.1).
    /// A exclusão está aqui e não em <c>IsTrackedKind</c>: este é estático e a sincronização o usa para documentos que já
    /// têm nota no SAP, que continuam acompanhados mesmo que o grupo do parceiro mude depois.
    /// </summary>
    public async Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) =>
        gate.IsSapB1 && PurchaseInvoiceSapTracking.IsTrackedKind(invoice)
                     && await gate.IsThirdPartyEntryActiveAsync(invoice.BranchCode)
                     && !(ruralProducers is not null && await ruralProducers.StaysInSiagroAsync(invoice));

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
            await _cycle.EnsureAttemptCanContinueAsync(invoice, attempt, live => AdoptionRefusalAsync(invoice, ordered, live));

        // Adoção (F3/F4): a nota já existe e acabou de ser conferida contra o documento (número, série, linhas, total,
        // não vinculada a outro documento). As regras que só valem para CRIAR (unidade de estoque, data, montagem do
        // esboço) não barram a nota que já está lá, e outra nota viva digitada à mão não recusa: o PostAsync adota a do
        // documento e confirma com o aviso que cita as duas (TwoLiveNotesMessage).
        if (attempt?.LiveNote is not null)
            return;

        // Entrega futura: sem a nota da NF mãe a remessa não tem o que citar. Antes de qualquer gravação no SAP.
        var (role, motherDocEntry) = await FutureDeliveryAsync(invoice);
        SapPurchaseInvoicePostingRules.EnsureFutureDelivery(role, motherDocEntry);

        // Em SAPB1 o parceiro vem do banco do SAP: falha dele é a mesma recusa de leitura das outras.
        var supplierTaxId = (await _cycle.ReadSapAsync(() => partners.GetByIdAsync(invoice.CardCode!)))?.TaxId;
        var itemCodes = ordered.Where(l => !string.IsNullOrWhiteSpace(l.ItemCode)).Select(l => l.ItemCode!.Trim()).ToList();
        var uoms = await _cycle.ReadSapAsync(() => reader.InventoryUomsAsync(itemCodes));

        SapPurchaseInvoicePostingRules.Ensure(invoice, ordered, supplierTaxId, uoms,
            SapSalesInvoiceIssueService.BrasiliaToday(clock));

        // As recusas de formato do esboço (número/série não numéricos, filial sem depósito) também antes de qualquer
        // efeito: o esboço é montado de prova, com uma referência que não vai a lugar nenhum.
        SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, await _cycle.BranchAsync(invoice.BranchCode),
            SapDocumentRequestLog.NewReference(), null, role, motherDocEntry);

        await EnsureNoDuplicateAsync(invoice);
    }

    public async Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName,
        bool adoptOnly = false)
    {
        _cycle.ForgetPosted();
        if (options.WriteBlockReason is { } blocked)
            throw new DefaultException(blocked);

        // Leituras ANTES de criar: uma falha delas não deixa esboço para trás.
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(lines);
        var branch = await _cycle.BranchAsync(invoice.BranchCode);
        var vehicleState = await _cycle.VehicleStateAsync(invoice.TruckCode);
        var freeOfCharge = await _cycle.FreeOfChargeAsync(ordered);
        var target = _cycle.TargetOf(invoice);
        var (role, motherDocEntry) = await FutureDeliveryAsync(invoice);

        // A tentativa anterior (resultado incerto ou gravação do Siagro que falhou) decide antes de criar outro esboço.
        var previous = await ProbePreviousAttemptAsync(invoice);
        // Só adoção (K1): a nota pode ter sumido depois do EnsureCanPostAsync — recusa ANTES de qualquer pedido ou escrita.
        if (adoptOnly && previous?.LiveNote is null)
            throw new DefaultException(AdoptOnlyNoLiveNoteMessage);
        // Só para quem vai criar a nota (a que já está no SAP é adotada como estiver), e antes de apagar o esboço que sobrou.
        if (previous?.LiveNote is null)
            SapPurchaseInvoicePostingRules.EnsureFutureDelivery(role, motherDocEntry);
        if (previous is { } attempt)
        {
            await _cycle.EnsureAttemptCanContinueAsync(invoice, attempt, live => AdoptionRefusalAsync(invoice, ordered, live));
            if (attempt.LiveNote is { } live)
            {
                await AdoptAsync(invoice, ordered, attempt, live, userName);
                return;
            }

            if (attempt is { DraftState: SapDraftState.Open, DraftEntry: { } open })
            {
                // F1: esboço aberto de tentativa anterior NUNCA é efetivado (o documento Pendente pode ter mudado em
                // qualquer campo): exclusão guardada e esboço novo montado do documento atual.
                if (await _cycle.ReplaceLeftoverDraftAsync(invoice, target, attempt, open, userName,
                        note => AdoptionRefusalAsync(invoice, ordered, note),
                        note => AdoptAsync(invoice, ordered, attempt, note, userName)))
                    return;
            }
            else if (attempt.Create.Status is SapRequestStatus.Pending or SapRequestStatus.Unknown)
            {
                // Passado o tempo mínimo (EnsureAttemptCanContinueAsync) sem esboço nem nota: a criação não aconteceu.
                await _cycle.CloseCreateDidNotHappenAsync(attempt);
            }
        }

        var reference = SapDocumentRequestLog.NewReference();
        var draft = SapPurchaseInvoiceDraftBuilder.Build(invoice, ordered, branch, reference, vehicleState, role,
            motherDocEntry);
        // Utilização sem cobrança (remessa): DocTotal 0 com LineTotal cheio (sondagem §4.1).
        var draftEntry = await _cycle.CreateDraftAsync(target, draft,
            created => SapPurchaseInvoiceTotalCheck.Evaluate(created, ordered, freeOfCharge), reference, userName);
        await ConvertAndReadBackAsync(invoice, ordered, target, draftEntry, reference, userName);
    }

    /// <summary>
    /// Efetiva o esboço pelo ciclo (com a duplicidade reconferida imediatamente antes) e lê de volta. O lançamento fica
    /// memorizado assim que a nota é achada: o que lançar depois disso deixa o rastro "nota existe, Siagro não gravou".
    /// </summary>
    private async Task ConvertAndReadBackAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        SapDraftTarget target, int draftEntry, string reference, string userName)
    {
        // Imediatamente antes de efetivar (Review Focus 2): a mesma procura de duplicidade. Achou → esboço apagado, recusa.
        async Task RecheckDuplicateAsync()
        {
            var duplicates = await DuplicatesAsync(invoice);
            if (duplicates.Count == 0)
                return;

            logger.LogWarning("Nota {Number}/{Series} do fornecedor {CardCode} digitada no SAP antes da efetivação do esboço {DraftEntry}.",
                invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.CardCode, draftEntry);
            await _cycle.DiscardDraftWithRequestAsync(target, draftEntry, reference, userName);
            throw new DefaultException(DuplicateText(invoice, duplicates));
        }

        var (requestKey, found) = await _cycle.ConvertAsync(invoice, target, draftEntry, reference, userName,
            RecheckDuplicateAsync);
        await ReadBackAsync(invoice, ordered, requestKey, draftEntry, found);
    }

    // ---------- entrega futura (GAC-1226 parte B, spec §10.1) ----------

    /// <summary>
    /// O papel que vai ao SAP e, na remessa, a nota da NF mãe. Com a entrega futura desligada o papel gravado fica no banco
    /// mas não muda o esboço. A mãe que deixou de estar Confirmada (cancelada no SAP) não tem nota para citar.
    /// </summary>
    private async Task<(PurchaseFutureDeliveryRole Role, int? MotherDocEntry)> FutureDeliveryAsync(PurchaseInvoice invoice)
    {
        var role = invoice.FutureDeliveryRole;
        if (role == PurchaseFutureDeliveryRole.None
            || await PurchaseCoverageSettings.TryReadAsync(db.Context, gate.IsSapB1) is null)
            return (PurchaseFutureDeliveryRole.None, null);

        if (role != PurchaseFutureDeliveryRole.Remittance || invoice.PurchaseInvoiceOriginKey is not { } motherKey)
            return (role, null);

        return (role, await MotherSapDocEntryQuery(db.Context, motherKey).FirstOrDefaultAsync());
    }

    /// <summary>A nota da NF mãe Confirmada no SAP; estática para o teste de tradução.</summary>
    internal static IQueryable<int?> MotherSapDocEntryQuery(AppDbContext db, Guid motherKey) =>
        db.PurchaseInvoices.AsNoTracking()
            .Where(p => p.Key == motherKey && p.InvoiceStatus == InvoiceStatus.Confirmed)
            .Select(p => p.SapDocEntry);

    // ---------- tentativa anterior (resultado incerto) ----------

    /// <summary>
    /// O que a tentativa anterior deixou no SAP (<see cref="SapPurchaseInvoiceDocumentCycle.ProbePreviousAttemptAsync"/>):
    /// pela referência e pelo esboço DELA, só leitura; falha de leitura → <see cref="UnconfirmedMessage"/>.
    /// </summary>
    internal Task<PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice invoice) =>
        _cycle.ProbePreviousAttemptAsync(invoice);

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
        string? refusal;
        IReadOnlySet<int> freeOfCharge;
        IReadOnlyList<SapPurchaseLineAmount> sapLines;
        try
        {
            refusal = await AnotherDocumentRefusalAsync(db.Context, note.DocEntry, note.DocNum, invoice.Key);
            freeOfCharge = await _cycle.FreeOfChargeAsync(ordered);
            sapLines = await reader.ReadLineAmountsAsync(note.DocEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a nota {DocEntry} da tentativa anterior do documento {Key}.", note.DocEntry,
                invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (refusal is not null)
        {
            // BE-M6: a sincronização repete a conferência a cada rodada; o alerta só quando o aviso ainda não diz isso.
            logger.Log(AlreadyWarned(invoice, refusal) ? LogLevel.Debug : LogLevel.Error,
                "Nota de entrada {DocEntry} da tentativa anterior do documento {Key} recusada: {Reason}",
                note.DocEntry, invoice.Key, refusal);
            return refusal;
        }

        if (SameSupplierAndKey(invoice, note)
            && SameNumber(invoice, note.Serial) && SameSeries(invoice, note.SeriesStr)
            && SapPurchaseInvoiceReadBack.SameLines(ordered, sapLines)
            // Sempre (P3): as tolerâncias por linha podem somar; com DocTotal nulo no banco do SAP é a única conferência
            // do total. Com DocTotal, a regra da Task 4 repete esta e compara o cabeçalho.
            && SapPurchaseInvoiceReadBack.SameLineSums(ordered, sapLines)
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
    /// Adota a nota viva da tentativa anterior: nada é criado nem efetivado (o pedido é o do ciclo,
    /// <see cref="SapPurchaseInvoiceDocumentCycle.AdoptionRequestAsync"/>); a leitura de volta é a de sempre.
    /// </summary>
    private async Task AdoptAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> ordered,
        PreviousAttempt attempt, SapPurchaseInvoiceRef note, string userName)
    {
        var requestKey = await _cycle.AdoptionRequestAsync(invoice, attempt, note, userName);
        await ReadBackAsync(invoice, ordered, requestKey, attempt.DraftEntry ?? note.DraftKey,
            new SapDocumentResult(note.DocEntry, note.DocNum, note.DocTotal ?? 0m, note.Serial, note.SeriesStr, []));
    }

    public Task PostSavedAsync(PurchaseInvoice invoice) => _cycle.PostSavedAsync();

    public Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure) =>
        _cycle.PostNotSavedAsync(invoice, failure);

    // ---------- estornar, cancelar, excluir (spec §6.3, §6.4) ----------

    /// <summary>
    /// <c>PurchaseInvoices(n)/Cancel</c> da nota do documento (<see cref="SapPurchaseInvoiceDocumentCycle.CancelNoteAsync"/>):
    /// Succeeded encerra o ciclo; recusa do SAP relança; sem resposta e nota ainda viva → <see cref="CancelUnconfirmedMessage"/>.
    /// </summary>
    public Task CancelAsync(PurchaseInvoice invoice, string userName) => _cycle.CancelNoteAsync(invoice, userName);

    /// <summary>
    /// A nota foi cancelada no SAP e a gravação do Siagro falhou: rastro no pedido e aviso
    /// <see cref="CancelNotSavedMessage"/> no documento (<see cref="SapPurchaseInvoiceDocumentCycle.CancelNotSavedAsync"/>).
    /// </summary>
    public Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure) =>
        _cycle.CancelNotSavedAsync(invoice, failure, CancelNotSavedMessage);

    /// <summary>Excluir o documento Pendente (spec §6.4): o resto da tentativa anterior sai; nota viva → <see cref="LiveNoteOnDeleteMessage"/>.</summary>
    public Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName) =>
        _cycle.ClearLeftoverAsync(invoice, userName, _ => LeftoverTexts.LiveNoteOnDelete, "exclua", LeftoverTexts);

    /// <summary>
    /// Cancelar o documento Pendente (G1): o mesmo do Excluir; nota viva de tentativa anterior → <see cref="LiveNoteOnCancelMessage"/>
    /// (cancelar deixaria no SAP uma nota viva sem documento e a chave livre para outro).
    /// </summary>
    public Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName) =>
        _cycle.ClearLeftoverAsync(invoice, userName, live => string.Format(LiveNoteOnCancelMessage, live.DocNum), "cancele",
            LeftoverTexts);

    /// <summary>RR1: ver <see cref="SapPurchaseInvoiceDocumentCycle.HasPendingAttemptAsync"/>.</summary>
    public Task<bool> HasPendingAttemptAsync(PurchaseInvoice invoice) => _cycle.HasPendingAttemptAsync(invoice);

    // ---------- duplicidade ----------

    private async Task EnsureNoDuplicateAsync(PurchaseInvoice invoice)
    {
        var duplicates = await DuplicatesAsync(invoice);
        if (duplicates.Count > 0)
            throw new DefaultException(DuplicateText(invoice, duplicates));
    }

    /// <summary>
    /// O que impede lançar: as <see cref="LiveNotesAsync"/> mais as notas vivas do fornecedor com a chave de acesso do
    /// documento — a digitada à mão no SAP pode ter outro número, série ou modelo (GAC-1226 A2). Só vale antes de o
    /// documento ter nota. O aviso de duas notas vivas não usa esta procura: a sincronização o relê só pelo número e tiraria
    /// o aviso dado pela chave.
    /// </summary>
    private async Task<IReadOnlyList<SapPurchaseInvoiceRef>> DuplicatesAsync(PurchaseInvoice invoice)
    {
        var notes = await LiveNotesAsync(invoice);
        var accessKey = WithoutSpaces(invoice.ChaveNFe);
        if (accessKey.Length == 0)
            return notes;

        var sameKey = await _cycle.ReadSapAsync(() => reader.AllLiveByAccessKeyAsync(invoice.CardCode!, accessKey));
        return notes.Concat(sameKey).DistinctBy(n => n.DocEntry).OrderBy(n => n.DocEntry).ToList();
    }

    /// <summary>Notas vivas em OPCH do mesmo fornecedor, número, série e modelo (canceladas e estornos ignorados).</summary>
    private Task<IReadOnlyList<SapPurchaseInvoiceRef>> LiveNotesAsync(PurchaseInvoice invoice)
    {
        // Número numérico garantido pelas regras e pelo esboço de prova de EnsureCanPostAsync.
        var number = int.Parse(invoice.TaxDocumentNumber!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
        return _cycle.ReadSapAsync(() =>
            reader.FindLiveBySupplierNoteAsync(invoice.CardCode!, number, invoice.TaxDocumentSeries!.Trim()));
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
            await _cycle.FailPostedAsync(requestKey, draftEntry, found.DocEntry, message);
            throw new DefaultException(message);
        }

        invoice.SapDraftEntry = draftEntry;
        invoice.SapDocEntry = found.DocEntry;
        invoice.SapDocNum = note?.DocNum ?? found.DocNum;

        var now = clock.GetLocalNow().DateTime;
        PurchaseInvoiceSapTracking.ClearPending(invoice);
        if (note is null || taxes is null || !SapPurchaseInvoiceReadBack.TryApplyTaxes(ordered, taxes))
        {
            logger.LogWarning("Imposto da nota de entrada {DocEntry} não gravado no documento {Key}.", found.DocEntry, invoice.Key);
            PurchaseInvoiceSapTracking.SetPending(invoice, TaxReadFailedMessage, now);
        }

        await WarnOtherLiveNotesAsync(invoice, found.DocEntry, invoice.SapDocNum, now);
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

        var reason = TwoLiveNotesText(invoice, docNum, others);
        logger.LogError("Documento {Key}: {Reason}", invoice.Key, reason);
        PurchaseInvoiceSapTracking.SetPending(invoice, reason, now);
    }

    /// <summary>O aviso de duas notas vivas: a do documento (<paramref name="docNum"/>) e as outras.</summary>
    internal static string TwoLiveNotesText(PurchaseInvoice invoice, int? docNum, IEnumerable<SapPurchaseInvoiceRef> others) =>
        string.Format(TwoLiveNotesMessage, invoice.TaxDocumentNumber?.Trim(), invoice.TaxDocumentSeries?.Trim(), docNum,
            string.Join(", ", others.Select(n => n.DocNum)));
}
