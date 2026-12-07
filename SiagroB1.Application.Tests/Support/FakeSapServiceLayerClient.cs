using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// Service Layer de mentira (nenhum teste fala com o SAP). Registra o que foi pedido, devolve o que
/// foi programado e, se houver falha programada, lança a exceção ANTES de registrar a chamada.
/// </summary>
public class FakeSapServiceLayerClient : ISapServiceLayerClient
{
    public List<SapDraftRequest> CreatedDrafts { get; } = [];
    public List<int> DeletedDrafts { get; } = [];
    public List<int> ConvertedDrafts { get; } = [];
    public List<int> CancelledInvoices { get; } = [];

    // ---- Nota de crédito (GAC-1226): a mesma programação, separada da nota de saída ----

    /// <summary>Notas de crédito canceladas.</summary>
    public List<int> CancelledCreditMemos { get; } = [];

    /// <summary>Nota de crédito achada pela referência (<see cref="FindDocumentByReferenceAsync"/>).</summary>
    public SapDocumentResult? CreditMemoByReference { get; set; }

    /// <summary>Esboço de nota de crédito aberto achado pela referência.</summary>
    public SapDocumentResult? CreditMemoDraftByReference { get; set; }

    /// <summary>Nota de crédito que passa a ser achada depois de efetivar um esboço CRIADO como nota de crédito.</summary>
    public SapDocumentResult? CreditMemoAfterConvert { get; set; }

    public Exception? FailCancelCreditMemoWith { get; set; }
    public Exception? FailFindCreditMemoWith { get; set; }
    public Exception? FailFindCreditMemoDraftWith { get; set; }

    /// <summary>Buscas de nota de crédito pela referência, inclusive as que falharam.</summary>
    public int CreditMemoLookups { get; private set; }

    /// <summary>Esboços criados como nota de crédito (pedido completo), em ordem.</summary>
    public IEnumerable<SapDraftRequest> CreatedCreditMemoDrafts =>
        CreatedDrafts.Where(d => IsCreditMemo(d.DocObjectCode));

    // ---- Nota de entrada de terceiro (GAC-1226 fatia 3): a mesma programação da nota de crédito, separada das duas ----

    /// <summary>Notas de entrada canceladas.</summary>
    public List<int> CancelledPurchaseInvoices { get; } = [];

    /// <summary>Devoluções de compra (ORPC) canceladas por <see cref="CancelDocumentAsync"/> (GAC-1226 fatia 5).</summary>
    public List<int> CancelledPurchaseCreditNotes { get; } = [];

    /// <summary>Esboço de devolução de compra aberto achado pela referência (nulo = nenhum).</summary>
    public SapDocumentResult? PurchaseCreditNoteDraftByReference { get; set; }

    /// <summary>Devolução de compra (ORPC) achada pela referência (nulo = nenhuma).</summary>
    public SapDocumentResult? PurchaseCreditNoteByReference { get; set; }

    /// <summary>Referências procuradas como esboço de devolução de compra.</summary>
    public List<string> PurchaseCreditNoteDraftLookups { get; } = [];

    /// <summary>Devolução de compra que passa a ser achada depois de efetivar um esboço CRIADO como nota de crédito de entrada.</summary>
    public SapDocumentResult? PurchaseCreditNoteAfterConvert { get; set; }

    public Exception? FailFindPurchaseCreditNoteWith { get; set; }
    public Exception? FailFindPurchaseCreditNoteDraftWith { get; set; }
    public Exception? FailCancelPurchaseCreditNoteWith { get; set; }

    /// <summary>Cancelamento de devolução de compra que o SAP FAZ mas cuja resposta se perde.</summary>
    public Exception? CancelPurchaseCreditNoteThenFailWith { get; set; }

    /// <summary>Buscas de devolução de compra pela referência, inclusive as que falharam.</summary>
    public int PurchaseCreditNoteLookups { get; private set; }

    /// <summary>Como <see cref="PurchaseInvoiceCancelState"/>, para a ORPC.</summary>
    public Func<int, (bool Exists, string? Canceled)>? PurchaseCreditNoteCancelState { get; set; }

    /// <summary>Esboços criados como nota de crédito de entrada (devolução de compra), em ordem.</summary>
    public IEnumerable<SapDraftRequest> CreatedPurchaseCreditNoteDrafts =>
        CreatedDrafts.Where(d => SapMarketingDocumentInfo.FromDocObjectCode(d.DocObjectCode) == SapMarketingDocument.PurchaseCreditNote);

    private readonly HashSet<int> _purchaseCreditNoteDraftEntries = [];

    /// <summary>Nota de entrada achada pela referência (<see cref="FindDocumentByReferenceAsync"/>).</summary>
    public SapDocumentResult? PurchaseInvoiceByReference { get; set; }

    /// <summary>Esboço de nota de entrada aberto achado pela referência.</summary>
    public SapDocumentResult? PurchaseInvoiceDraftByReference { get; set; }

    /// <summary>Nota de entrada que passa a ser achada depois de efetivar um esboço CRIADO como nota de entrada.</summary>
    public SapDocumentResult? PurchaseInvoiceAfterConvert { get; set; }

    public Exception? FailCancelPurchaseInvoiceWith { get; set; }

    /// <summary>Cancelamento que o SAP FAZ mas cuja resposta se perde: registra o cancelamento e só então lança.</summary>
    public Exception? CancelPurchaseInvoiceThenFailWith { get; set; }

    /// <summary>Gancho depois de o SAP cancelar a nota de entrada (antes de <see cref="CancelPurchaseInvoiceThenFailWith"/>).</summary>
    public Action<int>? AfterCancelPurchaseInvoice { get; set; }

    /// <summary>
    /// Cancelamentos repetidos de nota de entrada já cancelada: o SAP real responde 400 código -5002 e o cliente
    /// (<c>B1SLayerServiceLayerClient.CancelDocumentAsync</c>) relê <c>Cancelled = tYES</c> e devolve normalmente.
    /// </summary>
    public int PurchaseInvoiceCancelsAlreadyClosed { get; private set; }

    public Exception? FailFindPurchaseInvoiceWith { get; set; }
    public Exception? FailFindPurchaseInvoiceDraftWith { get; set; }

    /// <summary>Buscas de nota de entrada pela referência, inclusive as que falharam.</summary>
    public int PurchaseInvoiceLookups { get; private set; }

    /// <summary>
    /// Com valor: a nota e o esboço de nota de entrada só são achados pela referência que o predicado aceita (o SAP real
    /// filtra pelo <c>Comments</c>). Nulo = qualquer referência (o comportamento de sempre).
    /// </summary>
    public Func<string, bool>? PurchaseInvoiceReferenceMatches { get; set; }

    /// <summary>Referências pedidas nas buscas de nota e de esboço de nota de entrada, em ordem.</summary>
    public List<string> PurchaseInvoiceReferencesLookedUp { get; } = [];

    /// <summary>
    /// Revisão final BE-T3: a nota e o esboço de nota de entrada que ESTE falso produziu (esboço criado aqui, nota da
    /// efetivação dele) só são achados pela referência gravada no <c>Comments</c> daquele esboço — como o SAP real, que
    /// filtra pelo <c>Comments</c>. O que o teste programou à mão continua achável por qualquer referência (ou pelo
    /// <see cref="PurchaseInvoiceReferenceMatches"/>). Ligado por padrão no cenário da nota de entrada.
    /// </summary>
    public bool StrictPurchaseReferences { get; set; }

    /// <summary>
    /// Situação da nota de entrada em OPCH pelo DocEntry, para o cancelamento (BE-T3): (existe, CANCELED). Com valor, o
    /// falso recusa cancelar o que não é uma nota viva — DocEntry fora de OPCH ou linha de estorno ('C') — e trata a nota já
    /// cancelada ('Y') como o cliente real trata a resposta -5002 relida como <c>tYES</c>. Nulo = o comportamento de sempre.
    /// </summary>
    public Func<int, (bool Exists, string? Canceled)>? PurchaseInvoiceCancelState { get; set; }

    /// <summary>Comments de cada esboço de nota de entrada criado aqui, pelo DocEntry.</summary>
    private readonly Dictionary<int, string> _purchaseDraftComments = [];

    /// <summary>A nota que a última efetivação de esboço de nota de entrada tornou achável, e o Comments daquele esboço.</summary>
    private (SapDocumentResult Note, string Comments)? _purchaseNoteOfDraft;

    private SapDocumentResult? ByPurchaseInvoiceReference(string reference, SapDocumentResult? programmed)
    {
        PurchaseInvoiceReferencesLookedUp.Add(reference);
        if (programmed is null)
            return null;
        if (StrictPurchaseReferences && ProducedHereComments(programmed) is { } comments)
            return comments.Contains(reference, StringComparison.Ordinal) ? programmed : null;
        return PurchaseInvoiceReferenceMatches is null || PurchaseInvoiceReferenceMatches(reference) ? programmed : null;
    }

    /// <summary>Comments do esboço que produziu <paramref name="programmed"/> aqui (a nota dele); nulo se veio do teste.</summary>
    private string? ProducedHereComments(SapDocumentResult programmed) =>
        _purchaseNoteOfDraft is { } note && ReferenceEquals(note.Note, programmed) ? note.Comments : null;

    /// <summary>Esboços criados como nota de entrada (pedido completo), em ordem.</summary>
    public IEnumerable<SapDraftRequest> CreatedPurchaseInvoiceDrafts =>
        CreatedDrafts.Where(d => SapMarketingDocumentInfo.FromDocObjectCode(d.DocObjectCode) == SapMarketingDocument.PurchaseInvoice);

    private readonly HashSet<int> _purchaseInvoiceDraftEntries = [];

    /// <summary>
    /// Gancho chamado imediatamente antes de registrar a efetivação (depois de <see cref="FailConvertWith"/>), com o
    /// esboço: simula algo que acontece no SAP entre a última conferência e a efetivação (ex.: nota digitada à mão).
    /// </summary>
    public Action<int>? BeforeConvert { get; set; }

    /// <summary>
    /// Rodada residual RR8: efetivar de novo um esboço de nota de entrada JÁ efetivado — o SAP real cria uma SEGUNDA nota viva
    /// (outro DocEntry, mesmo número/série/draftKey). No lugar de <see cref="BeforeConvert"/>, este gancho recebe o esboço; o
    /// cenário da nota de entrada grava a segunda nota no banco do SAP.
    /// </summary>
    public Action<int>? PurchaseDraftConvertedAgain { get; set; }

    /// <summary>Tipo de cada esboço criado, na mesma ordem de <see cref="CreatedDrafts"/>.</summary>
    public List<SapMarketingDocument> CreatedDraftDocuments { get; } = [];

    private readonly HashSet<int> _creditMemoDraftEntries = [];

    private static bool IsCreditMemo(string docObjectCode) =>
        SapMarketingDocumentInfo.FromDocObjectCode(docObjectCode) == SapMarketingDocument.CreditMemo;

    /// <summary>Documento devolvido por <see cref="CreateDraftAsync"/>.</summary>
    public SapDocumentResult? NextDraft { get; set; }
    public SapDocumentResult? InvoiceByReference { get; set; }
    public SapDocumentResult? DraftByReference { get; set; }

    public Exception? FailCreateWith { get; set; }
    public Exception? FailConvertWith { get; set; }
    public Exception? FailDeleteWith { get; set; }
    public Exception? FailFindDraftWith { get; set; }
    public Exception? FailFindInvoiceWith { get; set; }
    public Exception? FailCancelWith { get; set; }

    /// <summary>
    /// Efetivação que o SAP FAZ mas cuja resposta se perde (timeout depois de gravar): registra a efetivação e só
    /// então lança. Diferente de <see cref="FailConvertWith"/>, que lança antes (nada foi efetivado).
    /// </summary>
    public Exception? ConvertThenFailWith { get; set; }

    /// <summary>Nota que passa a ser achada pela referência só depois de uma efetivação (o SAP real é assim).</summary>
    public SapDocumentResult? InvoiceAfterConvert { get; set; }

    /// <summary>
    /// Nota que passa a ser achada pela referência depois de uma exclusão de esboço: a efetivação incerta terminou no
    /// SAP antes do DELETE, que respondeu 404 (= sucesso para o cliente).
    /// </summary>
    public SapDocumentResult? InvoiceAfterDelete { get; set; }

    /// <summary>Gancho depois de uma exclusão de esboço bem-sucedida (ex.: a nota aparece no banco do SAP).</summary>
    public Action? AfterDelete { get; set; }

    /// <summary>Falha que as buscas de nota passam a ter depois de uma exclusão de esboço.</summary>
    public Exception? FailFindInvoiceAfterDeleteWith { get; set; }

    /// <summary>Buscas de nota pela referência, inclusive as que falharam.</summary>
    public int InvoiceLookups { get; private set; }

    /// <summary>Tentativas de criar esboço, inclusive as que falharam (prova que não houve repetição).</summary>
    public int CreateAttempts { get; private set; }

    /// <summary>
    /// Situação programada do esboço pelo DocEntry (<see cref="GetDraftStateAsync"/>). Sem entrada: fechado se foi
    /// efetivado aqui, inexistente se foi apagado, aberto se foi criado aqui (ou é o <see cref="DraftByReference"/>),
    /// inexistente nos demais.
    /// </summary>
    public Dictionary<int, SapDraftState> DraftStates { get; } = [];

    public Exception? FailDraftStateWith { get; set; }

    /// <summary>Leituras da situação do esboço, inclusive as que falharam.</summary>
    public int DraftStateLookups { get; private set; }

    private readonly HashSet<int> _createdEntries = [];

    /// <summary>
    /// Esboço que já existe ABERTO no SAP sem ter sido criado por este falso (documento semeado com <c>SapDraftEntry</c>):
    /// lido como aberto até ser efetivado ou apagado. O "Transmitir" só efetiva esboço lido como aberto.
    /// </summary>
    public void SeedOpenDraft(int draftEntry) => _createdEntries.Add(draftEntry);

    /// <summary>
    /// Como <see cref="SeedOpenDraft"/>, para o esboço de NOTA DE CRÉDITO da devolução confirmada: efetivado, passa a
    /// valer <see cref="CreditMemoAfterConvert"/>.
    /// </summary>
    public void SeedOpenCreditMemoDraft(int draftEntry)
    {
        _createdEntries.Add(draftEntry);
        _creditMemoDraftEntries.Add(draftEntry);
    }

    /// <summary>
    /// Como <see cref="SeedOpenDraft"/>, para o esboço de NOTA DE ENTRADA de terceiro: efetivado, passa a valer
    /// <see cref="PurchaseInvoiceAfterConvert"/>.
    /// </summary>
    public void SeedOpenPurchaseInvoiceDraft(int draftEntry)
    {
        _createdEntries.Add(draftEntry);
        _purchaseInvoiceDraftEntries.Add(draftEntry);
    }

    /// <summary>
    /// Documento devolvido por <see cref="CreateDraftAsync"/> montado a partir do pedido (ex.: um DocEntry por esboço);
    /// tem precedência sobre <see cref="NextDraft"/>.
    /// </summary>
    public Func<SapDraftRequest, SapDocumentResult>? DraftFactory { get; set; }

    /// <summary>Com <see cref="FailCreateWith"/>: só a tentativa de número N (1, 2, ...) falha. Nulo = todas.</summary>
    public int? FailCreateOnAttempt { get; set; }

    public Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default)
    {
        CreateAttempts++;
        if (FailCreateWith is not null && (FailCreateOnAttempt is null || FailCreateOnAttempt == CreateAttempts))
            throw FailCreateWith;

        var kind = SapMarketingDocumentInfo.FromDocObjectCode(draft.DocObjectCode);
        CreatedDrafts.Add(draft);
        CreatedDraftDocuments.Add(kind);
        var created = DraftFactory?.Invoke(draft) ?? NextDraft
            ?? throw new InvalidOperationException("Programe FakeSapServiceLayerClient.NextDraft antes de criar o esboço.");
        _createdEntries.Add(created.DocEntry);
        switch (kind)
        {
            case SapMarketingDocument.Invoice:
                break;
            case SapMarketingDocument.CreditMemo:
                _creditMemoDraftEntries.Add(created.DocEntry);
                break;
            case SapMarketingDocument.PurchaseInvoice:
                _purchaseInvoiceDraftEntries.Add(created.DocEntry);
                _purchaseDraftComments[created.DocEntry] = draft.Comments;
                break;
            case SapMarketingDocument.PurchaseCreditNote:
                _purchaseCreditNoteDraftEntries.Add(created.DocEntry);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(draft), kind, null);
        }
        return Task.FromResult(created);
    }

    /// <summary>Esboços cuja exclusão o SAP recusa (os demais são apagados normalmente).</summary>
    public HashSet<int> FailDeleteEntries { get; } = [];

    public Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        if (FailDeleteWith is not null) throw FailDeleteWith;
        if (FailDeleteEntries.Contains(draftEntry))
            throw new InvalidOperationException($"SAP recusou a exclusão do esboço {draftEntry}.");

        DeletedDrafts.Add(draftEntry);
        AfterDelete?.Invoke();
        if (InvoiceAfterDelete is not null) InvoiceByReference = InvoiceAfterDelete;
        if (FailFindInvoiceAfterDeleteWith is not null) FailFindInvoiceWith = FailFindInvoiceAfterDeleteWith;
        return Task.CompletedTask;
    }

    public Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        if (FailConvertWith is not null) throw FailConvertWith;
        // BE-T3: o SAP não efetiva esboço de nota de entrada que não existe mais (apagado). O esboço já efetivado o SAP
        // efetiva de novo (fato do SAP de teste, restrições globais): isso o falso continua aceitando.
        if (_purchaseInvoiceDraftEntries.Contains(draftEntry) && DeletedDrafts.Contains(draftEntry))
            throw new SiagroB1.Domain.Exceptions.DefaultException($"Esboço {draftEntry} não encontrado no SAP.");

        if (_purchaseInvoiceDraftEntries.Contains(draftEntry) && ConvertedDrafts.Contains(draftEntry)
            && PurchaseDraftConvertedAgain is not null)
            PurchaseDraftConvertedAgain(draftEntry);
        else
            BeforeConvert?.Invoke(draftEntry);
        ConvertedDrafts.Add(draftEntry);
        // O esboço efetivado deixa de estar aberto (o SAP real o fecha).
        if (DraftByReference?.DocEntry == draftEntry) DraftByReference = null;
        if (CreditMemoDraftByReference?.DocEntry == draftEntry) CreditMemoDraftByReference = null;
        if (PurchaseInvoiceDraftByReference?.DocEntry == draftEntry) PurchaseInvoiceDraftByReference = null;
        if (PurchaseCreditNoteDraftByReference?.DocEntry == draftEntry) PurchaseCreditNoteDraftByReference = null;
        if (_purchaseCreditNoteDraftEntries.Contains(draftEntry))
        {
            if (PurchaseCreditNoteAfterConvert is not null) PurchaseCreditNoteByReference = PurchaseCreditNoteAfterConvert;
        }
        else if (_creditMemoDraftEntries.Contains(draftEntry))
        {
            if (CreditMemoAfterConvert is not null) CreditMemoByReference = CreditMemoAfterConvert;
        }
        else if (_purchaseInvoiceDraftEntries.Contains(draftEntry))
        {
            if (PurchaseInvoiceAfterConvert is not null)
            {
                PurchaseInvoiceByReference = PurchaseInvoiceAfterConvert;
                _purchaseNoteOfDraft = _purchaseDraftComments.TryGetValue(draftEntry, out var comments)
                    ? (PurchaseInvoiceAfterConvert, comments)
                    : null;
            }
        }
        else if (InvoiceAfterConvert is not null)
        {
            InvoiceByReference = InvoiceAfterConvert;
        }
        if (ConvertThenFailWith is not null) throw ConvertThenFailWith;
        return Task.CompletedTask;
    }

    public Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default)
    {
        if (FailCancelWith is not null) throw FailCancelWith;

        CancelledInvoices.Add(docEntry);
        return Task.CompletedTask;
    }

    public Task CancelDocumentAsync(SapMarketingDocument document, int docEntry, CancellationToken ct = default)
    {
        switch (document)
        {
            case SapMarketingDocument.Invoice:
                return CancelInvoiceAsync(docEntry, ct);
            case SapMarketingDocument.CreditMemo:
                if (FailCancelCreditMemoWith is not null) throw FailCancelCreditMemoWith;
                CancelledCreditMemos.Add(docEntry);
                return Task.CompletedTask;
            case SapMarketingDocument.PurchaseInvoice:
                if (FailCancelPurchaseInvoiceWith is not null) throw FailCancelPurchaseInvoiceWith;
                if (PurchaseInvoiceCancelState?.Invoke(docEntry) is { } state)
                {
                    // BE-T3: só a nota viva se cancela; a cancelada responde -5002 e o cliente a aceita relida como tYES.
                    if (!state.Exists || state.Canceled == "C")
                        throw new SiagroB1.Domain.Exceptions.DefaultException(
                            $"O documento {docEntry} não pode ser cancelado (não é uma nota de entrada viva).");
                    if (state.Canceled == "Y")
                    {
                        PurchaseInvoiceCancelsAlreadyClosed++;
                        return Task.CompletedTask;
                    }
                }
                if (CancelledPurchaseInvoices.Contains(docEntry))
                {
                    // 400 -5002 "já fechada": o cliente real relê Cancelled = tYES e devolve normalmente.
                    PurchaseInvoiceCancelsAlreadyClosed++;
                    return Task.CompletedTask;
                }
                CancelledPurchaseInvoices.Add(docEntry);
                AfterCancelPurchaseInvoice?.Invoke(docEntry);
                if (CancelPurchaseInvoiceThenFailWith is not null) throw CancelPurchaseInvoiceThenFailWith;
                return Task.CompletedTask;
            case SapMarketingDocument.PurchaseCreditNote:
                if (FailCancelPurchaseCreditNoteWith is not null) throw FailCancelPurchaseCreditNoteWith;
                if (PurchaseCreditNoteCancelState?.Invoke(docEntry) is { } creditState)
                {
                    if (!creditState.Exists || creditState.Canceled == "C")
                        throw new SiagroB1.Domain.Exceptions.DefaultException(
                            $"O documento {docEntry} não pode ser cancelado (não é uma devolução de compra viva).");
                    if (creditState.Canceled == "Y")
                        return Task.CompletedTask;
                }
                if (CancelledPurchaseCreditNotes.Contains(docEntry))
                    return Task.CompletedTask;
                CancelledPurchaseCreditNotes.Add(docEntry);
                if (CancelPurchaseCreditNoteThenFailWith is not null) throw CancelPurchaseCreditNoteThenFailWith;
                return Task.CompletedTask;
            default:
                throw new ArgumentOutOfRangeException(nameof(document), document, null);
        }
    }

    public Task<SapDocumentResult?> FindDraftByReferenceAsync(
        string reference, string? cardCode, SapMarketingDocument document, CancellationToken ct = default) =>
        document switch
        {
            SapMarketingDocument.Invoice => FindDraftByReferenceAsync(reference, cardCode, ct),
            SapMarketingDocument.CreditMemo => FailFindCreditMemoDraftWith is not null
                ? throw FailFindCreditMemoDraftWith
                : Task.FromResult(CreditMemoDraftByReference),
            SapMarketingDocument.PurchaseInvoice => FailFindPurchaseInvoiceDraftWith is not null
                ? throw FailFindPurchaseInvoiceDraftWith
                : Task.FromResult(ByPurchaseInvoiceReference(reference, PurchaseInvoiceDraftByReference)),
            SapMarketingDocument.PurchaseCreditNote => FindPurchaseCreditNoteDraft(reference),
            _ => throw new ArgumentOutOfRangeException(nameof(document), document, null),
        };

    public Task<SapDocumentResult?> FindDocumentByReferenceAsync(
        SapMarketingDocument document, string reference, string? cardCode, CancellationToken ct = default)
    {
        switch (document)
        {
            case SapMarketingDocument.Invoice:
                return FindInvoiceByReferenceAsync(reference, cardCode, ct);
            case SapMarketingDocument.CreditMemo:
                CreditMemoLookups++;
                return FailFindCreditMemoWith is not null ? throw FailFindCreditMemoWith : Task.FromResult(CreditMemoByReference);
            case SapMarketingDocument.PurchaseInvoice:
                PurchaseInvoiceLookups++;
                return FailFindPurchaseInvoiceWith is not null
                    ? throw FailFindPurchaseInvoiceWith
                    : Task.FromResult(ByPurchaseInvoiceReference(reference, PurchaseInvoiceByReference));
            case SapMarketingDocument.PurchaseCreditNote:
                PurchaseCreditNoteLookups++;
                return FailFindPurchaseCreditNoteWith is not null
                    ? throw FailFindPurchaseCreditNoteWith
                    : Task.FromResult(PurchaseCreditNoteByReference);
            default:
                throw new ArgumentOutOfRangeException(nameof(document), document, null);
        }
    }

    private Task<SapDocumentResult?> FindPurchaseCreditNoteDraft(string reference)
    {
        PurchaseCreditNoteDraftLookups.Add(reference);
        if (FailFindPurchaseCreditNoteDraftWith is not null) throw FailFindPurchaseCreditNoteDraftWith;
        return Task.FromResult(PurchaseCreditNoteDraftByReference);
    }

    public Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
        FailFindDraftWith is not null ? throw FailFindDraftWith : Task.FromResult(DraftByReference);

    public Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default)
    {
        InvoiceLookups++;
        return FailFindInvoiceWith is not null ? throw FailFindInvoiceWith : Task.FromResult(InvoiceByReference);
    }

    public Task<SapDraftState> GetDraftStateAsync(int draftEntry, CancellationToken ct = default)
    {
        DraftStateLookups++;
        if (FailDraftStateWith is not null) throw FailDraftStateWith;

        if (DraftStates.TryGetValue(draftEntry, out var programmed)) return Task.FromResult(programmed);
        if (ConvertedDrafts.Contains(draftEntry)) return Task.FromResult(SapDraftState.Closed);
        if (DeletedDrafts.Contains(draftEntry)) return Task.FromResult(SapDraftState.NotFound);
        return Task.FromResult(_createdEntries.Contains(draftEntry) || DraftByReference?.DocEntry == draftEntry
            || CreditMemoDraftByReference?.DocEntry == draftEntry
            || PurchaseInvoiceDraftByReference?.DocEntry == draftEntry
            || PurchaseCreditNoteDraftByReference?.DocEntry == draftEntry
            ? SapDraftState.Open
            : SapDraftState.NotFound);
    }
}
