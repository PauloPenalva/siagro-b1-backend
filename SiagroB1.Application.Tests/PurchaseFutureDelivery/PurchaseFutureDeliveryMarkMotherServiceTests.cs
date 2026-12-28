using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>"Marcar como NF mãe" (GAC-1226 parte B, spec §6.3) num documento comum já confirmado de 30.000 kg a R$ 2,00.</summary>
public class PurchaseFutureDeliveryMarkMotherServiceTests
{
    private const int RowId = 901;

    private static PurchaseFutureDeliveryMarkMotherService Service(Seed seed) =>
        new(seed.Db, TestConfiguration.Erp(seed.Erp), seed.Locks, seed.Rules(),
            FinancialDocumentTestServices.FirmSync(seed.Db, null, seed.Erp),
            NullLogger<PurchaseFutureDeliveryMarkMotherService>.Instance);

    private static async Task MarkAsync(Seed seed, Guid key)
    {
        seed.Db.Context.ChangeTracker.Clear();
        await Service(seed).ExecuteAsync(key, "ana");
    }

    /// <summary>A linha do documento, com natureza: sem ela não há título firme.</summary>
    private static async Task<PurchaseInvoiceItem> LineAsync(Seed seed, PurchaseInvoice invoice)
    {
        seed.Db.Context.ChangeTracker.Clear();
        (await seed.Db.Context.PurchaseInvoicesItems.SingleAsync(l => l.PurchaseInvoiceKey == invoice.Key)).UsageCode = 1;
        await seed.Db.SaveChangesAsync();
        return (await seed.LoadAsync(invoice.Key)).Items.Single();
    }

    private static async Task<List<FinancialDocument>> FirmsAsync(Seed seed)
    {
        await using var fresh = seed.Coverage.FreshContext();
        return await fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation).ToListAsync();
    }

    private static async Task AssertRefusedAsync(Seed seed, Guid key, string message,
        PurchaseFutureDeliveryRole roleAfter = None)
    {
        var refusal = await Assert.ThrowsAsync<DefaultException>(() => MarkAsync(seed, key));

        Assert.Equal(message, refusal.Message);
        Assert.Equal(0, seed.Locks.LocksHeld);
        Assert.Equal(roleAfter, (await seed.LoadAsync(key)).FutureDeliveryRole);
        Assert.Empty(await FirmsAsync(seed));
    }

    [Fact]
    public async Task Contract_only_links_become_mother_links_with_a_firm_and_leave_the_delivery_coverage()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, change: i => i.RowId = RowId);
        var line = await LineAsync(seed, invoice);
        var active = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 10_000m, 20_000m);
        var pending = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 5_000m, 10_000m, status: FiscalCoverageStatus.Pending);
        var reversed = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 7_000m, 14_000m, status: FiscalCoverageStatus.Reversed);
        seed.Db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = new string('1', 44), Source = ReceivedDfeSource.SapAddon, PurchaseInvoiceDocEntry = RowId,
            CoverageSituation = ReceivedDfeCoverageSituation.Partial,
        });
        await seed.Db.SaveChangesAsync();
        var before = await SummaryAsync(seed);
        Assert.Equal((10_000m, 5_000m, 20_000m), (before.CoveredQuantity, before.PendingQuantity, before.CoveredAmount));

        await MarkAsync(seed, invoice.Key);

        var saved = await seed.LoadAsync(invoice.Key);
        Assert.Equal((Mother, InvoiceStatus.Confirmed, "ana"), (saved.FutureDeliveryRole, saved.InvoiceStatus, saved.UpdatedBy));
        var links = (await seed.Coverage.ReadLinksAsync()).ToDictionary(l => l.Key, l => (l.Kind, l.Status));
        Assert.Equal((FiscalCoverageKind.FutureDeliveryInvoice, FiscalCoverageStatus.Active), links[active.Key]);
        Assert.Equal((FiscalCoverageKind.FutureDeliveryInvoice, FiscalCoverageStatus.Pending), links[pending.Key]);
        Assert.Equal((FiscalCoverageKind.Invoice, FiscalCoverageStatus.Reversed), links[reversed.Key]);

        // Só o vínculo ativo tem firme: ele lê do banco o papel já gravado.
        var firm = Assert.Single(await FirmsAsync(seed));
        Assert.Equal((active.Key, 20_000m, seed.Coverage.Contract1.Key, invoice.Key),
            (firm.OriginKey!.Value, firm.NetAmount, firm.PurchaseContractKey!.Value, firm.PurchaseInvoiceKey!.Value));

        var after = await SummaryAsync(seed);
        Assert.Equal((0m, 0m, 0m, 0m), (after.CoveredQuantity, after.PendingQuantity, after.CoveredAmount, after.ContractOnlyQuantity));
        Assert.Equal(invoice.Key, Assert.Single(after.FutureDelivery).MotherKey);

        // A caixa passa à régua da mãe: sem remessa.
        await using var fresh = seed.Coverage.FreshContext();
        Assert.Equal(ReceivedDfeCoverageSituation.None, (await fresh.ReceivedDfes.SingleAsync()).CoverageSituation);
        Assert.Equal([invoice.Key], seed.Locks.LockedKeys);
        Assert.Equal(0, seed.Locks.LocksHeld);

        static async Task<Domain.Dtos.PurchaseCoverageContractDto> SummaryAsync(Seed seed) =>
            await new PurchaseCoverageSummaryService(seed.Coverage.FreshContext(), TestConfiguration.Erp("SAPB1"),
                new PurchaseCoverageCarrierResolver(seed.Db)).ForContractAsync(seed.Coverage.Contract1.Key);
    }

    [Fact]
    public async Task A_document_without_links_just_becomes_a_mother()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);

        await MarkAsync(seed, invoice.Key);

        Assert.Equal(Mother, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
        Assert.Empty(await FirmsAsync(seed));
    }

    [Fact]
    public async Task A_live_link_with_a_delivery_is_refused_and_a_reversed_one_is_not()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var line = await LineAsync(seed, invoice);
        var delivery = await seed.Coverage.AddTransactionAsync(seed.Coverage.Contract1, 10_000m);
        var contractOnly = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 5_000m, 10_000m);
        var link = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 10_000m, 20_000m, delivery);

        await AssertRefusedAsync(seed, invoice.Key, "Estorne os vínculos com entregas antes de marcar como NF mãe.");
        Assert.Equal(FiscalCoverageKind.Invoice, (await seed.Coverage.ReadLinksAsync()).Single(l => l.Key == contractOnly.Key).Kind);

        seed.Db.Context.ChangeTracker.Clear();
        (await seed.Db.Context.FiscalCoverageLinks.SingleAsync(l => l.Key == link.Key)).Status = FiscalCoverageStatus.Reversed;
        await seed.Db.SaveChangesAsync();
        await MarkAsync(seed, invoice.Key);
        Assert.Equal(Mother, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
    }

    [Fact]
    public async Task An_unconverted_old_reconciliation_is_refused_like_a_delivery_link()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var delivery = await seed.Coverage.AddTransactionAsync(seed.Coverage.Contract1, 10_000m);
        await seed.Coverage.AddReconciliationAsync(await LineAsync(seed, invoice), delivery, 10_000m);

        await AssertRefusedAsync(seed, invoice.Key, "Estorne os vínculos com entregas antes de marcar como NF mãe.");
    }

    [Theory]
    [InlineData(InvoiceStatus.Pending)]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.Returned)]
    public async Task Only_a_confirmed_document_can_be_marked(InvoiceStatus status)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, status);

        await AssertRefusedAsync(seed, invoice.Key, "Só documento confirmado pode ser marcado como NF mãe.");
    }

    [Theory]
    [InlineData(Mother)]
    [InlineData(Remittance)]
    public async Task A_document_with_a_role_is_refused(PurchaseFutureDeliveryRole role)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(role);

        await AssertRefusedAsync(seed, invoice.Key, "Este documento já é NF mãe ou remessa de entrega futura.", role);
    }

    public static TheoryData<string> CannotHaveRole => ["return", "complement", "custody", "kind", "origin"];

    [Theory]
    [MemberData(nameof(CannotHaveRole))]
    public async Task A_document_that_cannot_have_a_role_is_refused(string reason)
    {
        var seed = await Seed.CreateAsync();
        var other = await seed.AddAsync(None);
        var invoice = await seed.AddAsync(None, change: i =>
        {
            switch (reason)
            {
                case "return": i.InvoiceType = PurchaseInvoiceType.Return; break;
                case "complement": i.InvoiceType = PurchaseInvoiceType.IcmsComplement; break;
                case "custody": i.CustodyStorageTransactionKey = Guid.NewGuid(); break;
                case "kind": i.TaxDocumentKind = Enum.GetValues<TaxDocumentKind>().First(k => k != TaxDocumentKind.Nfe); break;
                case "origin": i.PurchaseInvoiceOriginKey = other.Key; break;
            }
        });

        await AssertRefusedAsync(seed, invoice.Key, "Este documento não pode ser NF mãe nem remessa de entrega futura.");
    }

    [Fact]
    public async Task A_producer_note_and_a_counter_note_are_refused()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var counterNote = await seed.AddAsync(None, change: i => i.ProducerInvoiceKey = invoice.Key);
        await AssertRefusedAsync(seed, counterNote.Key, PurchaseFutureDeliveryRules.ProducerNotAvailableMessage);

        seed.Producer = true;
        await AssertRefusedAsync(seed, invoice.Key, PurchaseFutureDeliveryRules.ProducerNotAvailableMessage);
    }

    [Fact]
    public async Task A_document_with_a_live_return_is_refused_and_a_cancelled_return_does_not_count()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var back = await seed.AddAsync(None, mother: invoice.Key, type: PurchaseInvoiceType.Return);

        await AssertRefusedAsync(seed, invoice.Key, "Devolução de NF de entrega futura ainda não está disponível.");

        seed.Db.Context.ChangeTracker.Clear();
        (await seed.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == back.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await seed.Db.SaveChangesAsync();
        await MarkAsync(seed, invoice.Key);
        Assert.Equal(Mother, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
    }

    /// <summary>O firme só é pedido depois de gravado o papel: se ele for recusado, o documento volta a ser comum, e não mãe sem título.</summary>
    [Fact]
    public async Task A_refused_firm_undoes_the_mark()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        var line = await LineAsync(seed, invoice);
        var link = await seed.Coverage.AddLinkAsync(line, seed.Coverage.Contract1, 10_000m, 20_000m);
        seed.Db.Context.ChangeTracker.Clear();
        (await seed.Db.Context.PurchaseInvoicesItems.SingleAsync(i => i.Key == line.Key)).UnitOfMeasureCode = "SC";
        await seed.Db.SaveChangesAsync();

        var refusal = await Assert.ThrowsAsync<DefaultException>(() => MarkAsync(seed, invoice.Key));

        Assert.StartsWith("Cadastre o fator da unidade SC", refusal.Message);
        Assert.Equal(None, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
        Assert.Equal((link.Key, FiscalCoverageKind.Invoice, FiscalCoverageStatus.Active),
            (await seed.Coverage.ReadLinksAsync()).Select(l => (l.Key, l.Kind, l.Status)).Single());
        Assert.Empty(await FirmsAsync(seed));
        Assert.Equal(0, seed.Locks.LocksHeld);
    }

    [Fact]
    public async Task Busy_lock_refuses_and_writes_nothing()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        seed.Locks.EmissionBusy = true;

        await AssertRefusedAsync(seed, invoice.Key, FiscalCoverageManualGuard.BusyMessage);
    }

    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public async Task Without_the_feature_it_is_refused_before_the_lock(string erp)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None);
        if (erp == "SAPB1")
            await seed.TurnOffAsync();
        seed.Erp = erp;

        await AssertRefusedAsync(seed, invoice.Key, FiscalCoverageManualGuard.DisabledMessage);
        Assert.Equal(0, seed.Locks.LockAttempts);
    }

    [Fact]
    public async Task Unknown_document_is_not_found()
    {
        var seed = await Seed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => MarkAsync(seed, Guid.NewGuid()));
    }

    [Fact]
    public void Live_returns_query_translates_to_sql()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=.;Database=x").Options);

        var sql = PurchaseFutureDeliveryRules.LiveReturns(context, Guid.NewGuid()).ToQueryString();

        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];
        foreach (var part in new[] { "[PurchaseInvoiceOriginKey] = @", "[InvoiceType] = ", "[InvoiceStatus] <> " })
            Assert.Contains(part, where);
    }
}
