using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 11: vínculo de cobertura de compra nunca é apagado e as FKs dele são Restrict. Excluir o documento,
/// a linha ou o contrato que ele referencia recusa com mensagem de negócio antes de qualquer remoção (no SQL Server seria
/// o 547). As guardas decidem pelo DADO, sem ler a configuração: sem vínculo nem plano, nunca recusam.
/// ⚠️ O InMemory não aplica FK nem cascata de dependente não rastreado: o que só o SQL Server prova está nos comentários.
/// </summary>
public class PurchaseCoverageDeleteGuardTests
{
    private static PurchaseInvoicesDeleteService InvoiceDelete(UnitOfWork db) => new(db);

    private static PurchaseInvoicesItemsDeleteService LineDelete(UnitOfWork db) =>
        new(db, TaxTestServices.InactivePurchaseApply(db));

    private static PurchaseContractsDeleteService ContractDelete(UnitOfWork db) => new(
        db.Context, new FakeStringLocalizer<Resource>(), FinancialDocumentTestServices.Cancel(db.Context),
        NullLogger<PurchaseContractsDeleteService>.Instance);


    // ───────────────────────── documento ─────────────────────────

    [Theory]
    [InlineData(FiscalCoverageStatus.Active)]
    [InlineData(FiscalCoverageStatus.Reversed)]
    public async Task Deleting_a_pending_document_with_a_link_is_refused_with_the_document_message(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, status: status);

        // O documento é carregado COM as linhas rastreadas: sem a guarda de serviço o interceptor responderia LineMessage.
        var error = await Assert.ThrowsAsync<DefaultException>(() => InvoiceDelete(seed.NewDb()).ExecuteAsync(invoice.Key));

        Assert.Equal(PurchaseCoverageDeleteGuard.DocumentMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoices.AnyAsync(i => i.Key == invoice.Key));
        Assert.True(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
        Assert.Single(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Deleting_a_pending_document_without_a_link_still_works()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);

        await InvoiceDelete(seed.NewDb()).ExecuteAsync(invoice.Key);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoices.AnyAsync(i => i.Key == invoice.Key));
    }

    [Fact]
    public async Task Deleting_a_document_with_a_link_on_ANOTHER_document_is_not_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, otherLine) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await seed.AddLinkAsync(otherLine, seed.Contract1, 30_000m, 60_000m);
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);

        await InvoiceDelete(seed.NewDb()).ExecuteAsync(invoice.Key);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoices.AnyAsync(i => i.Key == invoice.Key));
    }

    [Fact]
    public async Task Producer_document_with_a_counter_note_is_refused_even_when_the_note_is_cancelled()
    {
        // Achado: a exclusão do documento do produtor já recusa QUALQUER contranota que o referencie
        // (PurchaseInvoiceCounterNote.EnsureNotReferencedAsync), então a contranota cancelada com vínculos estornados
        // nunca deixa o documento do produtor chegar à guarda nova. Fica registrado aqui.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        producer.InvoiceStatus = InvoiceStatus.Pending;
        await seed.Db.SaveChangesAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine, status: InvoiceStatus.Cancelled);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m, status: FiscalCoverageStatus.Reversed);

        await Assert.ThrowsAsync<DefaultException>(() => InvoiceDelete(seed.NewDb()).ExecuteAsync(producer.Key));

        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoices.AnyAsync(i => i.Key == producer.Key));
    }

    // ───────────────────────── linha ─────────────────────────

    [Theory]
    [InlineData(FiscalCoverageStatus.Active)]
    [InlineData(FiscalCoverageStatus.Reversed)]
    public async Task Deleting_a_line_with_a_link_is_refused_with_the_line_message(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, status: status);

        // isStandalone: o interceptor lê a conciliação antiga e não olha vínculo de compra: só a guarda do serviço recusa.
        var error = await Assert.ThrowsAsync<DefaultException>(() => LineDelete(seed.NewDb(isStandalone: true)).ExecuteAsync(line.Key!.Value));

        Assert.Equal(PurchaseCoverageDeleteGuard.LineMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
    }

    [Theory]
    [InlineData(FiscalCoverageStatus.Active)]
    [InlineData(FiscalCoverageStatus.Reversed)]
    public async Task Editing_a_document_so_that_a_linked_line_disappears_is_refused(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, status: status);
        var incoming = new PurchaseInvoice { CardCode = PurchaseCoverageSeed.Supplier };

        // Sem interceptor de cobertura (standalone): só a guarda do SyncItems recusa.
        var db = seed.NewDb(isStandalone: true);
        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            new PurchaseInvoicesUpdateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
                TaxTestServices.InactivePurchaseApply(db)).ExecuteAsync(invoice.Key, incoming, "tester"));

        Assert.Equal(PurchaseCoverageDeleteGuard.LineMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
    }

    [Fact]
    public async Task Deleting_a_line_without_a_link_still_works()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);

        await LineDelete(seed.NewDb()).ExecuteAsync(line.Key!.Value);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
    }

    [Fact]
    public async Task A_producer_line_whose_counter_note_line_carries_the_link_is_refused_by_the_guard()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine, status: InvoiceStatus.Cancelled);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m, status: FiscalCoverageStatus.Reversed);

        await using var context = seed.FreshContext();
        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            PurchaseCoverageDeleteGuard.EnsureLineDeletableAsync(context, producerLine.Key!.Value));
        Assert.Equal(PurchaseCoverageDeleteGuard.LineMessage, error.Message);

        // A linha da contranota que NÃO carrega vínculo não é afetada pela linha do produtor.
        var (_, otherLine) = await seed.AddProducerInvoiceAsync();
        await PurchaseCoverageDeleteGuard.EnsureLineDeletableAsync(context, otherLine.Key!.Value);
    }

    [Fact]
    public async Task The_interceptor_also_refuses_a_producer_line_whose_counter_note_line_carries_the_link()
    {
        // Mesmo predicado da guarda de serviço: a gravação direta (PATCH/Remove fora do serviço) também recusa.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine, status: InvoiceStatus.Cancelled);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m, status: FiscalCoverageStatus.Reversed);

        var db = seed.NewDb();
        db.Context.PurchaseInvoicesItems.Remove(await db.Context.PurchaseInvoicesItems.SingleAsync(i => i.Key == producerLine.Key));

        var error = await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync());
        Assert.Equal(PurchaseCoverageDeleteGuard.LineMessage, error.Message);
    }

    [Fact]
    public async Task A_producer_line_with_only_a_plan_is_deletable_and_the_plan_goes_with_it()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        var invoice = await seed.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == line.PurchaseInvoiceKey);
        invoice.InvoiceStatus = InvoiceStatus.Pending;
        await seed.Db.SaveChangesAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 30_000m, 60_000m);

        await LineDelete(seed.NewDb()).ExecuteAsync(line.Key!.Value);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
        // ⚠️ O InMemory só apaga em cascata o dependente RASTREADO, e o plano não foi carregado: esta asserção NÃO prova a
        // cascata. A FK Cascade (PURCHASE_COVERAGE_PLANS → linha) é conferida no SQL Server (tarefa 19).
    }

    // ───────────────────────── contrato ─────────────────────────

    [Theory]
    [InlineData(FiscalCoverageStatus.Active)]
    [InlineData(FiscalCoverageStatus.Reversed)]
    public async Task Deleting_a_contract_with_a_link_is_refused_with_the_contract_message(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, status: status);
        seed.Contract1.Status = ContractStatus.Draft;
        await seed.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() => ContractDelete(seed.NewDb()).ExecuteAsync(seed.Contract1.Key, "tester"));

        Assert.Equal(PurchaseCoverageDeleteGuard.ContractMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseContracts.AnyAsync(c => c.Key == seed.Contract1.Key));
    }

    [Fact]
    public async Task Deleting_a_contract_with_a_coverage_plan_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddProducerInvoiceAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 30_000m, 60_000m);
        seed.Contract1.Status = ContractStatus.Draft;
        await seed.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() => ContractDelete(seed.NewDb()).ExecuteAsync(seed.Contract1.Key, "tester"));

        Assert.Equal(PurchaseCoverageDeleteGuard.ContractMessage, error.Message);
    }

    [Fact]
    public async Task Deleting_a_contract_without_link_or_plan_still_works_even_when_ANOTHER_contract_has_one()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);
        seed.Contract2.Status = ContractStatus.Draft;
        await seed.Db.SaveChangesAsync();

        Assert.True(await ContractDelete(seed.NewDb()).ExecuteAsync(seed.Contract2.Key, "tester"));

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseContracts.AnyAsync(c => c.Key == seed.Contract2.Key));
    }
}
