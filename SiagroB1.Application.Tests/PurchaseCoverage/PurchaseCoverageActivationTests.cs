using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 8 (desenho §7.4): a confirmação do Documento de Entrada leva os vínculos de compra Pending das
/// linhas dele a Active e cria o firme de cada um, no MESMO SaveChanges da confirmação. Vale para os três caminhos
/// (Confirmar, confirmação depois da NF-e autorizada e Confirmar com lançamento no SAP); recusa ou falha no SAP não ativa.
/// </summary>
public class PurchaseCoverageActivationTests
{
    private const int UsageCode = 1;

    /// <summary>Unidade de trabalho da confirmação que conta as gravações e, se pedido, derruba a gravação.</summary>
    private sealed class SaveCountingUnitOfWork(UnitOfWork inner, bool failSave = false) : IUnitOfWork
    {
        public int Saves { get; private set; }
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();

        public Task SaveChangesAsync()
        {
            Saves++;
            return failSave ? throw new InvalidOperationException("queda no SaveChanges") : inner.SaveChangesAsync();
        }
    }

    private static List<FinancialDocument> ActiveFirms(PurchaseCoverageSeed seed)
    {
        using var fresh = seed.FreshContext();
        return fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation &&
                        d.Status != FinancialDocumentStatus.Canceled)
            .ToList();
    }

    private static async Task<FiscalCoverageLink> ReadLinkAsync(PurchaseCoverageSeed seed, Guid key) =>
        (await seed.ReadLinksAsync()).Single(l => l.Key == key);

    private static async Task<InvoiceStatus> ReadStatusAsync(PurchaseCoverageSeed seed, Guid key)
    {
        await using var fresh = seed.FreshContext();
        return (await fresh.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus;
    }

    /// <summary>NF de terceiro PENDENTE de 30.000 kg × R$ 2,00 com natureza.</summary>
    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> PendingInvoiceAsync(PurchaseCoverageSeed seed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    private static SiagroB1.Application.Services.PurchaseInvoices.PurchaseInvoicesConfirmService Confirm(
        PurchaseCoverageSeed seed, IUnitOfWork? confirmDb = null) =>
        TaxTestServices.PurchaseConfirm(seed.Db, "SAPB1", confirmDb: confirmDb);

    // ---------- Confirmar (ExecuteAsync) ----------

    [Fact]
    public async Task Confirm_activates_the_pending_link_and_creates_its_firm_in_the_same_save()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);
        var unit = new SaveCountingUnitOfWork(seed.Db);

        await Confirm(seed, unit).ExecuteAsync(invoice.Key, "ana");

        Assert.Equal(1, unit.Saves);
        Assert.Equal(InvoiceStatus.Confirmed, await ReadStatusAsync(seed, invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        var firm = Assert.Single(ActiveFirms(seed));
        Assert.Equal(link.Key, firm.OriginKey);
        Assert.Equal(seed.Contract1.Key, firm.PurchaseContractKey);
        Assert.Equal(invoice.Key, firm.PurchaseInvoiceKey);
        Assert.Equal(20_000m, firm.NetAmount);
        Assert.Equal("ana", firm.CreatedBy);
    }

    [Fact]
    public async Task Failing_confirmation_save_keeps_the_link_pending_and_creates_no_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Confirm(seed, new SaveCountingUnitOfWork(seed.Db, failSave: true)).ExecuteAsync(invoice.Key, "ana"));

        Assert.Equal(InvoiceStatus.Pending, await ReadStatusAsync(seed, invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Pending, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Empty(ActiveFirms(seed));
    }

    [Fact]
    public async Task Contract_only_link_becomes_active_without_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var link = await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m, status: FiscalCoverageStatus.Pending);

        await Confirm(seed).ExecuteAsync(invoice.Key, "ana");

        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Empty(ActiveFirms(seed));
    }

    [Fact]
    public async Task Only_pending_links_of_the_confirmed_document_change()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var (_, otherLine) = await PendingInvoiceAsync(seed);
        var reversed = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m, status: FiscalCoverageStatus.Reversed);
        var mine = await seed.AddLinkAsync(line, seed.Contract1, 2_000m, 4_000m, status: FiscalCoverageStatus.Pending);
        var other = await seed.AddLinkAsync(otherLine, seed.Contract1, 3_000m, 6_000m, status: FiscalCoverageStatus.Pending);

        await Confirm(seed).ExecuteAsync(invoice.Key, "ana");

        Assert.Equal(FiscalCoverageStatus.Reversed, (await ReadLinkAsync(seed, reversed.Key)).Status);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, mine.Key)).Status);
        Assert.Equal(FiscalCoverageStatus.Pending, (await ReadLinkAsync(seed, other.Key)).Status);
    }

    [Fact]
    public async Task Refused_confirmation_in_a_closed_stock_month_activates_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        line.MovesFiscalInventory = true;
        await seed.Db.SaveChangesAsync();
        // O mês da data de entrada no estoque gravada (PostingDate ?? IssueDate) fechado.
        var stockDate = (invoice.PostingDate ?? invoice.IssueDate)!.Value;
        seed.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = stockDate.Year, Month = stockDate.Month, Status = FiscalStockPeriodStatus.Closed });
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Confirm(seed).ExecuteAsync(invoice.Key, "ana"));

        Assert.Contains("está fechado", e.Message);
        Assert.Equal(InvoiceStatus.Pending, await ReadStatusAsync(seed, invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Pending, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Empty(ActiveFirms(seed));
    }

    [Fact]
    public async Task Firm_refusal_aborts_the_confirmation()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        // O firme de antes da conversão (o vínculo Pending mantém o firme de hoje até a confirmação), já composto.
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction);
        await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "ana");
        await seed.Db.SaveChangesAsync();
        var firm = Assert.Single(ActiveFirms(seed));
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
        link.Status = FiscalCoverageStatus.Pending;
        link.Quantity = 15_000m;
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Confirm(seed).ExecuteAsync(invoice.Key, "ana"));

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), e.Message);
        Assert.Equal(InvoiceStatus.Pending, await ReadStatusAsync(seed, invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Pending, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Equal(20_000m, Assert.Single(ActiveFirms(seed)).NetAmount);
    }

    // ---------- contranota: confirmação depois da NF-e (ConfirmAfterNfeAsync) ----------

    [Fact]
    public async Task Counter_note_confirmed_after_nfe_activates_and_bills_the_producer_line()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        producerLine.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var (note, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine, InvoiceStatus.Pending, NfeStatus.Authorized);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(noteLine, seed.Contract1, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);

        await Confirm(seed).ConfirmAfterNfeAsync(note.Key, "ana");

        Assert.Equal(InvoiceStatus.Confirmed, await ReadStatusAsync(seed, note.Key));
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, link.Key)).Status);
        var firm = Assert.Single(ActiveFirms(seed));
        Assert.Equal((link.Key, producer.Key, 20_000m), (firm.OriginKey, firm.PurchaseInvoiceKey, firm.NetAmount));
    }

    /// <summary>Contranota em SAPB1 (fatia 4): emitida no SAP; o retorno da NF-e chega pela fonte fiscal.</summary>
    private static async Task<(CounterNoteIssueHarness H, Guid LinkKey)> CounterNoteWithPendingLinkAsync()
    {
        var h = await CounterNoteIssueHarness.CreateAsync();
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
        return (h, link.Key);
    }

    private static async Task<FiscalCoverageStatus> LinkStatusAsync(CounterNoteIssueHarness h, Guid key)
    {
        h.NewRequest();
        return (await h.S.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == key)).Status;
    }

    [Fact]
    public async Task Sap_counter_note_authorized_on_issue_activates_its_links()
    {
        var (h, linkKey) = await CounterNoteWithPendingLinkAsync();
        var fiscal = new FakeSapFiscalDocumentSource();
        fiscal.PurchaseInvoiceInfos[CounterNoteIssueHarness.DocEntry] = new SapFiscalDocumentInfo(
            CounterNoteIssueHarness.DocEntry,
            SapPurchaseInvoiceTestData.Key("11222333000181", "1", CounterNoteIssueHarness.Serial.ToString()), true, false,
            "135260011017951",
            StatusReason: "Cód. 100 - Autorizado o uso da NF-e", AuthorizedAt: new DateTime(2026, 12, 1, 9, 30, 0),
            CompanyScoped: true);

        await h.Service(applier: h.Applier(fiscal)).IssueAsync(h.NoteKey, "tester", null);

        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Confirmed), (note.NfeStatus, note.InvoiceStatus));
        Assert.Equal(FiscalCoverageStatus.Active, await LinkStatusAsync(h, linkKey));
    }

    [Fact]
    public async Task Sap_counter_note_rejected_keeps_its_links_pending()
    {
        var (h, linkKey) = await CounterNoteWithPendingLinkAsync();
        var fiscal = new FakeSapFiscalDocumentSource();
        fiscal.PurchaseInvoiceInfos[CounterNoteIssueHarness.DocEntry] = new SapFiscalDocumentInfo(
            CounterNoteIssueHarness.DocEntry, null, false, false, null, Rejected: true,
            StatusReason: "Cód. 539 - Duplicidade de NF-e", CompanyScoped: true);

        await h.Service(applier: h.Applier(fiscal)).IssueAsync(h.NoteKey, "tester", null);

        var note = await h.NoteAsync();
        Assert.Equal((NfeStatus.Rejected, InvoiceStatus.Pending), (note.NfeStatus, note.InvoiceStatus));
        Assert.Equal(FiscalCoverageStatus.Pending, await LinkStatusAsync(h, linkKey));
    }

    // ---------- Confirmar com lançamento no SAP ----------

    private static async Task<Guid> AddPendingLinkAsync(PurchaseInvoiceSapScenario s)
    {
        var line = (await s.LoadAsync()).Items.Single();
        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key,
            PurchaseContractKey = Guid.NewGuid(), Quantity = 1_000m, Amount = 1_500m, Status = FiscalCoverageStatus.Pending,
            CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        s.Db.Context.FiscalCoverageLinks.Add(link);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return link.Key;
    }

    private static async Task<FiscalCoverageStatus> LinkStatusAsync(PurchaseInvoiceSapScenario s, Guid key)
    {
        s.Db.Context.ChangeTracker.Clear();
        return (await s.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == key)).Status;
    }

    [Fact]
    public async Task Confirm_posting_to_sap_activates_the_link_with_the_confirmation()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var linkKey = await AddPendingLinkAsync(s);

        await s.ConfirmAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal(FiscalCoverageStatus.Active, await LinkStatusAsync(s, linkKey));
        Assert.Equal((1, 1, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
    }

    [Fact]
    public async Task Sap_posting_failure_rolls_the_activation_back_with_the_confirmation()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var linkKey = await AddPendingLinkAsync(s);
        s.Sap.FailConvertWith = new DefaultException("SAP recusou");

        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        await s.AssertNothingPostedInSiagroAsync();
        Assert.Equal(FiscalCoverageStatus.Pending, await LinkStatusAsync(s, linkKey));
        Assert.Equal(1, s.Counting.Rollbacks);
    }
}
