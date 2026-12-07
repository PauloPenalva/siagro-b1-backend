using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Saldo devolvível no SAP (GAC-1226 fatia 5, spec §6.1): comprado − devolvido no Siagro − devolvido no SAP por fora
/// (RPC1 de ORPC viva baseada na OPCH de origem, inclusive digitada direto no SAP). A devolução do Siagro já no SAP conta
/// uma vez só: a ORPC dela (o <c>SapDocEntry</c>) fica fora da leitura do SAP. Só leitura; falha de leitura do SAP →
/// <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>.
/// </summary>
public class SapPurchaseReturnBalance(IUnitOfWork db, SapPurchaseInvoiceReader reader, ILogger<SapPurchaseReturnBalance> logger)
{
    public const string ReturnedOutsideMessage = "O item {0} já tem {1} devolvido no SAP fora do Siagro; disponível {2}.";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <param name="quantities">Linha de origem → quantidade pedida (unidade da origem).</param>
    /// <param name="returnKey">A própria devolução, ao reemitir: fica fora do saldo do Siagro.</param>
    public virtual async Task EnsureWithinAsync(PurchaseInvoice origin, IReadOnlyDictionary<Guid, decimal> quantities,
        Guid? returnKey = null)
    {
        if (origin.SapDocEntry is not { } docEntry || quantities.Count == 0)
            return;

        var returnedInSiagro = await PurchaseInvoiceNfeReturnBalance.ReturnedByOriginItemAsync(db.Context, origin.Key, returnKey);
        var siagroCreditNotes = await SiagroCreditNotesQuery(db.Context.PurchaseInvoices, origin.Key, returnKey).ToListAsync();

        IReadOnlyList<SapPurchaseBaseLine> baseLines;
        IReadOnlyDictionary<int, decimal> returnedInSap;
        try
        {
            baseLines = await reader.ReadBaseLinesAsync(docEntry);
            returnedInSap = await reader.ReturnedInSapByBaseLineAsync(docEntry, siagroCreditNotes);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao ler no SAP o saldo devolvível da nota de entrada {DocEntry}.", docEntry);
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }

        var lines = origin.Items.Where(i => i.Key is { } key && quantities.ContainsKey(key)).ToList();
        var lineNums = SapPurchaseBaseLineMap.MapBaseLines(origin, lines, baseLines);

        foreach (var line in lines)
        {
            var key = line.Key!.Value;
            var outside = returnedInSap.GetValueOrDefault(lineNums[key]);
            var available = line.Quantity - returnedInSiagro.GetValueOrDefault(key) - outside;

            if (quantities[key] > available)
                throw new DefaultException(string.Format(ReturnedOutsideMessage, line.ItemCode, Number(outside),
                    Number(Math.Max(available, 0m))));
        }
    }

    /// <summary>
    /// ORPC das devoluções do Siagro contadas no saldo do Siagro (não canceladas, fora a própria). Separada para o teste de
    /// tradução para SQL Server.
    /// </summary>
    internal static IQueryable<int> SiagroCreditNotesQuery(IQueryable<PurchaseInvoice> invoices, Guid originKey, Guid? returnKey) =>
        invoices.AsNoTracking()
            .Where(i => i.PurchaseInvoiceOriginKey == originKey && i.InvoiceType == PurchaseInvoiceType.Return
                        && i.IsNfeReturn && i.InvoiceStatus != InvoiceStatus.Cancelled && i.Key != returnKey
                        && i.SapDocEntry != null)
            .Select(i => i.SapDocEntry!.Value);

    private static string Number(decimal value) => value.ToString("#,##0.###", PtBr);
}
