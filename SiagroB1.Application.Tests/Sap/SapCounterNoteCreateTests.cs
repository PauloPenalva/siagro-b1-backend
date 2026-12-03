using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>"Gerar contra-nota" em SAPB1 (GAC-1226 fatia 4, spec §6.2) com a retenção sugerida (§6.4).</summary>
public class SapCounterNoteCreateTests
{
    private sealed class ThrowingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapWithholdingRead?> LastCounterNoteWithholdingAsync(string cardCode,
            IReadOnlyCollection<int> sequenceCodes, CancellationToken ct = default) =>
            throw new InvalidOperationException("SAP fora do ar");
    }

    private sealed class UomFailingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlyDictionary<string, string?>> InventoryUomsAsync(IReadOnlyCollection<string> itemCodes,
            CancellationToken ct = default) => throw new TimeoutException("SAP lento");
    }

    [Fact]
    public async Task Usage_in_ousg_but_not_in_the_siagro_usages_table_still_creates()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        Assert.False(await s.Db.Context.Usages.AnyAsync(u => u.Code == CounterNoteSapScenario.ProducerUsage));

        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");

        Assert.Equal(CounterNoteSapScenario.ProducerUsage, Assert.Single((await s.LoadAsync(created.Key)).Items).UsageCode);
    }

    [Fact]
    public async Task Sap_read_failure_in_the_unit_check_is_refused_and_nothing_is_saved()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var before = await s.Db.Context.PurchaseInvoices.CountAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service(new UomFailingReader(s.SapDb)).ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(before, await s.Db.Context.PurchaseInvoices.CountAsync());
    }

    [Fact]
    public async Task Sap_counter_note_is_created_pending_with_suggested_withholding()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.AddPreviousCounterNoteAsync(100, "E009", "E008", "E010");

        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");

        var note = await s.LoadAsync(created.Key);
        Assert.Equal((DocumentIssuerType.Own, InvoiceStatus.Pending, s.ProducerKey),
            (note.IssuerType, note.InvoiceStatus, note.ProducerInvoiceKey));
        Assert.Equal("E008,E009,E010", note.SapWithholdingCodes);
        var line = Assert.Single(note.Items);
        Assert.Equal(("TRIGO", 500m, 125m, "KG", CounterNoteSapScenario.ProducerUsage),
            (line.ItemCode, line.Quantity, line.UnitPrice, line.UnitOfMeasureCode, line.UsageCode));
    }

    [Fact]
    public async Task Suggestion_is_none_when_the_previous_counter_note_had_no_withholding()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.AddPreviousCounterNoteAsync(100);

        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");

        Assert.Equal("NONE", (await s.LoadAsync(created.Key)).SapWithholdingCodes);
    }

    [Fact]
    public async Task Suggestion_is_empty_without_a_previous_counter_note()
    {
        var s = await CounterNoteSapScenario.CreateAsync();

        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");

        Assert.Null((await s.LoadAsync(created.Key)).SapWithholdingCodes);
    }

    [Fact]
    public async Task Suggestion_failure_leaves_the_field_empty_and_the_counter_note_is_created()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        var reader = new ThrowingReader(s.SapDb);

        var created = await s.Service(reader).ExecuteAsync(s.ProducerKey, "tester");

        var note = await s.LoadAsync(created.Key);
        Assert.Null(note.SapWithholdingCodes);
        Assert.Equal(InvoiceStatus.Pending, note.InvoiceStatus);
    }

    [Fact]
    public async Task Producer_note_already_posted_in_sap_is_refused_with_the_doc_num()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.UpdateProducerAsync(p => { p.SapDocEntry = 139120; p.SapDocNum = 5001; });

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal("Esta nota já está lançada no SAP (nota de entrada 5001): a contra-nota duplicaria a entrada.", e.Message);
    }

    [Fact]
    public async Task Branch_without_counter_note_flag_is_refused()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        (await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01")).IssuesProducerCounterNote = false;
        await s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal("A filial 01 não emite contra-nota de produtor pelo Siagro.", e.Message);
    }

    [Fact]
    public async Task Branch_without_sap_nf_sequence_is_refused()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        (await s.Db.Context.Branchs.SingleAsync(b => b.Code == "01")).SapNfSequenceCode = null;
        await s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal("A filial 01 não emite contra-nota de produtor pelo Siagro.", e.Message);
    }

    [Fact]
    public async Task Usage_without_counter_note_flag_and_line_without_cfop_still_create()
    {
        var s = await CounterNoteSapScenario.CreateAsync();

        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");

        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync(created.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Line_without_usage_is_still_refused()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.UpdateProducerAsync(p => p.Items.Single().UsageCode = null);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal("O item TRIGO da escrituração está sem natureza de operação.", e.Message);
    }

    [Fact]
    public async Task Unit_different_from_the_sap_stock_unit_is_refused_and_a_padded_lowercase_unit_passes()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.UpdateProducerAsync(p => p.Items.Single().UnitOfMeasureCode = "SC");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.Equal("Linha 1 (TRIGO): a unidade SC da nota do produtor é diferente da unidade de estoque do item no SAP (KG): a contra-nota não converte unidade.", e.Message);

        await s.UpdateProducerAsync(p => p.Items.Single().UnitOfMeasureCode = "kg ");
        var created = await s.Service().ExecuteAsync(s.ProducerKey, "tester");
        Assert.NotEqual(Guid.Empty, created.Key);
    }

    [Fact]
    public async Task Item_missing_in_sap_counts_as_a_different_unit()
    {
        var s = await CounterNoteSapScenario.CreateAsync();
        await s.UpdateProducerAsync(p => p.Items.Single().ItemCode = "SEMSAP");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().ExecuteAsync(s.ProducerKey, "tester"));

        Assert.StartsWith("Linha 1 (SEMSAP): a unidade KG", e.Message);
    }
}
