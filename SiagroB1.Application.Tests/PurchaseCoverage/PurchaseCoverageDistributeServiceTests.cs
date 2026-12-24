using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.DocNumbers;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>"Distribuir nas entregas" (GAC-1226 A1, tarefa 7): o vínculo só de contrato vira vínculos por romaneio.</summary>
public class PurchaseCoverageDistributeServiceTests
{
    private const int UsageCode = 1;

    private static PurchaseCoverageDistributeService Service(PurchaseCoverageSeed seed, FakeNfeNumberReservationService? reservation = null,
        string erp = "SAPB1") =>
        new(seed.Db.Context, TestConfiguration.Erp(erp), reservation ?? new FakeNfeNumberReservationService(),
            FinancialDocumentTestServices.FirmSync(seed.Db, null, erp));

    private static List<FinancialDocument> Firms(PurchaseCoverageSeed seed) =>
        seed.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation && d.Status != FinancialDocumentStatus.Canceled)
            .ToList();

    /// <summary>NF de 30.000 kg/R$ 60.000,00 e vínculo só de contrato de 10.000 kg/R$ 20.000,00 (PC-1).</summary>
    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line, FiscalCoverageLink Link)> ContractOnlyAsync(
        PurchaseCoverageSeed seed, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: status);
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m,
            status: status == InvoiceStatus.Confirmed ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending);
        return (invoice, line, link);
    }

    [Fact]
    public async Task Distribute_creates_one_link_per_delivery_and_one_contract_only_remainder()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 3_000m);

        var keys = await Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 6_000m), new PurchaseCoverageDistribution(t2.Key, 3_000m)], "maria");

        Assert.Equal(3, keys.Count);
        var links = await seed.ReadLinksAsync();
        var reversed = Assert.Single(links, l => l.Key == original.Key);
        Assert.Equal(FiscalCoverageStatus.Reversed, reversed.Status);
        Assert.Equal("Distribuído nas entregas", reversed.ReversalReason);
        Assert.Equal("maria", reversed.ReversedBy);
        Assert.True(reversed.ReversedManually);

        var created = links.Where(l => l.Key != original.Key).ToList();
        Assert.Equal(3, created.Count);
        Assert.All(created, l =>
        {
            Assert.Equal(original.Key, l.ReplacesLinkKey);
            Assert.Equal(FiscalCoverageStatus.Active, l.Status);
            Assert.Equal(FiscalCoverageSide.Purchase, l.Side);
            Assert.Equal(FiscalCoverageKind.Invoice, l.Kind);
            Assert.Equal(FiscalCoverageOrigin.Manual, l.Origin);
            Assert.Equal("maria", l.CreatedBy);
            Assert.Equal(line.Key, l.PurchaseInvoiceItemKey);
            Assert.Equal(seed.Contract1.Key, l.PurchaseContractKey);
        });
        var first = Assert.Single(created, l => l.StorageTransactionKey == t1.Key);
        var second = Assert.Single(created, l => l.StorageTransactionKey == t2.Key);
        var rest = Assert.Single(created, l => l.StorageTransactionKey == null);
        Assert.Equal((6_000m, 12_000m), (first.Quantity, first.Amount));
        Assert.Equal((3_000m, 6_000m), (second.Quantity, second.Amount));
        Assert.Equal((1_000m, 2_000m), (rest.Quantity, rest.Amount));
        Assert.Equal(keys.ToHashSet(), created.Select(l => l.Key).ToHashSet());
    }

    [Fact]
    public async Task Each_delivery_with_transaction_gets_its_own_active_firm_and_the_remainder_none()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 3_000m);

        await Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 6_000m), new PurchaseCoverageDistribution(t2.Key, 3_000m)], "maria");

        var firms = Firms(seed);
        Assert.Equal(2, firms.Count);
        Assert.Equal([6_000m, 12_000m], firms.Select(f => f.NetAmount).Order().ToArray());
        var links = await seed.ReadLinksAsync();
        Assert.Equal(links.Where(l => l.StorageTransactionKey != null && l.Origin == FiscalCoverageOrigin.Manual && l.ReplacesLinkKey != null)
            .Select(l => l.Key).Order(), firms.Select(f => f.OriginKey!.Value).Order());
    }

    [Fact]
    public async Task Distributing_everything_leaves_no_remainder()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 4_000m);

        await Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 6_000m), new PurchaseCoverageDistribution(t2.Key, 4_000m)], "maria");

        var created = (await seed.ReadLinksAsync()).Where(l => l.Key != original.Key).ToList();
        Assert.Equal(2, created.Count);
        Assert.Equal(20_000m, created.Sum(l => l.Amount));
        Assert.Equal(10_000m, created.Sum(l => l.Quantity));
    }

    [Fact]
    public async Task Pending_link_distributes_into_pending_links_without_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed, InvoiceStatus.Pending);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);

        await Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 6_000m)], "maria");

        var created = (await seed.ReadLinksAsync()).Where(l => l.Key != original.Key).ToList();
        Assert.All(created, l => Assert.Equal(FiscalCoverageStatus.Pending, l.Status));
        Assert.Empty(Firms(seed));
    }

    [Fact]
    public async Task Transaction_of_another_contract_refuses_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var good = await seed.AddTransactionAsync(seed.Contract1, 3_000m);
        var other = await seed.AddTransactionAsync(seed.Contract2, 3_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(good.Key, 3_000m), new PurchaseCoverageDistribution(other.Key, 3_000m)], "maria"));

        Assert.Equal($"O romaneio {other.Code} não está alocado no contrato PC-1.", ex.Message);
        var links = await seed.ReadLinksAsync();
        var stored = Assert.Single(links);
        Assert.Equal(FiscalCoverageStatus.Active, stored.Status);
        Assert.Null(stored.ReversalReason);
        Assert.Empty(Firms(seed));
    }

    [Fact]
    public async Task Remainder_within_tolerance_is_treated_as_fully_distributed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 3_999m);

        await Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 6_000m), new PurchaseCoverageDistribution(t2.Key, 3_999.999m)], "maria");

        var created = (await seed.ReadLinksAsync()).Where(l => l.Key != original.Key).ToList();
        Assert.Equal(2, created.Count);
        Assert.All(created, l => Assert.NotNull(l.StorageTransactionKey));
        Assert.All(created, l => Assert.True(l.Quantity > 0m && l.Amount > 0m));
        Assert.Equal(10_000m, created.Sum(l => l.Quantity));
        Assert.Equal(20_000m, created.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Remainder_with_zero_amount_is_not_created()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        // Sobra de 0,002 kg (acima da tolerância) levaria R$ 0,00 (20.000 × 0,002 ÷ 10.000 = 0,004): tudo vai para a entrega.
        await Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 9_999.998m)], "maria");

        var created = Assert.Single((await seed.ReadLinksAsync()).Where(l => l.Key != original.Key));
        Assert.Equal((10_000m, 20_000m, t1.Key), (created.Quantity, created.Amount, created.StorageTransactionKey));
    }

    [Fact]
    public async Task Duplicate_transaction_in_parts_refuses_before_the_lock()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var reservation = new FakeNfeNumberReservationService();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, reservation).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 2_000m), new PurchaseCoverageDistribution(t1.Key, 3_000m)], "maria"));

        Assert.Equal("A mesma entrega aparece mais de uma vez.", ex.Message);
        Assert.Equal(0, reservation.LockAttempts);
        Assert.Single(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Uneven_parts_keep_the_amount_sum_equal_to_the_original()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var original = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000.01m);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 3_333m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 3_333m);
        var t3 = await seed.AddTransactionAsync(seed.Contract1, 3_334m);

        await Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 3_333m), new PurchaseCoverageDistribution(t2.Key, 3_333m),
             new PurchaseCoverageDistribution(t3.Key, 3_334m)], "maria");

        var created = (await seed.ReadLinksAsync()).Where(l => l.Key != original.Key).ToList();
        Assert.Equal(3, created.Count);
        Assert.Equal(20_000.01m, created.Sum(l => l.Amount));
        Assert.Equal(10_000m, created.Sum(l => l.Quantity));
    }

    [Fact]
    public async Task Link_with_transaction_cannot_be_distributed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var t = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var original = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, t);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t.Key, 5_000m)], "maria"));

        Assert.Equal("Só o vínculo sem romaneio pode ser distribuído nas entregas.", ex.Message);
    }

    [Fact]
    public async Task Reversed_link_cannot_be_distributed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t = await seed.AddTransactionAsync(seed.Contract1, 5_000m);
        await Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t.Key, 5_000m)], "maria");

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t.Key, 5_000m)], "maria"));

        Assert.Equal("Este vínculo já foi estornado.", ex.Message);
    }

    [Fact]
    public async Task Sum_over_the_link_kg_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 4_500m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(original.Key,
            [new PurchaseCoverageDistribution(t1.Key, 6_000m), new PurchaseCoverageDistribution(t2.Key, 4_500m)], "maria"));

        Assert.Equal("A distribuição passa dos 10.000 kg do vínculo.", ex.Message);
        Assert.Single(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Sum_within_tolerance_is_accepted_and_totals_stay_at_the_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 10_000.001m)], "maria");

        var created = Assert.Single((await seed.ReadLinksAsync()).Where(l => l.Key != original.Key));
        Assert.Equal((10_000m, 20_000m), (created.Quantity, created.Amount));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Part_with_zero_or_negative_kg_refuses(int kg)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, kg)], "maria"));

        Assert.Equal("Informe kg maiores que zero em cada entrega.", ex.Message);
    }

    [Fact]
    public async Task No_parts_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(original.Key, [], "maria"));

        Assert.Equal("Informe ao menos uma entrega.", ex.Message);
    }

    [Fact]
    public async Task Unknown_link_is_not_found()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();

        var ex = await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(seed).ExecuteAsync(Guid.NewGuid(), [new PurchaseCoverageDistribution(Guid.NewGuid(), 1m)], "maria"));

        Assert.Equal("Vínculo não encontrado.", ex.Message);
    }

    [Fact]
    public async Task Switch_off_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(Guid.NewGuid(), 1m)], "maria"));

        Assert.Equal("A cobertura fiscal de compra não está ligada.", ex.Message);
    }

    [Fact]
    public async Task Lock_is_taken_once_on_the_invoice_key_and_released()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 6_000m)], "maria");

        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal([invoice.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Lock_comes_before_the_validation_reads()
    {
        // Vínculo com romaneio seria recusado pela validação; com a trava ocupada, quem responde é a trava.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var t = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var original = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, t);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true })
                .ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t.Key, 5_000m)], "maria"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
    }

    [Fact]
    public async Task Busy_lock_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true })
                .ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 6_000m)], "maria"));

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    /// <summary>Numeração que recusa: o firme falha depois dos Add, antes do SaveChanges.</summary>
    private sealed class RefusingSequence() : DocNumberSequenceService(null!)
    {
        public override Task<DocNumberAssignment> AssignAsync(DocNumberRequest request) =>
            throw new DefaultException("Numeração indisponível.");
    }

    [Fact]
    public async Task Firm_sync_refusal_leaves_nothing_written()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, _, original) = await ContractOnlyAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        var service = new PurchaseCoverageDistributeService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService(),
            new FinancialDocumentsFirmSyncService(seed.Db, new RefusingSequence(), new FinancialDocumentChangeLogService(seed.Db.Context),
                new SiagroB1.Application.Services.UsageService(seed.Db, NullLogger<SiagroB1.Application.Services.UsageService>.Instance),
                TestConfiguration.Erp("SAPB1"), new FinancialDocumentsNettingService(seed.Db)));

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            service.ExecuteAsync(original.Key, [new PurchaseCoverageDistribution(t1.Key, 6_000m)], "maria"));

        Assert.Equal("Numeração indisponível.", ex.Message);
        var stored = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal(FiscalCoverageStatus.Active, stored.Status);
        Assert.Empty(Firms(seed));
    }
}
