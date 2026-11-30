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

    public Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default)
    {
        CreateAttempts++;
        if (FailCreateWith is not null) throw FailCreateWith;

        CreatedDrafts.Add(draft);
        var created = NextDraft
            ?? throw new InvalidOperationException("Programe FakeSapServiceLayerClient.NextDraft antes de criar o esboço.");
        _createdEntries.Add(created.DocEntry);
        return Task.FromResult(created);
    }

    public Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        if (FailDeleteWith is not null) throw FailDeleteWith;

        DeletedDrafts.Add(draftEntry);
        AfterDelete?.Invoke();
        if (InvoiceAfterDelete is not null) InvoiceByReference = InvoiceAfterDelete;
        if (FailFindInvoiceAfterDeleteWith is not null) FailFindInvoiceWith = FailFindInvoiceAfterDeleteWith;
        return Task.CompletedTask;
    }

    public Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default)
    {
        if (FailConvertWith is not null) throw FailConvertWith;

        ConvertedDrafts.Add(draftEntry);
        // O esboço efetivado deixa de estar aberto (o SAP real o fecha).
        if (DraftByReference?.DocEntry == draftEntry) DraftByReference = null;
        if (InvoiceAfterConvert is not null) InvoiceByReference = InvoiceAfterConvert;
        if (ConvertThenFailWith is not null) throw ConvertThenFailWith;
        return Task.CompletedTask;
    }

    public Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default)
    {
        if (FailCancelWith is not null) throw FailCancelWith;

        CancelledInvoices.Add(docEntry);
        return Task.CompletedTask;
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
            ? SapDraftState.Open
            : SapDraftState.NotFound);
    }
}
