using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

    public Task<Guid> OpenAsync(Guid documentKey, SapRequestOperation operation, string reference, string userName) =>
        RunAsync(async db =>
        {
            var request = new SapDocumentRequest
            {
                DocumentType = SapRequestDocumentType.SalesInvoice,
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
    public Task<string?> FindDraftReferenceAsync(Guid documentKey, int draftEntry) =>
        RunAsync(db => db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == SapRequestDocumentType.SalesInvoice && r.DocumentKey == documentKey
                && r.Operation == SapRequestOperation.CreateDraft && r.SapDraftEntry == draftEntry)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => r.Reference)
            .FirstOrDefaultAsync());

    public Task<SapDocumentRequest?> LastAsync(Guid documentKey, SapRequestOperation operation) =>
        RunAsync(db => db.SapDocumentRequests.AsNoTracking()
            .Where(r => r.DocumentType == SapRequestDocumentType.SalesInvoice && r.DocumentKey == documentKey
                && r.Operation == operation)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync());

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
