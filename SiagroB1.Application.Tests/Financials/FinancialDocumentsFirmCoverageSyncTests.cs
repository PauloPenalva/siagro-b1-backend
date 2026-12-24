using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// GAC-1226 A1, tarefa 5: o título firme nasce do vínculo de cobertura de compra (FISCAL_COVERAGE_LINKS, Side = Purchase)
/// quando ele fica Active e tem romaneio — contrato do vínculo, valor pela regra de hoje, base na linha do produtor quando o
/// vínculo está na contranota. SAPB1: a natureza conta como "gera financeiro" quando a linha tem UsageCode.
/// </summary>
public class FinancialDocumentsFirmCoverageSyncTests
{
    private const int UsageCode = 1;

    private static FinancialDocumentsFirmSyncService Sync(PurchaseCoverageSeed seed, FakeDocNumberSequenceService? numbers = null) =>
        FinancialDocumentTestServices.FirmSync(seed.Db, numbers, "SAPB1");

    private static async Task SyncAsync(PurchaseCoverageSeed seed, FiscalCoverageLink link, FakeDocNumberSequenceService? numbers = null)
    {
        await Sync(seed, numbers).EnqueueCoverageSyncAsync(link, "ana");
        await seed.Db.SaveChangesAsync();
    }

    private static List<FinancialDocument> ActiveFirms(PurchaseCoverageSeed seed) =>
        seed.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation &&
                        d.Status != FinancialDocumentStatus.Canceled)
            .ToList();

    /// <summary>NF de terceiro de 30.000 kg × R$ 2,00, sem contrato na linha, com natureza; frete opcional.</summary>
    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> InvoiceAsync(
        PurchaseCoverageSeed seed, decimal freight = 0m)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        line.UsageCode = UsageCode;
        line.FreightValue = freight;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    /// <summary>Vínculo de 10.000 kg ao PC-2, com romaneio alocado nele, e o firme já criado pelo sync.</summary>
    private static async Task<(FiscalCoverageLink Link, FinancialDocument Firm, PurchaseInvoice Invoice)> FirmAsync(PurchaseCoverageSeed seed)
    {
        var (invoice, line) = await InvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract2, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract2, 10_000m, 20_000m, transaction);
        await SyncAsync(seed, link);
        return (link, Assert.Single(ActiveFirms(seed)), invoice);
    }

    private static async Task ComposeAsync(PurchaseCoverageSeed seed, FinancialDocument firm)
    {
        var provisional = new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN-PROV-1", CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = seed.Contract2.Code, PurchaseContractKey = seed.Contract2.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        };
        seed.Db.Context.FinancialDocuments.Add(provisional);
        seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
        {
            Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount,
        });
        await seed.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Active_link_creates_firm_with_link_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await InvoiceAsync(seed, freight: 300m);
        Assert.Null(line.PurchaseContractKey);
        Assert.Equal(60_300m, line.GrandTotal);
        var transaction = await seed.AddTransactionAsync(seed.Contract2, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract2, 10_000m, 20_000m, transaction);

        await SyncAsync(seed, link);

        var firm = Assert.Single(ActiveFirms(seed));
        Assert.Equal(20_100m, firm.NetAmount);
        Assert.Equal(seed.Contract2.Key, firm.PurchaseContractKey);
        Assert.Equal("PC-2", firm.OriginDocNumber);
        Assert.Equal(FinancialDocumentOrigin.PurchaseFiscalReconciliation, firm.OriginType);
        Assert.Equal(link.Key, firm.OriginKey);
        Assert.Equal(FinancialDocumentNature.Firm, firm.Nature);
        Assert.Equal(FinancialDocumentStatus.Open, firm.Status);
        Assert.Equal(invoice.Key, firm.PurchaseInvoiceKey);
        Assert.Equal(PurchaseCoverageSeed.Supplier, firm.CardCode);
        Assert.Equal(transaction.Key, firm.StorageTransactionKey);
        Assert.Equal(transaction.Code, firm.StorageTransactionCode);
        Assert.Equal(PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries,
            invoice.InvoiceNumber), firm.TaxDocumentNumber);
    }

    [Fact]
    public async Task Counter_note_link_uses_producer_line_amount()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        producerLine.UsageCode = UsageCode;
        producerLine.FunruralInssValue = 450m;
        await seed.Db.SaveChangesAsync();
        Assert.Equal(60_000m, producerLine.GrandTotal);
        var (note, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        noteLine.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(noteLine, seed.Contract1, 10_000m, 20_000m, transaction);

        await SyncAsync(seed, link);

        var firm = Assert.Single(ActiveFirms(seed));
        Assert.Equal(19_850m, firm.NetAmount);
        Assert.Equal(producer.Key, firm.PurchaseInvoiceKey);
        Assert.NotEqual(note.Key, firm.PurchaseInvoiceKey);
        Assert.Equal(PurchaseFiscalReconciliationRules.TaxDocument(producer.TaxDocumentNumber, producer.TaxDocumentSeries,
            producer.InvoiceNumber), firm.TaxDocumentNumber);
        Assert.Equal(producer.CardCode, firm.CardCode);
        Assert.Equal(seed.Contract1.Key, firm.PurchaseContractKey);
        Assert.Equal(link.Key, firm.OriginKey);
    }

    [Fact]
    public async Task Pending_or_contract_only_link_creates_no_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var numbers = new FakeDocNumberSequenceService();
        var (_, line) = await InvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract2, 10_000m);
        var pending = await seed.AddLinkAsync(line, seed.Contract2, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);
        var contractOnly = await seed.AddLinkAsync(line, seed.Contract1, 5_000m, 10_000m);

        await SyncAsync(seed, pending, numbers);
        await SyncAsync(seed, contractOnly, numbers);

        Assert.Empty(ActiveFirms(seed));
        Assert.Empty(numbers.Requests);
    }

    [Fact]
    public async Task Reversed_link_cancels_loose_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, firm, _) = await FirmAsync(seed);

        PurchaseCoverageRules.Reverse(link, DateTime.Now, "bia", FiscalCoverageRules.CancelledReason, manually: true);
        await Sync(seed).EnqueueCoverageSyncAsync(link, "bia");
        await seed.Db.SaveChangesAsync();

        Assert.Empty(ActiveFirms(seed));
        var canceled = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == firm.Key);
        Assert.Equal(FinancialDocumentStatus.Canceled, canceled.Status);
        Assert.Equal(PurchaseFirmPayableRules.LinkUndoneReason, canceled.CancellationReason);
        Assert.Equal("bia", canceled.CanceledBy);
    }

    [Fact]
    public async Task Same_amount_does_not_touch_and_new_quantity_recalculates_loose_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, firm, _) = await FirmAsync(seed);
        var numbers = new FakeDocNumberSequenceService();

        await SyncAsync(seed, link, numbers);
        Assert.Equal(20_000m, Assert.Single(ActiveFirms(seed)).NetAmount);

        link.Quantity = 15_000m;
        await SyncAsync(seed, link, numbers);

        var recalculated = Assert.Single(ActiveFirms(seed));
        Assert.Equal(firm.Key, recalculated.Key);
        Assert.Equal(30_000m, recalculated.NetAmount);
        Assert.Empty(numbers.Requests);
    }

    [Fact]
    public async Task Composed_firm_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, firm, _) = await FirmAsync(seed);
        await ComposeAsync(seed, firm);

        link.Quantity = 15_000m;
        var change = await Assert.ThrowsAsync<DefaultException>(() => Sync(seed).EnqueueCoverageSyncAsync(link, "bia"));
        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), change.Message);

        PurchaseCoverageRules.Reverse(link, DateTime.Now, "bia", FiscalCoverageRules.CancelledReason, manually: true);
        var reversal = await Assert.ThrowsAsync<DefaultException>(() => Sync(seed).EnqueueCoverageSyncAsync(link, "bia"));
        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), reversal.Message);
    }

    [Fact]
    public async Task Return_link_nets_against_firm_of_origin_line_new_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (originLink, originFirm, invoice) = await FirmAsync(seed);
        var (_, returnLine) = await seed.AddThirdPartyInvoiceAsync(quantity: 3_000m, type: PurchaseInvoiceType.Return);
        returnLine.UsageCode = UsageCode;
        returnLine.PurchaseInvoiceItemOriginKey = originLink.PurchaseInvoiceItemKey;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract2, 3_000m, StorageTransactionType.PurchaseReturn);
        var returnLink = await seed.AddLinkAsync(returnLine, seed.Contract2, 3_000m, 6_000m, transaction);

        await SyncAsync(seed, returnLink);

        var returnFirm = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.OriginKey == returnLink.Key);
        Assert.Equal(FinancialDocumentNature.PurchaseReturn, returnFirm.Nature);
        Assert.Equal(6_000m, returnFirm.NetAmount);
        Assert.Equal(0m, returnFirm.OpenAmount);
        var origin = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == originFirm.Key);
        Assert.Equal(14_000m, origin.OpenAmount);
        Assert.NotEqual(invoice.Key, returnFirm.PurchaseInvoiceKey);
    }

    /// <summary>Produtor 30.000 kg (R$ 60.000,00), contranota confirmada e vínculo de 10.000 kg na contranota ao PC-1, já com firme.</summary>
    private static async Task<(PurchaseInvoice Producer, PurchaseInvoiceItem ProducerLine, PurchaseInvoice Note,
        PurchaseInvoiceItem NoteLine, FiscalCoverageLink Link, FinancialDocument Firm)> CounterNoteFirmAsync(PurchaseCoverageSeed seed)
    {
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        producerLine.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var (note, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        noteLine.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(noteLine, seed.Contract1, 10_000m, 20_000m, transaction);
        await SyncAsync(seed, link);
        return (producer, producerLine, note, noteLine, link, Assert.Single(ActiveFirms(seed)));
    }

    [Fact]
    public async Task Return_against_producer_line_nets_against_firm_of_counter_note_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, producerLine, _, _, _, originFirm) = await CounterNoteFirmAsync(seed);
        Assert.Equal(20_000m, originFirm.NetAmount);
        var (_, returnLine) = await seed.AddThirdPartyInvoiceAsync(quantity: 3_000m, type: PurchaseInvoiceType.Return);
        returnLine.UsageCode = UsageCode;
        returnLine.PurchaseInvoiceItemOriginKey = producerLine.Key;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 3_000m, StorageTransactionType.PurchaseReturn);
        var returnLink = await seed.AddLinkAsync(returnLine, seed.Contract1, 3_000m, 6_000m, transaction);

        await SyncAsync(seed, returnLink);

        var returnFirm = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.OriginKey == returnLink.Key);
        Assert.Equal(FinancialDocumentNature.PurchaseReturn, returnFirm.Nature);
        Assert.Equal(0m, returnFirm.OpenAmount);
        var origin = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == originFirm.Key);
        Assert.Equal(14_000m, origin.OpenAmount);
    }

    [Fact]
    public async Task Cancelled_counter_note_cancels_loose_firm_even_with_producer_valid()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, _, note, _, link, firm) = await CounterNoteFirmAsync(seed);
        var tracked = await seed.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == note.Key);
        tracked.InvoiceStatus = InvoiceStatus.Cancelled;
        await seed.Db.SaveChangesAsync();
        Assert.Equal(InvoiceStatus.Confirmed, producer.InvoiceStatus);

        await SyncAsync(seed, link);

        Assert.Empty(ActiveFirms(seed));
        var canceled = await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == firm.Key);
        Assert.Equal(PurchaseFirmPayableRules.LinkUndoneReason, canceled.CancellationReason);
    }

    [Fact]
    public async Task Line_without_nature_creates_no_firm_and_cancels_existing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, firm, _) = await FirmAsync(seed);
        var line = await seed.Db.Context.PurchaseInvoicesItems.SingleAsync(l => l.Key == link.PurchaseInvoiceItemKey);
        line.UsageCode = null;
        await seed.Db.SaveChangesAsync();

        await SyncAsync(seed, link);

        Assert.Empty(ActiveFirms(seed));
        Assert.Equal(FinancialDocumentStatus.Canceled,
            (await seed.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == firm.Key)).Status);
    }

    [Fact]
    public async Task Link_keys_of_producer_line_include_counter_note_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, producerLine, _, _, link, _) = await CounterNoteFirmAsync(seed);
        var (_, unrelatedLine) = await InvoiceAsync(seed);

        Assert.Equal([link.Key], await PurchaseCoverageLinkKeys.OfLinesAsync(seed.Db.Context, [producerLine.Key!.Value]));
        Assert.Empty(await PurchaseCoverageLinkKeys.OfLinesAsync(seed.Db.Context, [unrelatedLine.Key!.Value]));
    }

    [Fact]
    public async Task Link_keys_include_old_and_new_tables()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, oldLine) = await InvoiceAsync(seed);
        var (_, newLine) = await InvoiceAsync(seed);
        var (_, otherLine) = await InvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var old = await seed.AddReconciliationAsync(oldLine, transaction, 10_000m);
        var active = await seed.AddLinkAsync(newLine, seed.Contract1, 4_000m, 8_000m, transaction);
        var reversed = await seed.AddLinkAsync(newLine, seed.Contract1, 1_000m, 2_000m, transaction, FiscalCoverageStatus.Reversed);
        await seed.AddLinkAsync(otherLine, seed.Contract2, 1_000m, 2_000m);

        var keys = await PurchaseCoverageLinkKeys.OfLinesAsync(seed.Db.Context, [oldLine.Key!.Value, newLine.Key!.Value]);

        Assert.Equal(new[] { old.Key, active.Key, reversed.Key }.OrderBy(k => k), keys.OrderBy(k => k));
        Assert.Empty(await PurchaseCoverageLinkKeys.OfLinesAsync(seed.Db.Context, []));
    }

    [Fact]
    public async Task Cancel_refuses_composed_firm_of_new_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, firm, invoice) = await FirmAsync(seed);
        await ComposeAsync(seed, firm);
        seed.Db.Context.ChangeTracker.Clear();

        var refusal = await Assert.ThrowsAsync<DefaultException>(() =>
            FinancialDocumentTestServices.PurchaseCancel(seed.Db).EnsureCanCancelAsync(invoice.Key));

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), refusal.Message);
    }

    [Fact]
    public async Task Settled_firm_of_new_link_blocks_invoice_cancel()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, firm, invoice) = await FirmAsync(seed);
        // O firme do vínculo aponta o documento; a trava também o acha pela chave do vínculo (OriginKey).
        var tracked = await seed.Db.Context.FinancialDocuments.SingleAsync(d => d.Key == firm.Key);
        tracked.PurchaseInvoiceKey = null;
        tracked.SettledAmount = 100m;
        await seed.Db.SaveChangesAsync();

        var refusal = await Assert.ThrowsAsync<DefaultException>(() =>
            InvoiceSettledFinancialGuard.EnsurePurchaseHasNoSettlementAsync(seed.Db.Context, invoice.Key, invoice.InvoiceNumber));

        Assert.Contains(firm.Code!, refusal.Message);
    }
}
