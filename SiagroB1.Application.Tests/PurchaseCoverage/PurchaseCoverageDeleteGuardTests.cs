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

    // ───────────── revisão final I3: conciliação antiga (FK Restrict para a linha) ─────────────

    private const string UnconvertedMessage =
        "Esta NF tem conciliação antiga ainda não convertida para a cobertura fiscal. Grave a Integração SAP para converter e tente de novo.";

    private static PurchaseInvoicesDeleteService InvoiceDelete(UnitOfWork db, string erp) =>
        new(db, configuration: TestConfiguration.Erp(erp));

    private static PurchaseInvoicesItemsDeleteService LineDelete(UnitOfWork db, string erp) =>
        new(db, TaxTestServices.InactivePurchaseApply(db), TestConfiguration.Erp(erp));

    /// <summary>Linha da conciliação antiga na linha dada; <paramref name="converted"/> = já levada pela conversão.</summary>
    private static async Task<PurchaseFiscalReconciliation> OldRowAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line, bool converted)
    {
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var row = await seed.AddReconciliationAsync(line, tx, 10_000m);
        if (converted)
        {
            row.ConvertedAt = new DateTime(2026, 12, 24, 10, 0, 0);
            await seed.Db.SaveChangesAsync();
        }

        seed.Db.Context.ChangeTracker.Clear();
        return row;
    }

    private static async Task<List<Guid>> OldRowKeysAsync(PurchaseCoverageSeed seed)
    {
        await using var check = seed.FreshContext();
        return await check.PurchaseFiscalReconciliations.AsNoTracking().Select(r => r.Key).ToListAsync();
    }

    [Fact]
    public async Task Deleting_a_line_removes_its_converted_old_rows_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: true);
        var (_, otherLine) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        var other = await OldRowAsync(seed, otherLine, converted: true);

        await LineDelete(seed.NewDb(), "SAPB1").ExecuteAsync(line.Key!.Value);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
        Assert.Equal([other.Key], await OldRowKeysAsync(seed));
    }

    [Fact]
    public async Task Deleting_a_line_with_an_unconverted_old_row_is_refused_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: true);
        var unconverted = await OldRowAsync(seed, line, converted: false);

        var error = await Assert.ThrowsAsync<DefaultException>(() => LineDelete(seed.NewDb(), "SAPB1").ExecuteAsync(line.Key!.Value));

        Assert.Equal(UnconvertedMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
        Assert.Contains(unconverted.Key, await OldRowKeysAsync(seed));
        Assert.Equal(2, (await OldRowKeysAsync(seed)).Count);
    }

    [Fact]
    public async Task Deleting_a_document_removes_its_converted_old_rows_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: true);

        await InvoiceDelete(seed.NewDb(), "SAPB1").ExecuteAsync(invoice.Key);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoices.AnyAsync(i => i.Key == invoice.Key));
        Assert.Empty(await OldRowKeysAsync(seed));
    }

    [Fact]
    public async Task Deleting_a_document_with_an_unconverted_old_row_is_refused_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: false);

        var error = await Assert.ThrowsAsync<DefaultException>(() => InvoiceDelete(seed.NewDb(), "SAPB1").ExecuteAsync(invoice.Key));

        Assert.Equal(UnconvertedMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoices.AnyAsync(i => i.Key == invoice.Key));
        Assert.Single(await OldRowKeysAsync(seed));
    }

    [Fact]
    public async Task Editing_a_document_so_that_a_line_with_an_unconverted_old_row_disappears_is_refused_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: false);
        var incoming = new PurchaseInvoice { CardCode = PurchaseCoverageSeed.Supplier };

        var db = seed.NewDb();
        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            new PurchaseInvoicesUpdateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
                TaxTestServices.InactivePurchaseApply(db), configuration: TestConfiguration.Erp("SAPB1"))
                .ExecuteAsync(invoice.Key, incoming, "tester"));

        Assert.Equal(UnconvertedMessage, error.Message);
        await using var check = seed.FreshContext();
        Assert.True(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
    }

    /// <summary>Chave desligada (e STANDALONE): o caminho de antes — o interceptor apaga a linha antiga junto, sem recusa.</summary>
    [Theory]
    [InlineData("SAPB1", false)]
    [InlineData("STANDALONE", true)]
    public async Task Switch_off_deleting_a_line_with_an_unconverted_old_row_keeps_the_old_path(string erp, bool purchaseEnabled)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = purchaseEnabled;
        await seed.Db.SaveChangesAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        await OldRowAsync(seed, line, converted: false);

        await LineDelete(seed.NewDb(isStandalone: erp == "STANDALONE"), erp).ExecuteAsync(line.Key!.Value);

        await using var check = seed.FreshContext();
        Assert.False(await check.PurchaseInvoicesItems.AnyAsync(i => i.Key == line.Key));
        Assert.Empty(await OldRowKeysAsync(seed));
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
