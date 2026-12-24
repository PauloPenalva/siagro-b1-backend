using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// GAC-1226 parte B: devolução do cliente (devolução fiscal com NF emitida pelo cliente). Com NF nossa citada, o título
/// segue o caminho da devolução fiscal da parte A; sem nenhuma citada, é UM título de devolução do próprio documento, sem
/// contrato e sem compensação, pelo serviço de títulos sem contrato. SAPB1: uma parcela do valor cheio na data do documento.
/// </summary>
public class FinancialDocumentsCustomerReturnTests
{
    private static readonly DateTime ReturnDate = new(2026, 11, 3);

    private static FinancialDocumentsSalesNoContractService NoContract(SalesFirmReceivableSeed seed) =>
        FinancialDocumentTestServices.SalesNoContract(seed.Db, seed.Numbers, seed.Erp);

    /// <summary>Devolução do cliente Pendente (R$ 9.000,00, sem contrato), gravada à mão; cita a linha só se pedido.</summary>
    private static async Task<(SalesInvoice Invoice, SalesInvoiceItem Line)> CustomerReturnAsync(
        SalesFirmReceivableSeed seed, SalesInvoice? origin = null, SalesInvoiceItem? originLine = null,
        decimal quantity = 1m, decimal unitPrice = 9_000m)
    {
        var (invoice, line) = await seed.AddInvoiceAsync(quantity, unitPrice, withContract: false,
            type: SalesInvoiceType.FiscalReturn, originInvoiceKey: origin?.Key, originItemKey: originLine?.Key,
            number: "DS000002");
        var tracked = await seed.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
        tracked.TaxDocumentIssuedByThirdParty = true;
        tracked.IsNfeReturn = true;
        tracked.InvoiceDate = ReturnDate;
        await seed.Context.SaveChangesAsync();
        return (invoice, line);
    }

    private static async Task ConfirmAsync(SalesFirmReceivableSeed seed, SalesInvoice invoice)
    {
        await seed.Confirm(salesNoContract: NoContract(seed)).ExecuteAsync(invoice.Key, "ana");
        seed.Context.ChangeTracker.Clear();
    }

    private static Task<List<FinancialDocument>> NoContractTitlesAsync(SalesFirmReceivableSeed seed, SalesInvoice invoice,
        bool includeCanceled = false) =>
        seed.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.SalesInvoiceNoContract && d.OriginKey == invoice.Key &&
                        (includeCanceled || d.Status != FinancialDocumentStatus.Canceled))
            .ToListAsync();

    [Fact]
    public void Customer_return_without_any_line_is_not_a_return_without_cited_note()
    {
        var invoice = new SalesInvoice
        {
            CardCode = "C1", InvoiceType = SalesInvoiceType.FiscalReturn, IsNfeReturn = true, TaxDocumentIssuedByThirdParty = true, Items = [],
        };

        Assert.False(FinancialDocumentsSalesNoContractService.IsCustomerReturnWithoutCitedNote(invoice));
    }

    [Fact]
    public async Task Customer_return_without_cited_note_creates_one_return_title()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var (invoice, _) = await CustomerReturnAsync(seed);

        await ConfirmAsync(seed, invoice);

        var title = Assert.Single(await NoContractTitlesAsync(seed, invoice));
        Assert.Equal(FinancialDocumentNature.SalesReturn, title.Nature);
        Assert.Equal(FinancialDirection.Receivable, title.Direction);
        Assert.Null(title.SalesContractKey);
        Assert.Equal(invoice.Key, title.SalesInvoiceKey);
        Assert.Equal(ReturnDate, title.DueDate);
        Assert.Equal(9_000m, title.NetAmount);
    }

    [Fact]
    public async Task Enqueue_twice_creates_one_title()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var (invoice, _) = await CustomerReturnAsync(seed);
        await ConfirmAsync(seed, invoice);
        var confirmed = await seed.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == invoice.Key);

        await NoContract(seed).EnqueueAsync(confirmed, "ana");
        await seed.Context.SaveChangesAsync();

        Assert.Single(await NoContractTitlesAsync(seed, invoice, includeCanceled: true));
    }

    [Fact]
    public async Task No_automatic_netting()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var (sale, saleLine) = await seed.AddInvoiceAsync(10m, 1_000m, number: "DS000001");
        await seed.Confirm(salesNoContract: NoContract(seed)).ExecuteAsync(sale.Key, "ana");
        var firm = Assert.Single(await seed.TitlesOfAsync(saleLine));
        seed.Context.ChangeTracker.Clear();
        var (invoice, _) = await CustomerReturnAsync(seed);

        await ConfirmAsync(seed, invoice);

        var after = await seed.ReloadAsync(firm.Key);
        Assert.Equal((firm.AppliedAmount, firm.SettledAmount), (after.AppliedAmount, after.SettledAmount));
        Assert.Equal((0m, 0m), (after.AppliedAmount, after.SettledAmount));
        var title = Assert.Single(await NoContractTitlesAsync(seed, invoice));
        Assert.Equal((0m, 0m), (title.AppliedAmount, title.SettledAmount));
        Assert.False(await seed.Context.FinancialSettlements.AnyAsync(s => s.FinancialDocumentKey == title.Key));
    }

    [Fact]
    public async Task Undo_cancels_the_title()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var (invoice, _) = await CustomerReturnAsync(seed);
        await ConfirmAsync(seed, invoice);

        // O cancelamento do documento exige remover a nota informada antes (spec §6.5); aqui vale o desfazer do serviço.
        NoContract(seed).EnqueueUndo(invoice.Key, "bia");
        await seed.Context.SaveChangesAsync();

        seed.Context.ChangeTracker.Clear();
        var title = Assert.Single(await NoContractTitlesAsync(seed, invoice, includeCanceled: true));
        Assert.Equal(FinancialDocumentStatus.Canceled, title.Status);
        Assert.Equal(FinancialDocumentsSalesFirmSyncService.DocumentUndoneReason, title.CancellationReason);
    }

    [Fact]
    public async Task Undo_refused_when_settled()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var (invoice, _) = await CustomerReturnAsync(seed);
        await ConfirmAsync(seed, invoice);
        var title = Assert.Single(await NoContractTitlesAsync(seed, invoice));
        seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = title.Key, SettlementDate = DateTime.Today, Amount = 100m,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(seed.Context, title.Key);
        await seed.Context.SaveChangesAsync();
        seed.Context.ChangeTracker.Clear();

        var e = Assert.Throws<DefaultException>(() => NoContract(seed).EnqueueUndo(invoice.Key, "bia"));

        Assert.Equal(
            $"O título {title.Code} já tem baixa (100,00): estorne a baixa no Financeiro antes de desfazer o documento.",
            e.Message);
        seed.Context.ChangeTracker.Clear();
        Assert.NotEqual(FinancialDocumentStatus.Canceled, (await seed.ReloadAsync(title.Key)).Status);
    }

    [Fact]
    public async Task Customer_return_with_cited_note_uses_fiscal_return_path()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var second = await seed.AddContractAsync("VC-2");
        var (origin, originLine) = await seed.AddInvoiceAsync(100m, 1_000m, status: InvoiceStatus.Confirmed);
        await seed.AllocateAsync(originLine, seed.Contract, 60m);
        await seed.AllocateAsync(originLine, second, 40m);
        await seed.SyncAsync(originLine);
        seed.Context.ChangeTracker.Clear();
        var (invoice, line) = await CustomerReturnAsync(seed, origin, originLine, quantity: 10m, unitPrice: 1_000m);

        await ConfirmAsync(seed, invoice);

        var refunds = (await seed.TitlesOfAsync(line)).OrderBy(t => t.NetAmount).ToList();
        Assert.Equal(new[] { (second.Key, 4_000m), (seed.Contract.Key, 6_000m) },
            refunds.Select(t => (t.SalesContractKey!.Value, t.NetAmount)));
        Assert.All(refunds, t => Assert.Equal(FinancialDocumentNature.SalesReturn, t.Nature));
        Assert.Equal(new[] { 4_000m, 6_000m },
            (await seed.TitlesOfAsync(originLine)).OrderBy(t => t.NetAmount).Select(t => t.SettledAmount));
        Assert.Empty(await NoContractTitlesAsync(seed, invoice, includeCanceled: true));
    }
}
