using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226: vínculo de cobertura nunca é apagado e as FKs dele são Restrict. Excluir o que ele referencia (documento,
/// linha, carga, contrato) é recusado com mensagem de negócio, antes de qualquer remoção — no SQL Server seria o 547.
/// O InMemory não aplica FK: só a guarda faz o caminho aparecer.
/// </summary>
public class FiscalCoverageDeleteGuardTests
{
    /// <summary>Documento confirmado com vínculo e a confirmação estornada: volta a Pendente, excluível pelas regras de hoje.</summary>
    private static async Task<(FiscalCoverageSeed Seed, Guid InvoiceKey, Guid ItemKey)> PendingWithHistoryAsync()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        await seed.ReverseConfirmationAsync(invoice.Key, "joao");
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await seed.LinksAsync()).Status);
        return (seed, invoice.Key, invoice.Items.Single().Key!.Value);
    }

    private static SalesInvoicesDeleteService DeleteService(SiagroB1.Infra.UnitOfWork db) => new(db,
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesDeleteService>.Instance);

    [Fact]
    public async Task Pending_document_with_history_can_be_cancelled()
    {
        var (seed, invoiceKey, _) = await PendingWithHistoryAsync();

        await seed.CancelAsync(invoiceKey, "maria");

        var check = seed.NewDb();
        Assert.Equal(InvoiceStatus.Cancelled, (await check.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == invoiceKey)).InvoiceStatus);
        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "Confirmação estornada"), (link.Status, link.ReversalReason));
    }

    [Fact]
    public async Task Deleting_a_document_with_coverage_history_is_refused()
    {
        var (seed, invoiceKey, itemKey) = await PendingWithHistoryAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() => DeleteService(seed.NewDb()).ExecuteAsync(invoiceKey, "maria"));

        Assert.Equal("Este documento já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.", error.Message);
        var check = seed.NewDb();
        Assert.True(await check.Context.SalesInvoices.AnyAsync(i => i.Key == invoiceKey));
        Assert.True(await check.Context.SalesInvoicesItems.AnyAsync(i => i.Key == itemKey));
        Assert.Single(await seed.LinksAsync());
    }

    [Fact]
    public async Task Deleting_a_line_with_coverage_history_is_refused()
    {
        var (seed, _, itemKey) = await PendingWithHistoryAsync();
        var db = seed.NewDb();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsDeleteService(db, TaxTestServices.InactiveApply(db), NullLogger<SalesInvoicesItemsDeleteService>.Instance)
                .ExecuteAsync(itemKey));

        Assert.Equal("Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e emita outro.", error.Message);
        Assert.True(await seed.NewDb().Context.SalesInvoicesItems.AnyAsync(i => i.Key == itemKey));
    }

    /// <summary>A entrega coberta conta também: a linha de origem de uma devolução é <c>DeliveryItemKey</c>.</summary>
    [Fact]
    public async Task A_line_referenced_only_as_the_covered_delivery_is_also_protected()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.ReturnAsync(sale, 12_000m);
        var saleItemKey = sale.Items.Single().Key!.Value;
        // Isola a referência como entrega: tira da base (só no teste) o vínculo da própria NF.
        var db = seed.NewDb();
        db.Context.FiscalCoverageLinks.RemoveRange(db.Context.FiscalCoverageLinks.Where(l => l.SalesInvoiceItemKey == saleItemKey));
        await db.SaveChangesAsync();

        var check = seed.NewDb();
        Assert.Equal(FiscalCoverageDeleteGuard.LineMessage, (await Assert.ThrowsAsync<DefaultException>(() =>
            FiscalCoverageDeleteGuard.EnsureLineDeletableAsync(check.Context, saleItemKey))).Message);
        Assert.Equal(FiscalCoverageDeleteGuard.DocumentMessage, (await Assert.ThrowsAsync<DefaultException>(() =>
            FiscalCoverageDeleteGuard.EnsureDocumentDeletableAsync(check.Context, sale.Key))).Message);
    }

    [Fact]
    public async Task Document_and_line_without_coverage_history_are_still_deletable()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Pending);
        var check = seed.NewDb();

        await FiscalCoverageDeleteGuard.EnsureDocumentDeletableAsync(check.Context, invoice.Key);
        await FiscalCoverageDeleteGuard.EnsureLineDeletableAsync(check.Context, invoice.Items.Single().Key!.Value);
        Assert.False(await FiscalCoverageDeleteGuard.AnyForLoadAsync(check.Context, seed.Load.Key));
        Assert.False(await FiscalCoverageDeleteGuard.AnyForContractAsync(check.Context, seed.Contract45.Key));
    }

    /// <summary>
    /// Defesa em profundidade: hoje a carga com documento de saída já é recusada antes. O documento é tirado da base
    /// (só no teste) para a guarda nova aparecer.
    /// </summary>
    [Fact]
    public async Task Deleting_a_load_with_coverage_history_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var db = seed.NewDb();
        db.Context.SalesInvoices.Remove(await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key));
        (await db.Context.ShipmentLoads.SingleAsync(l => l.Key == seed.Load.Key)).Status = ShipmentLoadStatus.Planned;
        await db.SaveChangesAsync();

        var service = seed.NewDb();
        var error = await Assert.ThrowsAsync<ApplicationException>(() =>
            new ShipmentLoadsDeleteService(service, new ShipmentLoadsCompositionGuardService(service.Context)).ExecuteAsync(seed.Load.Key));

        Assert.Equal("A carga CG000001 já teve cobertura fiscal registrada e não pode ser excluída. Cancele a carga.", error.Message);
        Assert.True(await seed.NewDb().Context.ShipmentLoads.AnyAsync(l => l.Key == seed.Load.Key));
    }

    [Fact]
    public async Task Deleting_a_contract_with_coverage_history_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45);
        var db = seed.NewDb();
        (await db.Context.SalesContracts.SingleAsync(c => c.Key == seed.Contract45.Key)).Status = ContractStatus.Draft;
        await db.SaveChangesAsync();

        var context = seed.NewDb().Context;
        var error = await Assert.ThrowsAsync<ApplicationException>(() =>
            new SalesContractsDeleteService(context, FinancialDocumentTestServices.Cancel(context),
                NullLogger<SalesContractsDeleteService>.Instance).ExecuteAsync(seed.Contract45.Key, "maria"));

        Assert.Equal("O contrato CV000045 já teve cobertura fiscal registrada e não pode ser excluído.", error.Message);
        Assert.True(await seed.NewDb().Context.SalesContracts.AnyAsync(c => c.Key == seed.Contract45.Key));
    }
}
