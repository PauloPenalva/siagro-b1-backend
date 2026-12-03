using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Sugestão da retenção (SAP) da contra-nota do produtor (GAC-1226 fatia 4, spec §6.4): os códigos da última contra-nota viva
/// do produtor no SAP, em qualquer filial que emita contra-nota (sequência = <c>SapNfSequenceCode</c> dessas filiais).
/// </summary>
public class SapCounterNoteWithholdingSuggestion(IUnitOfWork db, SapPurchaseInvoiceReader reader,
    ILogger<SapCounterNoteWithholdingSuggestion> logger)
{
    /// <summary>
    /// Contra-nota anterior com códigos → "E008,E009,E010"; sem retenção → "NONE"; sem contra-nota ou qualquer falha → nulo
    /// (o campo fica vazio e a contra-nota nasce do mesmo jeito).
    /// </summary>
    public virtual async Task<string?> SuggestAsync(string cardCode)
    {
        try
        {
            var sequences = (await db.Context.Branchs.AsNoTracking()
                .Where(b => b.IssuesProducerCounterNote && b.SapNfSequenceCode != null)
                .Select(b => b.SapNfSequenceCode!.Value).ToListAsync()).Distinct().ToList();
            if (sequences.Count == 0)
                return null;

            if (await reader.LastCounterNoteWithholdingAsync(cardCode, sequences) is not { } last)
                return null;

            return last.Codes.Count == 0
                ? PurchaseInvoiceSapWithholding.NoneMarker
                : PurchaseInvoiceSapWithholding.Normalize(string.Join(',', last.Codes));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Não foi possível sugerir a retenção da contra-nota do produtor {CardCode}.", cardCode);
            return null;
        }
    }
}
