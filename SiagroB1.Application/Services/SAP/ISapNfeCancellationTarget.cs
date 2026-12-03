using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// O que a máquina do cancelamento pelo TaxPlus (<see cref="SapNfeCancellationCore{TDocument}"/>) precisa do documento do
/// Siagro: o documento de saída (venda e devolução) ou a contra-nota do produtor.
/// </summary>
internal interface ISapNfeCancellationTarget<TDocument> where TDocument : class, INfeDocument
{
    /// <summary>Documento do SAP (decide a Service Layer, o lote do TaxPlus e a tabela lida: OINV/ORIN/OPCH).</summary>
    SapMarketingDocument KindOf(TDocument document);

    /// <summary>Tipo dos pedidos do documento no registro (<see cref="SapDocumentRequestLog"/>).</summary>
    SapRequestDocumentType TypeOf(TDocument document);

    /// <summary>Mensagem do documento inexistente no "Cancelar".</summary>
    string NotFoundMessage { get; }

    /// <summary>Documento rastreado pelo contexto; nulo = não existe.</summary>
    Task<TDocument?> FindAsync(Guid key, CancellationToken ct);

    /// <summary>Ensaio das regras de negócio do cancelamento, antes de pedir qualquer coisa à SEFAZ.</summary>
    Task EnsureCanCancelAsync(Guid key);

    /// <summary>Cancelamento do documento depois da NF-e cancelada (lê a entidade rastreada, já com o NfeStatus novo).</summary>
    Task CancelAfterNfeAsync(Guid key, string userName);

    /// <summary>Grava a pendência do SAP no documento (venda: <c>SapInvoicePendencies.TrySet</c>).</summary>
    void SetPending(TDocument document, string reason);

    void Touch(TDocument document, string userName);

    /// <summary>DocEntry da nota do documento no SAP; nulo = sem nota.</summary>
    int? SapDocEntry(TDocument document);
}
