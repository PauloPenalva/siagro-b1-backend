using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Support;

/// <summary>
/// Banco do SAP de mentira (InMemory) para a busca da nota pelo <c>OINV.draftKey</c> (R24). Nenhum teste fala com o SAP.
/// </summary>
public static class SapDraftKeyTestSupport
{
    public static SapErpDbContext CreateSapDb() =>
        new(new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-draftkey-{Guid.NewGuid()}").Options);

    /// <summary>Nota (OINV) nascida do esboço <paramref name="draftKey"/>.</summary>
    public static async Task AddInvoiceAsync(SapErpDbContext sap, int docEntry, int? draftKey, int branchId, decimal? total,
        int? serial = 198233, string? seriesStr = "1", string canceled = "N")
    {
        AddInvoice(sap, docEntry, draftKey, branchId, total, serial, seriesStr, canceled);
        await sap.SaveChangesAsync();
    }

    /// <summary>Versão síncrona, para gancho do falso da Service Layer (nota que aparece durante uma chamada).</summary>
    public static void AddInvoice(SapErpDbContext sap, int docEntry, int? draftKey, int branchId, decimal? total,
        int? serial = 198233, string? seriesStr = "1", string canceled = "N")
    {
        sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, DraftKey = draftKey, BPLId = branchId, DocTotal = total,
            Serial = serial, SeriesStr = seriesStr, Canceled = canceled,
        });
        sap.SaveChanges();
    }

    /// <summary>Nota de crédito (ORIN) nascida do esboço <paramref name="draftKey"/> (GAC-1226, devolução de venda).</summary>
    public static async Task AddCreditMemoAsync(SapErpDbContext sap, int docEntry, int? draftKey, int branchId,
        decimal? total, int? serial = 198300, string? seriesStr = "1", string canceled = "N")
    {
        sap.SapCreditMemos.Add(new SapCreditMemo
        {
            DocEntry = docEntry, DocNum = docEntry, DraftKey = draftKey, BPLId = branchId, DocTotal = total,
            Serial = serial, SeriesStr = seriesStr, Canceled = canceled,
        });
        await sap.SaveChangesAsync();
    }

    /// <summary>Banco do SAP fora do ar na busca pelo draftKey.</summary>
    public sealed class FailingDraftKeyLookup(Exception error) : SapInvoiceDraftKeyLookup(CreateSapDb())
    {
        public int Calls { get; private set; }

        public override Task<SapDraftKeyMatch?> FindInvoicesByDraftKeyAsync(int draftEntry, CancellationToken ct = default)
        {
            Calls++;
            throw error;
        }
    }
}
