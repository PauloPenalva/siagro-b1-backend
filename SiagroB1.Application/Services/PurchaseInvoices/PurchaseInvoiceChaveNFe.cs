using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Uma chave de NF-e, um documento registrado. O índice único no banco é a rede de segurança; esta checagem existe
/// para a mensagem sair legível em pt-BR — na inclusão e, desde a spec terceiro-chave, também na alteração.
///
/// Documento CANCELADO não segura a chave — relançar é caminho legítimo, e é por isso que o índice do banco também é
/// filtrado por status. Chave vazia ou em branco é tratada como AUSENTE.
/// </summary>
public static class PurchaseInvoiceChaveNFe
{
    /// <summary>Nome do índice único filtrado de PURCHASE_INVOICES.ChaveNFe.</summary>
    private const string UniqueIndexName = "IX_PURCHASE_INVOICES_ChaveNFe";

    public static async Task EnsureFreeAsync(IUnitOfWork db, string? chaveNFe, Guid key)
    {
        if (string.IsNullOrWhiteSpace(chaveNFe))
            return;

        var duplicated = await db.Context.PurchaseInvoices
            .AnyAsync(x => x.ChaveNFe == chaveNFe && x.InvoiceStatus != InvoiceStatus.Cancelled && x.Key != key);

        if (duplicated)
            throw Duplicated(chaveNFe);
    }

    /// <summary>
    /// Grava o documento. Duas gravações simultâneas da mesma chave passam as duas pela conferência acima e o índice único
    /// barra a segunda, que recebe a mesma recusa. Outra falha sobe como está.
    /// </summary>
    public static async Task SaveAsync(IUnitOfWork db, string? chaveNFe)
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException e) when (IsDuplicatedKey(e))
        {
            throw Duplicated(chaveNFe);
        }
    }

    private static DefaultException Duplicated(string? chaveNFe) =>
        new($"Já existe documento de entrada com a chave de acesso {chaveNFe}.");

    private static bool IsDuplicatedKey(DbUpdateException e) =>
        e.InnerException is SqlException sql && sql.Errors.Cast<SqlError>().Any(x =>
            x.Number is 2601 or 2627 && x.Message.Contains(UniqueIndexName, StringComparison.OrdinalIgnoreCase));
}
