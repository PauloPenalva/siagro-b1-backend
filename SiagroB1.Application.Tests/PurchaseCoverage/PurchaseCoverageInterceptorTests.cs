using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 9: com a cobertura de compra ligada, o <see cref="PurchaseFiscalReconciliationCleanupInterceptor"/>
/// trava e ESTORNA (nunca apaga) os vínculos de compra em vez de mexer na conciliação antiga. Toda mutação é feita numa
/// unidade de trabalho nova (<see cref="PurchaseCoverageSeed.NewDb"/>), para o fixup do contexto da semeadura não mascarar.
/// </summary>
public class PurchaseCoverageInterceptorTests
{
    private const int UsageCode = 1;

    private const string HeaderMessage =
        "Documento com vínculo de cobertura fiscal: estorne os vínculos antes de alterar o tipo ou o emitente.";

    private const string ProductMessage =
        "A linha da NF tem vínculo de cobertura fiscal; estorne os vínculos antes de trocar o produto.";

    private static string QuantityMessage(decimal kg) =>
        $"A linha da NF tem {kg:N3} KG em vínculos ou planos de cobertura; estorne os vínculos ou remova os planos antes de reduzir a quantidade ou trocar a unidade.";

    // ---------- montagem ----------

    /// <summary>NF de terceiro confirmada (30.000 kg × R$ 2,00, com natureza) e um romaneio de 10.000 kg no PC-1.</summary>
    private static async Task<(PurchaseCoverageSeed Seed, PurchaseInvoice Invoice, PurchaseInvoiceItem Line, StorageTransaction Tx)>
        ScenarioAsync()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        return (seed, invoice, line, tx);
    }

    /// <summary>Vínculo Active de 10.000 kg com o firme dele (R$ 20.000,00), gravado pelo sync real.</summary>
    private static async Task<(FiscalCoverageLink Link, FinancialDocument Firm)> LinkWithFirmAsync(
        PurchaseCoverageSeed seed, PurchaseInvoiceItem line, StorageTransaction tx)
    {
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "ana");
        await seed.Db.SaveChangesAsync();
        var firm = Assert.Single(ActiveFirms(seed));
        seed.Db.Context.ChangeTracker.Clear();
        return (link, firm);
    }

    private static List<FinancialDocument> ActiveFirms(PurchaseCoverageSeed seed)
    {
        using var fresh = seed.FreshContext();
        return fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation &&
                        d.Status != FinancialDocumentStatus.Canceled)
            .ToList();
    }

    private static FinancialDocument ReadFirm(PurchaseCoverageSeed seed, Guid key)
    {
        using var fresh = seed.FreshContext();
        return fresh.FinancialDocuments.AsNoTracking().Single(d => d.Key == key);
    }

    private static async Task<FiscalCoverageLink> ReadLinkAsync(PurchaseCoverageSeed seed, Guid key) =>
        (await seed.ReadLinksAsync()).Single(l => l.Key == key);

    private static Task<PurchaseInvoice> InvoiceIn(UnitOfWork db, Guid key) =>
        db.Context.PurchaseInvoices.SingleAsync(i => i.Key == key);

    private static Task<PurchaseInvoiceItem> LineIn(UnitOfWork db, Guid? key) =>
        db.Context.PurchaseInvoicesItems.SingleAsync(l => l.Key == key);

    /// <summary>Compõe o firme num provisório do contrato: daí em diante ele não é mais "solto".</summary>
    private static async Task ComposeAsync(PurchaseCoverageSeed seed, FinancialDocument firm)
    {
        var provisional = new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN-PROV-1", CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = seed.Contract1.Code, PurchaseContractKey = seed.Contract1.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        };
        seed.Db.Context.FinancialDocuments.Add(provisional);
        seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
            { Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount });
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
    }

    // ---------- R1: cabeçalho ----------

    [Fact]
    public async Task Changing_type_or_issuer_of_a_document_with_a_live_link_is_refused()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceType = PurchaseInvoiceType.Return;
        Assert.Equal(HeaderMessage, (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);

        db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).CardCode = "F0002";
        Assert.Equal(HeaderMessage, (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);
    }

    [Fact]
    public async Task Header_change_with_only_reversed_links_passes()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx, FiscalCoverageStatus.Reversed);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceType = PurchaseInvoiceType.Return;
        await db.SaveChangesAsync();
    }

    // ---------- R2/R3: linha ----------

    [Fact]
    public async Task Changing_the_product_of_a_linked_line_is_refused()
    {
        var (seed, _, line, _) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m); // só de contrato também conta

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).ItemCode = "MILHO";

        Assert.Equal(ProductMessage, (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);
    }

    [Fact]
    public async Task Reducing_quantity_below_the_linked_kg_or_changing_to_a_unit_without_factor_is_refused()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m);
        await seed.AddLinkAsync(line, seed.Contract2, 9_000m, 18_000m, status: FiscalCoverageStatus.Reversed);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).Quantity = 14_999m;
        Assert.Equal(QuantityMessage(15_000m), (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);

        db = seed.NewDb();
        (await LineIn(db, line.Key)).UnitOfMeasureCode = "TON";
        Assert.Equal(QuantityMessage(15_000m), (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);

        // Até o vinculado (só os vivos contam) passa.
        db = seed.NewDb();
        (await LineIn(db, line.Key)).Quantity = 15_000m;
        await db.SaveChangesAsync();
    }

    /// <summary>Revisão final I1: o plano de cobertura conta no teto de kg da linha do produtor, junto dos vínculos vivos.</summary>
    [Fact]
    public async Task Reducing_quantity_below_the_planned_kg_is_refused()
    {
        var (seed, _, line, _) = await ScenarioAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 12_000m, 24_000m);
        await seed.AddPlanAsync(line, seed.Contract2, 8_000m, 16_000m);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).Quantity = 19_999m;
        Assert.Equal(QuantityMessage(20_000m), (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);

        // Até o planejado passa.
        db = seed.NewDb();
        (await LineIn(db, line.Key)).Quantity = 20_000m;
        await db.SaveChangesAsync();
    }

    // ---------- R4: contrato da linha ----------

    [Fact]
    public async Task Changing_the_contract_of_a_linked_line_is_allowed()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).PurchaseContractKey = seed.Contract2.Key;
        await db.SaveChangesAsync();

        // O contrato que vale é o do vínculo: nada muda nele nem no firme.
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Equal(20_000m, ReadFirm(seed, firm.Key).NetAmount);
    }

    // ---------- R5/R6: natureza e valor ----------

    [Fact]
    public async Task Value_change_recalculates_the_firm_of_the_live_link()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (_, firm) = await LinkWithFirmAsync(seed, line, tx);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).UnitPrice = 3m; // 90.000,00 ÷ 30.000 kg × 10.000 kg
        await db.SaveChangesAsync();

        var reloaded = ReadFirm(seed, firm.Key);
        Assert.Equal((30_000m, FinancialDocumentStatus.Open), (reloaded.NetAmount, reloaded.Status));
    }

    [Fact]
    public async Task Value_change_on_a_composed_firm_is_refused()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (_, firm) = await LinkWithFirmAsync(seed, line, tx);
        await ComposeAsync(seed, firm);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).UnitPrice = 3m;
        var e = await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync());

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), e.Message);
        Assert.Equal(20_000m, ReadFirm(seed, firm.Key).NetAmount);
    }

    [Fact]
    public async Task Line_without_usage_cancels_the_loose_firm()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).UsageCode = null;
        await db.SaveChangesAsync();

        var reloaded = ReadFirm(seed, firm.Key);
        Assert.Equal((FinancialDocumentStatus.Canceled, PurchaseFirmPayableRules.NatureWithoutFinancialReason),
            (reloaded.Status, reloaded.CancellationReason));
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
    }

    /// <summary>Vínculo da contranota: a base do firme é a linha do PRODUTOR (Tarefa 5), não a da contranota.</summary>
    [Fact]
    public async Task Counter_note_link_firm_follows_the_producer_line_value()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        producerLine.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var (_, firm) = await LinkWithFirmAsync(seed, noteLine, tx);

        // A linha da contranota não é a base: mudar o valor dela não toca no firme.
        var db = seed.NewDb();
        (await LineIn(db, noteLine.Key)).UnitPrice = 5m;
        await db.SaveChangesAsync();
        Assert.Equal(20_000m, ReadFirm(seed, firm.Key).NetAmount);

        db = seed.NewDb();
        (await LineIn(db, producerLine.Key)).UnitPrice = 3m;
        await db.SaveChangesAsync();
        Assert.Equal(30_000m, ReadFirm(seed, firm.Key).NetAmount);
    }

    // ---------- linha do produtor: base dos vínculos da contranota (revisão, rodada 1) ----------

    /// <summary>NF do produtor (30.000 kg) com contranota e um vínculo de 10.000 kg na linha da contranota.</summary>
    private static async Task<(PurchaseCoverageSeed Seed, PurchaseInvoice Producer, PurchaseInvoiceItem ProducerLine)>
        ProducerWithCounterNoteLinkAsync(FiscalCoverageStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 10_000m, 20_000m, tx, status);
        seed.Db.Context.ChangeTracker.Clear();
        return (seed, producer, producerLine);
    }

    public static TheoryData<string> ProducerEdits => ["quantity", "unit", "product", "type", "issuer"];

    private static async Task<string> EditProducerAsync(UnitOfWork db, PurchaseInvoice producer, PurchaseInvoiceItem producerLine,
        string edit)
    {
        switch (edit)
        {
            case "quantity": (await LineIn(db, producerLine.Key)).Quantity = 9_999m; return QuantityMessage(10_000m);
            case "unit": (await LineIn(db, producerLine.Key)).UnitOfMeasureCode = "TON"; return QuantityMessage(10_000m);
            case "product": (await LineIn(db, producerLine.Key)).ItemCode = "MILHO"; return ProductMessage;
            case "type": (await InvoiceIn(db, producer.Key)).InvoiceType = PurchaseInvoiceType.Return; return HeaderMessage;
            default: (await InvoiceIn(db, producer.Key)).CardCode = "F0002"; return HeaderMessage;
        }
    }

    [Theory]
    [MemberData(nameof(ProducerEdits))]
    public async Task Producer_edit_with_live_counter_note_links_is_refused(string edit)
    {
        var (seed, producer, producerLine) = await ProducerWithCounterNoteLinkAsync(FiscalCoverageStatus.Active);

        var db = seed.NewDb();
        var expected = await EditProducerAsync(db, producer, producerLine, edit);

        Assert.Equal(expected, (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);
    }

    [Theory]
    [MemberData(nameof(ProducerEdits))]
    public async Task Producer_edit_with_only_reversed_counter_note_links_passes(string edit)
    {
        var (seed, producer, producerLine) = await ProducerWithCounterNoteLinkAsync(FiscalCoverageStatus.Reversed);

        var db = seed.NewDb();
        await EditProducerAsync(db, producer, producerLine, edit);

        await db.SaveChangesAsync();
    }

    /// <summary>Linha base sem fator de kg (complemento removido depois do vínculo): recusa em vez de deixar o firme velho.</summary>
    [Fact]
    public async Task Value_change_on_a_base_line_without_kg_factor_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(quantity: 30m, unit: "TON");
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb();
        (await LineIn(db, line.Key)).UnitPrice = 3m;

        Assert.Equal(QuantityMessage(10_000m), (await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync())).Message);
    }

    // ---------- marca de conciliado do romaneio (revisão, rodada 1) ----------

    [Fact]
    public async Task Cancelling_the_document_clears_the_reconciled_stamp_of_its_deliveries_only()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var otherTx = await seed.AddTransactionAsync(seed.Contract1, 5_000m);
        var (_, otherLine) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(otherLine, seed.Contract1, 5_000m, 10_000m, otherTx);
        foreach (var t in new[] { tx, otherTx })
        {
            t.FiscalReconciledAt = new DateTime(2026, 12, 20);
            t.FiscalReconciledBy = "ana";
        }
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        var cleared = await fresh.StorageTransactions.AsNoTracking().SingleAsync(t => t.Key == tx.Key);
        Assert.Equal((null, null), (cleared.FiscalReconciledAt, cleared.FiscalReconciledBy));
        var kept = await fresh.StorageTransactions.AsNoTracking().SingleAsync(t => t.Key == otherTx.Key);
        Assert.Equal(((DateTime?)new DateTime(2026, 12, 20), "ana"), (kept.FiscalReconciledAt, kept.FiscalReconciledBy));
    }

    // ---------- cancelamento: estorna, não apaga ----------

    [Fact]
    public async Task Cancelling_the_document_reverses_its_links_and_cancels_the_firm()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);
        var contractOnly = await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m);

        var db = seed.NewDb();
        await FinancialDocumentTestServices.PurchaseCancel(db).ExecuteAsync(invoice.Key, "carla");

        foreach (var key in new[] { link.Key, contractOnly.Key })
        {
            var reversed = await ReadLinkAsync(seed, key);
            Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.CancelledReason, "carla", false),
                (reversed.Status, reversed.ReversalReason, reversed.ReversedBy, reversed.ReversedManually));
            Assert.NotNull(reversed.ReversedAt);
        }

        Assert.Equal(FinancialDocumentStatus.Canceled, ReadFirm(seed, firm.Key).Status);
    }

    [Fact]
    public async Task Cancelling_with_a_composed_firm_is_refused_and_nothing_is_reversed()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);
        await ComposeAsync(seed, firm);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        var e = await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync());

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), e.Message);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Equal(FinancialDocumentStatus.Open, ReadFirm(seed, firm.Key).Status);
    }

    /// <summary>O SaveChanges síncrono passa pelo mesmo caminho do assíncrono.</summary>
    [Fact]
    public async Task Synchronous_save_reverses_like_the_asynchronous_one()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        db.Context.SaveChanges();

        var reversed = await ReadLinkAsync(seed, link.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.CancelledReason, PurchaseFirmPayableRules.SystemUserName),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy));
    }

    [Fact]
    public async Task Cancelling_the_delivery_reverses_its_links_only()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);
        var otherTx = await seed.AddTransactionAsync(seed.Contract1, 5_000m);
        var other = await seed.AddLinkAsync(line, seed.Contract1, 5_000m, 10_000m, otherTx);

        // Os caminhos de cancelamento do romaneio só mudam a situação: o interceptor é quem estorna.
        var db = seed.NewDb();
        (await db.Context.StorageTransactions.SingleAsync(t => t.Key == tx.Key)).TransactionStatus = StorageTransactionsStatus.Cancelled;
        await db.SaveChangesAsync();

        var reversed = await ReadLinkAsync(seed, link.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason, PurchaseFirmPayableRules.SystemUserName, false),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy, reversed.ReversedManually));
        Assert.Equal(FinancialDocumentStatus.Canceled, ReadFirm(seed, firm.Key).Status);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, other.Key)).Status);
    }

    // ---------- confirmação estornada (desenho §15.3) ----------

    [Fact]
    public async Task Reversing_the_confirmation_reverses_the_links_and_cancels_the_firm()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);

        var db = seed.NewDb();
        await FinancialDocumentTestServices.PurchaseReverse(db).ExecuteAsync(invoice.Key, "bia");

        var reversed = await ReadLinkAsync(seed, link.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.ConfirmationReversedReason, "bia", false),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy, reversed.ReversedManually));
        Assert.Equal(FinancialDocumentStatus.Canceled, ReadFirm(seed, firm.Key).Status);
    }

    [Fact]
    public async Task Reversing_the_confirmation_with_a_composed_firm_is_refused()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);
        await ComposeAsync(seed, firm);

        var db = seed.NewDb();
        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            FinancialDocumentTestServices.PurchaseReverse(db).ExecuteAsync(invoice.Key, "bia"));

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), e.Message);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Equal(FinancialDocumentStatus.Open, ReadFirm(seed, firm.Key).Status);
    }

    [Fact]
    public async Task Cancelling_the_delivery_with_a_composed_firm_is_refused()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        var (link, firm) = await LinkWithFirmAsync(seed, line, tx);
        await ComposeAsync(seed, firm);

        var db = seed.NewDb();
        (await db.Context.StorageTransactions.SingleAsync(t => t.Key == tx.Key)).TransactionStatus = StorageTransactionsStatus.Cancelled;
        var e = await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync());

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), e.Message);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Equal(FinancialDocumentStatus.Open, ReadFirm(seed, firm.Key).Status);
    }

    // ---------- contranota cancelada no SAP ----------

    [Fact]
    public async Task Counter_note_cancelled_in_sap_by_the_status_applier_reverses_its_links()
    {
        var h = await CounterNoteIssueHarness.CreateAsync();
        var settings = await h.S.Db.Context.SapIntegrationSettings.SingleAsync();
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = true;
        settings.PurchaseCoverageStartDate = PurchaseCoverageSeed.StartDate;
        await h.S.Db.SaveChangesAsync();
        var noteLine = (await h.NoteAsync()).Items.Single();
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = noteLine.Key,
            PurchaseContractKey = Guid.NewGuid(), Quantity = 1m, Amount = 125m, Status = FiscalCoverageStatus.Pending,
            CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        h.S.Db.Context.FiscalCoverageLinks.Add(link);
        await h.S.Db.SaveChangesAsync();
        h.NewRequest();

        // Emitida e autorizada: o vínculo fica Active.
        var fiscal = new FakeSapFiscalDocumentSource();
        fiscal.PurchaseInvoiceInfos[CounterNoteIssueHarness.DocEntry] = new SapFiscalDocumentInfo(
            CounterNoteIssueHarness.DocEntry,
            SapPurchaseInvoiceTestData.Key("11222333000181", "1", CounterNoteIssueHarness.Serial.ToString()), true, false,
            "135260011017951", StatusReason: "Cód. 100 - Autorizado o uso da NF-e",
            AuthorizedAt: new DateTime(2026, 12, 1, 9, 30, 0), CompanyScoped: true);
        await h.Service(applier: h.Applier(fiscal)).IssueAsync(h.NoteKey, "tester", null);
        h.NewRequest();
        Assert.Equal(FiscalCoverageStatus.Active,
            (await h.S.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == link.Key)).Status);

        // Cancelada no SAP: a rodada segue o cancelamento num contexto com o interceptor.
        h.S.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == CounterNoteIssueHarness.DocEntry).Canceled = "Y";
        await h.S.SapDb.SaveChangesAsync();
        var db = TestDb.CreateUnitOfWork(h.B.DatabaseName, new PurchaseFiscalReconciliationCleanupInterceptor(isStandalone: false));
        await h.Applier(fiscal, unitOfWork: db).ApplyAsync(await h.NoteAsync(), heldLock: true);

        h.NewRequest();
        Assert.Equal(InvoiceStatus.Cancelled, (await h.NoteAsync()).InvoiceStatus);
        var reversed = await h.S.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == link.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.CancelledReason, SapInvoiceSyncService.SyncUser),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy));
    }

    // ---------- revisão final I1: NF do produtor cancelada leva os planos ----------

    [Fact]
    public async Task Cancelling_the_document_deletes_its_plans_only()
    {
        var (seed, invoice, line, _) = await ScenarioAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 12_000m, 24_000m);
        var (_, otherLine) = await seed.AddThirdPartyInvoiceAsync();
        var kept = await seed.AddPlanAsync(otherLine, seed.Contract1, 5_000m, 10_000m);
        seed.Db.Context.ChangeTracker.Clear();

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Equal(kept.Key, (await fresh.PurchaseCoveragePlans.AsNoTracking().SingleAsync()).Key);
    }

    [Fact]
    public async Task Key_off_keeps_the_plans_on_cancel()
    {
        var (seed, invoice, line, _) = await ScenarioAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 12_000m, 24_000m);
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Single(fresh.PurchaseCoveragePlans.AsNoTracking());
    }

    // ---------- exclusão da linha ----------

    [Fact]
    public async Task Deleting_a_line_with_any_link_even_reversed_is_refused()
    {
        var (seed, _, line, tx) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx, FiscalCoverageStatus.Reversed);

        var db = seed.NewDb();
        db.Context.PurchaseInvoicesItems.Remove(await LineIn(db, line.Key));
        var e = await Assert.ThrowsAsync<DefaultException>(() => db.SaveChangesAsync());

        Assert.Equal(PurchaseCoverageDeleteGuard.LineMessage, e.Message);
        Assert.Single(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Deleting_a_line_without_links_passes()
    {
        var (seed, _, line, _) = await ScenarioAsync();

        var db = seed.NewDb();
        db.Context.PurchaseInvoicesItems.Remove(await LineIn(db, line.Key));
        await db.SaveChangesAsync();
    }

    // ---------- chave ligada × desligada ----------

    [Fact]
    public async Task Key_on_leaves_the_old_reconciliation_untouched()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        var old = await seed.AddReconciliationAsync(line, tx, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Equal(old.Key, (await fresh.PurchaseFiscalReconciliations.AsNoTracking().SingleAsync()).Key);
        Assert.Equal(FiscalCoverageStatus.Reversed, (await ReadLinkAsync(seed, link.Key)).Status);
    }

    [Fact]
    public async Task Key_off_still_deletes_old_links_on_cancel()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
        await seed.AddReconciliationAsync(line, tx, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb();
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Empty(fresh.PurchaseFiscalReconciliations.AsNoTracking());
        // Desligada, o interceptor nem olha a tabela nova.
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
    }

    [Fact]
    public async Task Standalone_ignores_the_purchase_key()
    {
        var (seed, invoice, line, tx) = await ScenarioAsync();
        await seed.AddReconciliationAsync(line, tx, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        var db = seed.NewDb(isStandalone: true);
        (await InvoiceIn(db, invoice.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await db.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Empty(fresh.PurchaseFiscalReconciliations.AsNoTracking());
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
    }
}
