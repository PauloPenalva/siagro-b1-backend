using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Vínculo entre o Documento de Entrada e o DF-e recebido (manifestação do destinatário). O DF-e guarda o
/// <c>RowId</c> do documento (sem FK), então quem apaga ou cancela o documento precisa soltar o vínculo — senão o
/// "Dar entrada" do DF-e fica bloqueado para sempre.
/// </summary>
public static class PurchaseInvoiceReceivedDfeLink
{
    /// <summary>Marca o DF-e da mesma filial e chave como já lançado. Chamar DEPOIS do SaveChanges (o RowId nasce no banco); não salva.</summary>
    public static async Task LinkAsync(AppDbContext context, PurchaseInvoice invoice)
    {
        if (string.IsNullOrWhiteSpace(invoice.ChaveNFe) || string.IsNullOrWhiteSpace(invoice.BranchCode))
            return;

        var dfe = await context.ReceivedDfes.FirstOrDefaultAsync(x =>
            x.BranchCode == invoice.BranchCode && x.AccessKey == invoice.ChaveNFe);

        if (dfe is null)
            return;

        dfe.PurchaseInvoiceDocEntry = invoice.RowId;
        dfe.FutureDeliveryRole = invoice.FutureDeliveryRole;
    }

    /// <summary>
    /// Papel na entrega futura (GAC-1226 parte B) da linha sem documento de entrada: o do CFOP de saída do fornecedor. Com
    /// documento, vale o papel dele. Nas linhas da Distribuição de DF-e (STANDALONE) não há CFOP: nenhum.
    /// </summary>
    public static PurchaseFutureDeliveryRole RoleFromCfop(ReceivedDfe dfe) => PurchaseFutureDeliveryRules.SuggestFromXml([dfe.Cfop]);

    /// <summary>
    /// O caminho inverso de <see cref="LinkAsync"/>: linhas da caixa copiadas depois de o documento de entrada existir passam a
    /// apontar para ele (mesma filial e chave, fora os cancelados). Uma consulta para todas as linhas ainda sem documento; as
    /// que já têm não mudam. Não salva.
    /// </summary>
    public static async Task LinkExistingAsync(AppDbContext context, IEnumerable<ReceivedDfe> rows, CancellationToken ct = default)
    {
        var pending = rows.Where(x => x.PurchaseInvoiceDocEntry is null).Distinct().ToList();
        if (pending.Count == 0) return;

        var entries = (await EntriesByKey(context, pending.Select(x => x.BranchCode).Distinct().ToList(),
                pending.Select(x => x.AccessKey).Distinct().ToList()).ToListAsync(ct))
            .ToLookup(x => (x.BranchCode, x.AccessKey));

        foreach (var row in pending)
            if (entries[(row.BranchCode, row.AccessKey)].ToList() is [var entry, ..])
                (row.PurchaseInvoiceDocEntry, row.FutureDeliveryRole) = (entry.RowId, entry.FutureDeliveryRole);
    }

    internal sealed record EntryKey(string? BranchCode, string? AccessKey, int RowId, PurchaseFutureDeliveryRole FutureDeliveryRole);

    /// <summary>Separada para o teste de tradução para SQL Server. O índice único filtrado de <c>ChaveNFe</c> a atende.</summary>
    internal static IQueryable<EntryKey> EntriesByKey(AppDbContext context, List<string> branchCodes, List<string> accessKeys) =>
        context.PurchaseInvoices
            .Where(i => branchCodes.Contains(i.BranchCode!) && accessKeys.Contains(i.ChaveNFe!)
                        && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new EntryKey(i.BranchCode, i.ChaveNFe, i.RowId, i.FutureDeliveryRole));

    /// <summary>Solta o vínculo dos DF-e que apontam para o documento. Não salva: segue no SaveChanges de quem chama.</summary>
    public static async Task ClearAsync(AppDbContext context, PurchaseInvoice invoice)
    {
        if (invoice.RowId <= 0 || string.IsNullOrWhiteSpace(invoice.BranchCode))
            return;

        var links = await context.ReceivedDfes
            .Where(x => x.BranchCode == invoice.BranchCode && x.PurchaseInvoiceDocEntry == invoice.RowId)
            .ToListAsync();

        foreach (var dfe in links)
        {
            dfe.PurchaseInvoiceDocEntry = null;
            // Sem documento não há cobertura, e o recálculo só olha as linhas com entrada (GAC-1226 A2).
            dfe.CoverageSituation = ReceivedDfeCoverageSituation.None;
            dfe.FutureDeliveryRole = RoleFromCfop(dfe);
        }
    }
}
