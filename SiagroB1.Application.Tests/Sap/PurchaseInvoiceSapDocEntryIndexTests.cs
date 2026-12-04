using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 3: uma nota de entrada do SAP (OPCH), um Documento de Entrada vivo. Cancelar o documento libera o
/// DocEntry. O InMemory não aplica índice: o modelo do EF é lido diretamente, como em <c>SalesInvoiceSapDocEntryIndexTests</c>.
/// </summary>
public class PurchaseInvoiceSapDocEntryIndexTests
{
    [Fact]
    public void Sap_doc_entry_has_a_unique_filtered_index_for_the_non_return_universe()
    {
        var context = TestDb.CreateUnitOfWork().Context;
        var indexes = context.Model.FindEntityType(typeof(PurchaseInvoice))!.GetIndexes()
            .Where(i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(PurchaseInvoice.SapDocEntry)]))
            .ToList();

        var index = Assert.Single(indexes, i => i.Name == AppDbContext.PurchaseInvoiceSapDocEntryIndexName);
        Assert.Equal("IX_PURCHASE_INVOICES_SapDocEntry", index.Name);
        Assert.Equal(AppDbContext.PurchaseInvoiceSapDocEntryIndexName, index.Name);
        Assert.True(index.IsUnique);
        Assert.Equal("[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [IsNfeReturn] = 0", index.GetFilter());
    }
}
