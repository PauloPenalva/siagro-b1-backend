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
        public int Rollbacks { get; private set; }
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();

        public Task RollbackAsync()
        {
            Rollbacks++;
            return inner.RollbackAsync();
        }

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
    public async Task Active_link_and_its_firm_are_untouched_by_the_confirmation()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction);
        await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "ana");
        await seed.Db.SaveChangesAsync();
        var firm = Assert.Single(ActiveFirms(seed));
        var pending = await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m,
            await seed.AddTransactionAsync(seed.Contract2, 5_000m), FiscalCoverageStatus.Pending);
        seed.Db.Context.ChangeTracker.Clear();

        await Confirm(seed).ExecuteAsync(invoice.Key, "bia");

        // O Active de antes não ganha segundo firme nem é tocado; só o Pending vira Active e ganha o dele.
        var firms = ActiveFirms(seed);
        Assert.Equal(2, firms.Count);
        var kept = Assert.Single(firms, f => f.OriginKey == link.Key);
        Assert.Equal((firm.Key, 20_000m, "ana"), (kept.Key, kept.NetAmount, kept.UpdatedBy));
        Assert.Single(firms, f => f.OriginKey == pending.Key);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, pending.Key)).Status);
    }

    [Theory]
    [InlineData(NfeStatus.Cancelled)]
    [InlineData(NfeStatus.Denied)]
    public async Task Document_with_dead_nfe_keeps_the_link_pending(NfeStatus nfeStatus)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await PendingInvoiceAsync(seed);
        invoice.NfeStatus = nfeStatus;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, transaction, FiscalCoverageStatus.Pending);

        await Confirm(seed).ExecuteAsync(invoice.Key, "ana");

        Assert.Equal(InvoiceStatus.Confirmed, await ReadStatusAsync(seed, invoice.Key));
        Assert.Equal(FiscalCoverageStatus.Pending, (await ReadLinkAsync(seed, link.Key)).Status);
        Assert.Empty(ActiveFirms(seed));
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

    /// <summary>
    /// Vínculo Pending na linha do documento do cenário SAP (TRIGO 1.000 kg × R$ 1,50). Com romaneio: contrato CP-SAP e
    /// romaneio gravados no banco do cenário, para o firme nascer (1.000 kg → R$ 1.500,00); sem: só de contrato.
    /// </summary>
    private static async Task<(Guid LinkKey, Guid ContractKey)> AddPendingLinkAsync(PurchaseInvoiceSapScenario s,
        bool withTransaction = false)
    {
        var context = s.Db.Context;
        var line = (await s.LoadAsync()).Items.Single();
        var contractKey = Guid.NewGuid();
        Guid? transactionKey = null;
        if (withTransaction)
        {
            context.PurchaseContracts.Add(new PurchaseContract
            {
                Key = contractKey, Code = "CP-SAP", CardCode = PurchaseNfeTestSeed.Supplier, ItemCode = "TRIGO",
                UnitOfMeasureCode = "KG", HarvestSeasonCode = "25/26", Status = ContractStatus.Approved,
                TotalVolume = 1_000_000m, FreightTerms = FreightTerms.Cif, DeliveryLocationCode = "01",
            });
            transactionKey = Guid.NewGuid();
            context.StorageTransactions.Add(new StorageTransaction
            {
                Key = transactionKey.Value, Code = "RM-SAP-1", BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier,
                ItemCode = "TRIGO", UnitOfMeasureCode = "KG", WarehouseCode = "PORTO", TruckCode = "ABC1D23",
                TransactionType = StorageTransactionType.Purchase, TransactionStatus = StorageTransactionsStatus.Confirmed,
                TransactionDate = new DateTime(2026, 11, 29), GrossWeight = 1_000m, NetWeight = 1_000m,
            });
        }

        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key,
            PurchaseContractKey = contractKey, StorageTransactionKey = transactionKey, Quantity = 1_000m, Amount = 1_500m,
            Status = FiscalCoverageStatus.Pending, CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        context.FiscalCoverageLinks.Add(link);
        await s.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return (link.Key, contractKey);
    }

    private static async Task<FiscalCoverageStatus> LinkStatusAsync(PurchaseInvoiceSapScenario s, Guid key)
    {
        s.Db.Context.ChangeTracker.Clear();
        return (await s.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == key)).Status;
    }

    private static async Task<List<FinancialDocument>> SapFirmsAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation).ToListAsync();
    }

    [Fact]
    public async Task Confirm_posting_to_sap_activates_the_link_with_the_confirmation()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var (linkKey, _) = await AddPendingLinkAsync(s);

        await s.ConfirmAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal(FiscalCoverageStatus.Active, await LinkStatusAsync(s, linkKey));
        Assert.Equal((1, 1, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
    }

    /// <summary>
    /// O firme nasce pelo ramo transacional do SAP: numeração e título pedidos dentro da transação do lançamento, gravados
    /// no SaveChanges que vem depois do PostAsync, com o commit.
    /// </summary>
    [Fact]
    public async Task Confirm_posting_to_sap_creates_the_firm_of_the_link_inside_the_posting_transaction()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var (linkKey, contractKey) = await AddPendingLinkAsync(s, withTransaction: true);

        await s.ConfirmAsync();

        Assert.Equal((1, 1, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
        Assert.Equal(PurchaseInvoiceSapScenario.DocEntry, (await s.LoadAsync()).SapDocEntry);
        Assert.Equal(FiscalCoverageStatus.Active, await LinkStatusAsync(s, linkKey));
        var firm = Assert.Single(await SapFirmsAsync(s));
        Assert.Equal((linkKey, contractKey, s.Key, 1_500m, FinancialDocumentStatus.Open),
            (firm.OriginKey, firm.PurchaseContractKey, firm.PurchaseInvoiceKey, firm.NetAmount, firm.Status));
        Assert.Equal("RM-SAP-1", firm.StorageTransactionCode);
    }

    /// <summary>
    /// Falha ANTES da gravação (o SAP recusa a efetivação): nada foi gravado, então o vínculo segue Pending sem depender do
    /// rollback — este teste só prova que a recusa do SAP não deixa ativação para trás. O desfazer de verdade é o caso
    /// seguinte (gravação que cai depois do lançamento).
    /// </summary>
    [Fact]
    public async Task Sap_refusal_before_the_save_leaves_the_link_pending()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var (linkKey, _) = await AddPendingLinkAsync(s);
        s.Sap.FailConvertWith = new DefaultException("SAP recusou");

        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        await s.AssertNothingPostedInSiagroAsync();
        Assert.Equal(FiscalCoverageStatus.Pending, await LinkStatusAsync(s, linkKey));
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    /// <summary>
    /// A nota JÁ está no SAP e a gravação do Siagro cai: é aqui que a ativação depende do rollback da transação.
    /// O que este teste prova (EF InMemory não tem transação real): a ativação e o firme estavam ENFILEIRADOS na unidade de
    /// trabalho que caiu (Modified/Added no change tracker), o caminho de falha correu (mensagem de nota lançada, um
    /// rollback) e nenhum contexto novo vê vínculo Active nem firme. Que o ROLLBACK do SQL Server desfaz uma gravação já
    /// enviada fica para a verificação em SQL Server (Tarefa 19).
    /// </summary>
    [Fact]
    public async Task Save_failure_after_sap_posting_leaves_no_activation_nor_firm()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var (linkKey, _) = await AddPendingLinkAsync(s, withTransaction: true);
        var unit = new SaveCountingUnitOfWork(s.Db, failSave: true);
        var confirm = TaxTestServices.PurchaseConfirm(s.Db, s.Erp, PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(),
            confirmDb: unit);

        var e = await Assert.ThrowsAsync<DefaultException>(() => confirm.ExecuteAsync(s.Key, "tester"));

        // A nota foi lançada no SAP antes da queda (senão a exceção seria a crua).
        Assert.Equal(SiagroB1.Application.Services.SAP.SapPurchaseInvoicePostService.SaveFailedMessage, e.Message);
        Assert.Equal((1, 1), (unit.Saves, unit.Rollbacks));
        // A ativação e o firme estavam na unidade de trabalho que caiu.
        var tracker = s.Db.Context.ChangeTracker;
        Assert.Contains(tracker.Entries<FiscalCoverageLink>(),
            x => x.Entity.Key == linkKey && x.Entity.Status == FiscalCoverageStatus.Active && x.State == EntityState.Modified);
        Assert.Contains(tracker.Entries<FinancialDocument>(),
            x => x.Entity.OriginKey == linkKey && x.State == EntityState.Added);

        Assert.Equal(FiscalCoverageStatus.Pending, await LinkStatusAsync(s, linkKey));
        Assert.Empty(await SapFirmsAsync(s));
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }
}
