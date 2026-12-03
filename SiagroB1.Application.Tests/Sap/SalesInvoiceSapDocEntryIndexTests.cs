using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Revisão final B-I1 (decisão D2): o DocEntry do SAP gravado no documento de saída vem de duas tabelas que o SAP numera
/// à parte — OINV (nota de saída) e ORIN (nota de crédito da devolução marcada). O índice único é dividido em dois
/// universos pela coluna <c>IsNfeReturn</c>. O InMemory não aplica índice: o modelo do EF é lido diretamente.
/// </summary>
public class SalesInvoiceSapDocEntryIndexTests
{
    private const string ActiveStatus = "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [InvoiceStatus] <> 3";

    private static List<Microsoft.EntityFrameworkCore.Metadata.IIndex> SapDocEntryIndexes()
    {
        var context = TestDb.CreateUnitOfWork().Context;
        return context.Model.FindEntityType(typeof(SalesInvoice))!.GetIndexes()
            .Where(i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SalesInvoice.SapDocEntry)]))
            .ToList();
    }

    [Fact]
    public void Sale_side_index_keeps_its_name_columns_and_status_filter_and_excludes_tracked_returns()
    {
        var index = Assert.Single(SapDocEntryIndexes(), i => i.Name == "IX_SALES_INVOICES_SapDocEntry");

        Assert.True(index.IsUnique);
        Assert.Equal($"{ActiveStatus} AND [IsNfeReturn] = 0", index.GetFilter());
    }

    [Fact]
    public void Tracked_return_has_its_own_unique_index_with_the_same_status_filter()
    {
        var index = Assert.Single(SapDocEntryIndexes(), i => i.Name == "IX_SALES_INVOICES_SapDocEntry_Return");

        Assert.True(index.IsUnique);
        Assert.Equal($"{ActiveStatus} AND [IsNfeReturn] = 1", index.GetFilter());
    }

    [Fact]
    public void There_are_exactly_two_sap_doc_entry_indexes()
    {
        Assert.Equal(
            ["IX_SALES_INVOICES_SapDocEntry", "IX_SALES_INVOICES_SapDocEntry_Return"],
            SapDocEntryIndexes().Select(i => i.Name).Order().ToArray());
    }

    /// <summary>
    /// A conferência do "estorno da devolução devolve a origem a Confirmada" olha só o universo da nota de saída: a nota
    /// de crédito de mesmo número de uma devolução marcada não segura a NF da venda.
    /// </summary>
    [Fact]
    public async Task Origin_restore_check_ignores_a_tracked_return_holding_a_credit_memo_with_the_same_doc_entry()
    {
        var db = TestDb.CreateUnitOfWork();
        var (origin, returnInvoice) = Seed(db.Context);
        db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", InvoiceNumber = "000000777", InvoiceType = SalesInvoiceType.Return, IsNfeReturn = true,
            InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = origin.SapDocEntry,
        });
        await db.SaveChangesAsync();

        await SalesInvoicesReturnOriginRestoreService.EnsureOriginSapLinkFreeAsync(db.Context, returnInvoice);
    }

    [Fact]
    public async Task Origin_restore_check_still_refuses_a_sale_holding_the_same_invoice()
    {
        var db = TestDb.CreateUnitOfWork();
        var (origin, returnInvoice) = Seed(db.Context);
        db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", InvoiceNumber = "000000778", InvoiceType = SalesInvoiceType.Normal,
            InvoiceStatus = InvoiceStatus.Confirmed, SapDocEntry = origin.SapDocEntry,
        });
        await db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            SalesInvoicesReturnOriginRestoreService.EnsureOriginSapLinkFreeAsync(db.Context, returnInvoice));
        Assert.Contains("000000778", e.Message);
    }

    private static (SalesInvoice Origin, SalesInvoice Return) Seed(AppDbContext context)
    {
        var origin = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", InvoiceNumber = "000000100", InvoiceType = SalesInvoiceType.Normal,
            InvoiceStatus = InvoiceStatus.Returned, SapDocEntry = 4242, TaxDocumentNumber = "000198051",
        };
        var returnInvoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", InvoiceNumber = "000000101", InvoiceType = SalesInvoiceType.Return,
            InvoiceStatus = InvoiceStatus.Confirmed, SalesInvoiceOriginKey = origin.Key,
        };
        context.SalesInvoices.AddRange(origin, returnInvoice);
        return (origin, returnInvoice);
    }
}
