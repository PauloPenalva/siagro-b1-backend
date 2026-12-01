using SiagroB1.Domain.Dtos.Sap;

namespace SiagroB1.Domain.Interfaces;

/// <summary>
/// Gravação no SAP Business One pela Service Layer (GAC-1226 parte B). Até aqui o SiagroB1 só LIA
/// o SAP por SQL; este é o único caminho que grava.
/// Contrato de erro: recusa do SAP vira <c>DefaultException("O SAP recusou: ...")</c>; timeout ou
/// falha de conexão numa gravação vira <c>SapResultUnknownException</c> — quem chama procura o
/// documento pela referência gravada em <c>Comments</c> antes de tentar de novo.
/// </summary>
public interface ISapServiceLayerClient
{
    /// <summary><c>POST /Drafts</c> → 201 com o documento completo.</summary>
    Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default);

    /// <summary><c>DELETE /Drafts(n)</c> → 204; 404 também é sucesso (já não existe).</summary>
    Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default);

    /// <summary><c>POST /DraftsService_SaveDraftToDocument</c> → 204, sem corpo.</summary>
    Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default);

    /// <summary>
    /// Esboço de nota ABERTO mais recente cujo <c>Comments</c> contém "SIAGRO {reference}". <paramref name="cardCode"/>
    /// vazio procura só pela referência (limpeza de órfãos: o documento, e com ele o cliente, pode não existir mais).
    /// </summary>
    Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default);

    /// <summary>
    /// Nota mais recente cujo <c>Comments</c> contém "SIAGRO {reference}" (sem o documento de cancelamento).
    /// <paramref name="cardCode"/> vazio procura só pela referência.
    /// </summary>
    Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default);

    /// <summary>
    /// <c>GET Drafts(n)</c> só com <c>DocEntry,DocumentStatus</c>: <c>bost_Open</c> → aberto; outro status → fechado; 404 →
    /// não existe. É o elo esboço → nota que não depende do texto de <c>Comments</c> (alguém pode editá-lo no SAP). Sem
    /// resposta: a mesma falha de conectividade das buscas.
    /// </summary>
    Task<SapDraftState> GetDraftStateAsync(int draftEntry, CancellationToken ct = default);

    /// <summary>
    /// <c>POST Invoices(n)/Cancel</c> → 204, sem corpo. Nota já cancelada (erro -5002 e <c>Cancelled = tYES</c> na releitura)
    /// também é sucesso. Outra recusa: <c>DefaultException("O SAP recusou: ...")</c>; sem resposta: <c>SapResultUnknownException</c>
    /// (quem chama relê a nota no SAP depois).
    /// </summary>
    Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default);

    // ---- Por tipo de documento (GAC-1226: nota de crédito). Implementação padrão: só a nota de saída, pelos métodos acima,
    // para que implementações antigas continuem compilando; o cliente real e o falso de teste sobrescrevem. ----

    /// <summary>
    /// Como <see cref="FindDraftByReferenceAsync(string, string?, CancellationToken)"/>, só esboços do tipo pedido
    /// (<c>DocObjectCode</c>): a referência de uma venda nunca acha esboço de nota de crédito, e vice-versa.
    /// </summary>
    Task<SapDocumentResult?> FindDraftByReferenceAsync(
        string reference, string? cardCode, SapMarketingDocument document, CancellationToken ct = default) =>
        document == SapMarketingDocument.Invoice
            ? FindDraftByReferenceAsync(reference, cardCode, ct)
            : throw new NotSupportedException($"Tipo de documento sem suporte nesta implementação: {document}.");

    /// <summary>
    /// Como <see cref="FindInvoiceByReferenceAsync"/>, para o tipo pedido (<c>Invoices</c> ou <c>CreditNotes</c>). Nunca
    /// devolve o documento de cancelamento (<c>CancelStatus = csCancellation</c>).
    /// </summary>
    Task<SapDocumentResult?> FindDocumentByReferenceAsync(
        SapMarketingDocument document, string reference, string? cardCode, CancellationToken ct = default) =>
        document == SapMarketingDocument.Invoice
            ? FindInvoiceByReferenceAsync(reference, cardCode, ct)
            : throw new NotSupportedException($"Tipo de documento sem suporte nesta implementação: {document}.");

    /// <summary>
    /// Como <see cref="CancelInvoiceAsync"/>, para o tipo pedido (<c>POST CreditNotes(n)/Cancel</c> na nota de crédito). A
    /// regra "-5002 + <c>Cancelled = tYES</c> = já cancelada" é a mesma.
    /// </summary>
    Task CancelDocumentAsync(SapMarketingDocument document, int docEntry, CancellationToken ct = default) =>
        document == SapMarketingDocument.Invoice
            ? CancelInvoiceAsync(docEntry, ct)
            : throw new NotSupportedException($"Tipo de documento sem suporte nesta implementação: {document}.");
}
