using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Registro das gravações no SAP pela Service Layer (<c>SAP_DOCUMENT_REQUESTS</c>, GAC-1226 parte B).
/// </summary>
/// <remarks>
/// Grava por um escopo de DI PRÓPRIO, com <see cref="AppDbContext"/> próprio: a linha sobrevive ao rollback da
/// transação de negócio — é ela que diz que um esboço pode existir no SAP sem documento no Siagro. Escopo novo não
/// herda a empresa (multiempresa): a do escopo corrente é repetida, como em <c>SapInvoiceSyncService</c>.
/// </remarks>
public class SapDocumentRequestLog(IServiceScopeFactory scopes, ICompanyContext company)
{
    private const int ErrorMaxLength = 1000;

    /// <summary>Referência gravada no <c>Comments</c> do documento do SAP: 12 caracteres [0-9A-F], aleatórios.</summary>
    public static string NewReference() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6));

    /// <summary>Primeiro caractere da referência do esboço EXTERNO (fora de [0-9A-F]: nunca sai de <see cref="NewReference"/>).</summary>
    private const char ExternalMarker = 'X';

    /// <summary>
    /// Referência do esboço externo da devolução (nota do CLIENTE, "Informar Nota Fiscal" em SAPB1): "X" + 11 caracteres
    /// [0-9A-F]. A marca fica no próprio pedido, sem coluna nova: é por ela que o "Transmitir" recusa efetivar a nota do
    /// cliente como NF-e própria e que o "Informar" reconhece o esboço deixado por uma tentativa anterior.
    /// </summary>
    public static string NewExternalReference() => ExternalMarker + NewReference()[..11];

    public static bool IsExternalReference(string? reference) =>
        reference is { Length: > 0 } && reference[0] == ExternalMarker;

    /// <summary>Primeiro caractere da referência do esboço baseado DATADO (fora de [0-9A-F] e diferente da marca externa).</summary>
    private const char DatedMarker = 'T';

    /// <summary>
    /// Referência do esboço baseado da devolução recriado pelo "Transmitir NF-e" com a data de hoje (GAC-1226, revisão
    /// final D1): "T" + <c>yyMMdd</c> (o <c>DocDate</c> que o esboço leva) + 5 caracteres [0-9A-F]. A data fica no próprio
    /// pedido, sem coluna nova: é por ela que o próximo "Transmitir" sabe se o esboço já é de hoje ou precisa ser trocado.
    /// </summary>
    public static string NewDatedReference(DateOnly documentDate) =>
        DatedMarker + documentDate.ToString("yyMMdd", System.Globalization.CultureInfo.InvariantCulture)
                    + NewReference()[..5];

    /// <summary>Data do esboço baseado datado (<see cref="NewDatedReference"/>); nula para qualquer outra referência.</summary>
    public static DateOnly? DateOfReference(string? reference) =>
        reference is { Length: 12 } && reference[0] == DatedMarker
        && DateOnly.TryParseExact(reference.AsSpan(1, 6), "yyMMdd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>
    /// Tipo do pedido de um documento de saída: a devolução marcada para nota (física ou fiscal) vira nota de crédito no SAP
    /// (<see cref="SapRequestDocumentType.SalesReturn"/>); o resto, nota de saída.
    /// </summary>
    public static SapRequestDocumentType DocumentTypeOf(SalesInvoice invoice) =>
        DocumentTypeOf(invoice.InvoiceType, invoice.IsNfeReturn);

    private static SapRequestDocumentType DocumentTypeOf(SalesInvoiceType invoiceType, bool isNfeReturn) =>
        invoiceType.IsReturnDocument() && isNfeReturn
            ? SapRequestDocumentType.SalesReturn
            : SapRequestDocumentType.SalesInvoice;

    /// <summary>
    /// Documento do SAP em que o documento de saída nasce (nota de crédito para a devolução marcada). Um lugar só para o
    /// esboço (<see cref="SapSalesInvoiceDraftService"/>) e o "Transmitir" (<see cref="SapSalesInvoiceIssueService"/>)
    /// nunca discordarem.
    /// </summary>
    public static SapMarketingDocument DocumentKindOf(SalesInvoice invoice) => KindOf(DocumentTypeOf(invoice));

    /// <summary>
    /// <see cref="DocumentKindOf(SalesInvoice)"/> pelos dois campos que decidem, para quem lê o documento por projeção
    /// (a sincronização) sem carregar a entidade.
    /// </summary>
    public static SapMarketingDocument DocumentKindOf(SalesInvoiceType invoiceType, bool isNfeReturn) =>
        KindOf(DocumentTypeOf(invoiceType, isNfeReturn));

    /// <summary>Documento do SAP de cada tipo de pedido; valor desconhecido é erro de programação.</summary>
    public static SapMarketingDocument KindOf(SapRequestDocumentType type) => type switch
    {
        SapRequestDocumentType.SalesInvoice => SapMarketingDocument.Invoice,
        SapRequestDocumentType.SalesReturn => SapMarketingDocument.CreditMemo,
        SapRequestDocumentType.PurchaseInvoice => SapMarketingDocument.PurchaseInvoice,
        SapRequestDocumentType.PurchaseReturn => SapMarketingDocument.PurchaseCreditNote,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>Inverso de <see cref="KindOf"/>.</summary>
    public static SapRequestDocumentType TypeOf(SapMarketingDocument kind) => kind switch
    {
        SapMarketingDocument.Invoice => SapRequestDocumentType.SalesInvoice,
        SapMarketingDocument.CreditMemo => SapRequestDocumentType.SalesReturn,
        SapMarketingDocument.PurchaseInvoice => SapRequestDocumentType.PurchaseInvoice,
        SapMarketingDocument.PurchaseCreditNote => SapRequestDocumentType.PurchaseReturn,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <param name="documentType">Em que entidade do SAP o documento nasce. As consultas por documento abaixo filtram
    /// pelo mesmo tipo: quem procura o pedido da nota de saída nunca acha o da nota de crédito, e vice-versa.</param>
    public Task<Guid> OpenAsync(Guid documentKey, SapRequestOperation operation, string reference, string userName,
        SapRequestDocumentType documentType = SapRequestDocumentType.SalesInvoice) =>
        RunAsync(async db =>
        {
            var request = new SapDocumentRequest
            {
                DocumentType = documentType,
                DocumentKey = documentKey,
                Operation = operation,
                Reference = reference,
                Status = SapRequestStatus.Pending,
                CreatedBy = userName,
                CreatedAt = DateTime.Now,
            };
            db.SapDocumentRequests.Add(request);
            await db.SaveChangesAsync();
            return request.Key;
        });

    /// <summary>
    /// Fecha o pedido. <paramref name="draftEntry"/>, <paramref name="docEntry"/> e <paramref name="error"/> só
    /// sobrescrevem quando informados: o esboço já registrado nunca é apagado da linha por um fechamento posterior.
    /// </summary>
    public Task CloseAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null, int? docEntry = null,
        string? error = null) =>
        RunAsync(async db =>
        {
            var request = await db.SapDocumentRequests.FirstAsync(r => r.Key == requestKey);
            request.Status = status;
            if (draftEntry is not null) request.SapDraftEntry = draftEntry;
            if (docEntry is not null) request.SapDocEntry = docEntry;
            if (error is not null) request.LastError = error.Length <= ErrorMaxLength ? error : error[..ErrorMaxLength];
            request.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        });

    /// <summary>Referência do pedido que criou o esboço <paramref name="draftEntry"/> do documento.</summary>
    public Task<string?> FindDraftReferenceAsync(Guid documentKey, int draftEntry,
        SapRequestDocumentType documentType = SapRequestDocumentType.SalesInvoice) =>
        RunAsync(db => db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == documentType && r.DocumentKey == documentKey
                && r.Operation == SapRequestOperation.CreateDraft && r.SapDraftEntry == draftEntry)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => r.Reference)
            .FirstOrDefaultAsync());

    public Task<SapDocumentRequest?> LastAsync(Guid documentKey, SapRequestOperation operation,
        SapRequestDocumentType documentType = SapRequestDocumentType.SalesInvoice) =>
        RunAsync(db => db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == documentType && r.DocumentKey == documentKey
                && r.Operation == operation)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync());

    /// <summary>
    /// Último pedido CreateDraft do documento cujo ciclo segue aberto: Status != Failed e sem pedido DeleteDraft ou
    /// CancelInvoice Succeeded com a mesma referência e o mesmo documento.
    /// </summary>
    /// <remarks>
    /// O ponteiro do esboço no documento não sobrevive ao rollback do Siagro; o pedido sobrevive (escopo próprio). É daqui
    /// que a sonda da tentativa anterior do Confirmar da nota de entrada parte (GAC-1226 fatia 3).
    /// </remarks>
    public Task<SapDocumentRequest?> LastOpenCreateAsync(Guid documentKey, SapRequestDocumentType documentType) =>
        RunAsync(db => OpenCreatesQuery(db, documentKey, documentType).FirstOrDefaultAsync());

    /// <summary>Consulta de <see cref="LastOpenCreateAsync"/>, mais recente primeiro; estática para o teste de tradução.</summary>
    internal static IQueryable<SapDocumentRequest> OpenCreatesQuery(AppDbContext db, Guid documentKey,
        SapRequestDocumentType documentType) =>
        OpenCycleCreatesQuery(db, documentType)
            .Where(r => r.DocumentKey == documentKey && r.Status != SapRequestStatus.Failed)
            .OrderByDescending(r => r.CreatedAt);

    /// <summary>
    /// Pedidos <c>CreateDraft</c> do tipo, de qualquer documento, cujo ciclo NÃO foi fechado: sem pedido
    /// <c>DeleteDraft</c> ou <c>CancelInvoice</c> <c>Succeeded</c> com a mesma referência e o mesmo documento. A regra de
    /// fechamento de ciclo num lugar só: <see cref="LastOpenCreateAsync"/> e a limpeza de órfãos da nota de entrada.
    /// </summary>
    internal static IQueryable<SapDocumentRequest> OpenCycleCreatesQuery(AppDbContext db,
        SapRequestDocumentType documentType) =>
        db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == documentType && r.Operation == SapRequestOperation.CreateDraft
                && !db.SapDocumentRequests.Any(c => c.DocumentType == documentType && c.DocumentKey == r.DocumentKey
                    && c.Reference == r.Reference && c.Status == SapRequestStatus.Succeeded
                    && (c.Operation == SapRequestOperation.DeleteDraft || c.Operation == SapRequestOperation.CancelInvoice)));

    /// <summary>Último pedido da operação com a referência <paramref name="reference"/> (o ciclo de um esboço).</summary>
    public Task<SapDocumentRequest?> LastOfReferenceAsync(Guid documentKey, SapRequestOperation operation,
        SapRequestDocumentType documentType, string reference) =>
        RunAsync(db => OfReferenceQuery(db, documentKey, operation, documentType, reference).FirstOrDefaultAsync());

    /// <summary>Consulta de <see cref="LastOfReferenceAsync"/>, mais recente primeiro; estática para o teste de tradução.</summary>
    internal static IQueryable<SapDocumentRequest> OfReferenceQuery(AppDbContext db, Guid documentKey,
        SapRequestOperation operation, SapRequestDocumentType documentType, string reference) =>
        db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == documentType && r.DocumentKey == documentKey && r.Operation == operation
                && r.Reference == reference)
            .OrderByDescending(r => r.CreatedAt);

    public const string UnknownWithoutErrorMessage =
        "O SAP não confirmou a última operação deste documento. Use Atualizar situação.";

    public const string FailedWithoutErrorMessage = "O SAP recusou a última operação deste documento.";

    /// <summary>
    /// Erro a mostrar no documento: o do pedido MAIS RECENTE (de qualquer operação), se ele recusou ou ficou incerto.
    /// Pedido bem-sucedido ou pendente depois de um erro apaga a faixa: vazio.
    /// </summary>
    public Task<string> LastErrorAsync(Guid documentKey,
        SapRequestDocumentType documentType = SapRequestDocumentType.SalesInvoice) =>
        RunAsync(db => LastErrorAsync(db, documentKey, documentType));

    /// <summary>
    /// <see cref="LastErrorAsync(Guid, SapRequestDocumentType)"/> sobre vários tipos: o pedido mais recente ENTRE eles. O
    /// Documento de Entrada mostra numa faixa só os pedidos da nota de entrada e da devolução de compra (GAC-1226 fatia 5).
    /// </summary>
    public Task<string> LastErrorAsync(Guid documentKey, params SapRequestDocumentType[] types) =>
        RunAsync(db => LastErrorAsync(db, documentKey, types));

    /// <summary>
    /// <see cref="LastErrorAsync(Guid, SapRequestDocumentType)"/> com o tipo tirado do próprio documento
    /// (<see cref="DocumentTypeOf"/>): a faixa da devolução mostra os pedidos da nota de crédito. Documento inexistente
    /// lê os pedidos da venda (como antes).
    /// </summary>
    public Task<string> LastErrorOfDocumentAsync(Guid documentKey) =>
        RunAsync(async db =>
        {
            var document = await db.SalesInvoices.AsNoTracking()
                .Where(i => i.Key == documentKey)
                .Select(i => new { i.InvoiceType, i.IsNfeReturn })
                .FirstOrDefaultAsync();
            var type = document is null
                ? SapRequestDocumentType.SalesInvoice
                : DocumentTypeOf(document.InvoiceType, document.IsNfeReturn);
            return await LastErrorAsync(db, documentKey, type);
        });

    private static Task<string> LastErrorAsync(AppDbContext db, Guid documentKey, SapRequestDocumentType documentType) =>
        LastErrorAsync(db, documentKey, [documentType]);

    /// <summary>Pedidos do documento nos tipos dados, mais recente primeiro; estática para o teste de tradução.</summary>
    internal static IQueryable<SapDocumentRequest> OfDocumentQuery(AppDbContext db, Guid documentKey,
        SapRequestDocumentType[] types) =>
        db.SapDocumentRequests.AsNoTracking()
            .Where(r => types.Contains(r.DocumentType) && r.DocumentKey == documentKey)
            .OrderByDescending(r => r.CreatedAt);

    private static async Task<string> LastErrorAsync(AppDbContext db, Guid documentKey, SapRequestDocumentType[] types)
    {
        var last = await OfDocumentQuery(db, documentKey, types)
            .Select(r => new { r.DocumentType, r.Status, r.LastError, r.Operation, r.SapDocEntry })
            .FirstOrDefaultAsync();

        if (last is null || last.Status is not (SapRequestStatus.Failed or SapRequestStatus.Unknown))
            return string.Empty;

        // Nota de entrada (revisão final BE-T1b): efetivação incerta cuja nota JÁ é a do documento — o commit ambíguo do
        // Confirmar (o banco gravou e o cliente recebeu erro). O documento está certo: o "não gravou" não vale mais.
        if (last.DocumentType is SapRequestDocumentType.PurchaseInvoice or SapRequestDocumentType.PurchaseReturn
            && last is { Operation: SapRequestOperation.ConvertDraft, Status: SapRequestStatus.Unknown, SapDocEntry: { } note }
            && await PurchaseInvoicePointsToNoteQuery(db, documentKey, note).AnyAsync())
            return string.Empty;

        // RR2: o que a limpeza de órfãos registrou como resolvido não é erro para o usuário do documento de entrada; só o que
        // pede conferência ("Precisa de ...") continua na faixa.
        if (last.DocumentType is SapRequestDocumentType.PurchaseInvoice or SapRequestDocumentType.PurchaseReturn
            && last.LastError is { } cleanup
            && cleanup.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, StringComparison.Ordinal)
            && !cleanup.Contains("Precisa de", StringComparison.Ordinal))
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(last.LastError))
            return last.LastError;

        return last.Status == SapRequestStatus.Unknown ? UnknownWithoutErrorMessage : FailedWithoutErrorMessage;
    }

    /// <summary>O Documento de Entrada já aponta a nota <paramref name="docEntry"/>; estática para o teste de tradução.</summary>
    internal static IQueryable<PurchaseInvoice> PurchaseInvoicePointsToNoteQuery(AppDbContext db, Guid documentKey, int docEntry) =>
        db.PurchaseInvoices.AsNoTracking().Where(p => p.Key == documentKey && p.SapDocEntry == docEntry);

    private async Task<T> RunAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        var current = company.Current;
        using var _ = current is null ? null : CompanyAmbient.Use(current.Code);
        using var scope = scopes.CreateScope();
        if (current is not null)
            scope.ServiceProvider.GetRequiredService<ICompanyContext>().Set(current);

        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
