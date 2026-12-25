using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>Estorno manual do vínculo de cobertura de COMPRA (GAC-1226 A1, tarefa 7): ramo de compra de <see cref="FiscalCoverageReverseLinkService"/>.</summary>
public class PurchaseCoverageReverseTests
{
    private const int UsageCode = 1;

    private static FiscalCoverageReverseLinkService Service(PurchaseCoverageSeed seed, FakeNfeNumberReservationService? reservation = null,
        string erp = "SAPB1") =>
        new(seed.Db.Context, TestConfiguration.Erp(erp), reservation ?? new FakeNfeNumberReservationService());

    private static List<FinancialDocument> Firms(PurchaseCoverageSeed seed, bool includeCanceled = false) =>
        seed.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation
                        && (includeCanceled || d.Status != FinancialDocumentStatus.Canceled))
            .ToList();

    /// <summary>NF confirmada com vínculo ativo e romaneio criado pelo serviço de vínculo (nasce o firme de R$ 20.000,00).</summary>
    private static async Task<(PurchaseInvoice Invoice, FiscalCoverageLink Link)> LinkWithFirmAsync(PurchaseCoverageSeed seed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var key = await new PurchaseCoverageCreateLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
                new FakeNfeNumberReservationService(), new PurchaseCoverageCarrierResolver(seed.Db),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"))
            .ExecuteAsync(new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, transaction.Key, 10_000m, 20_000m), "ana");
        return (invoice, (await seed.ReadLinksAsync()).Single(l => l.Key == key));
    }

    [Fact]
    public async Task Reverse_records_reason_user_and_date_marks_manual_and_cancels_the_loose_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        Assert.Single(Firms(seed));
        var before = DateTime.Now;

        await Service(seed).ExecuteAsync(link.Key, "  Vínculo errado  ", "maria");

        var reversed = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, reversed.Status);
        Assert.Equal("Vínculo errado", reversed.ReversalReason);
        Assert.Equal("maria", reversed.ReversedBy);
        Assert.True(reversed.ReversedManually);
        Assert.True(reversed.ReversedAt >= before);
        Assert.Empty(Firms(seed));
        Assert.Single(Firms(seed, includeCanceled: true));
    }

    [Fact]
    public async Task Reverse_takes_the_lock_of_the_purchase_document_that_carries_the_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, link) = await LinkWithFirmAsync(seed);
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).ExecuteAsync(link.Key, "motivo", "maria");

        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal([invoice.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Lock_comes_before_the_status_validation()
    {
        // Vínculo já estornado seria recusado pela validação; com a trava ocupada, quem responde é a trava.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        await Service(seed).ExecuteAsync(link.Key, "primeiro", "maria");

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }).ExecuteAsync(link.Key, "segundo", "maria"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
    }

    [Fact]
    public async Task Busy_lock_refuses_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }).ExecuteAsync(link.Key, "motivo", "maria"));

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
        Assert.Single(Firms(seed));
    }

    [Fact]
    public async Task Settled_firm_refuses_and_nothing_changes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        var firm = await seed.Db.Context.FinancialDocuments.SingleAsync(d => d.OriginKey == link.Key);
        firm.SettledAmount = 100m;
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, "motivo", "maria"));

        Assert.Equal(SiagroB1.Infra.Queries.PurchaseFirmPayableRules.SettledRefusal(firm.Code), ex.Message);
        await using var fresh = seed.FreshContext();
        var stored = await fresh.FiscalCoverageLinks.AsNoTracking().SingleAsync(l => l.Key == link.Key);
        Assert.Equal(FiscalCoverageStatus.Active, stored.Status);
        Assert.Null(stored.ReversalReason);
        Assert.Equal(FinancialDocumentStatus.Open, (await fresh.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == firm.Key)).Status);
    }

    [Fact]
    public async Task Composed_firm_refuses_and_nothing_changes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        var firm = await seed.Db.Context.FinancialDocuments.SingleAsync(d => d.OriginKey == link.Key);
        seed.Db.Context.Set<FinancialDocumentComposition>().Add(new FinancialDocumentComposition
        {
            Key = Guid.NewGuid(), ProvisionalDocumentKey = Guid.NewGuid(), ComposedDocumentKey = firm.Key, Amount = firm.NetAmount,
        });
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, "motivo", "maria"));

        Assert.Equal(SiagroB1.Infra.Queries.PurchaseFirmPayableRules.ComposedRefusal(firm.Code, null), ex.Message);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
        Assert.Single(Firms(seed));
    }

    [Fact]
    public async Task Reverse_without_reason_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, "   ", "maria"));

        Assert.Equal("Informe o motivo do estorno do vínculo.", ex.Message);
    }

    [Fact]
    public async Task Reason_over_500_characters_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, new string('x', 501), "maria"));

        Assert.Equal("O motivo do estorno deve ter até 500 caracteres.", ex.Message);
    }

    [Fact]
    public async Task Already_reversed_link_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        await Service(seed).ExecuteAsync(link.Key, "primeiro", "maria");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, "segundo", "maria"));

        Assert.Equal("Este vínculo já foi estornado.", ex.Message);
    }

    [Fact]
    public async Task Purchase_switch_off_refuses_with_the_purchase_message()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(link.Key, "motivo", "maria"));

        Assert.Equal("A cobertura fiscal de compra não está ligada.", ex.Message);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Fact]
    public async Task Contract_only_pending_link_is_reversed_without_touching_firms()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, status: FiscalCoverageStatus.Pending);

        await Service(seed).ExecuteAsync(link.Key, "motivo", "maria");

        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    /// <summary>
    /// Revisão final I4: estornar o vínculo pela NF ou pelo contrato limpa a marca de "conciliado" do romaneio, como a tela de
    /// conciliação. O banco do teste não tem o interceptor: quem limpa é o serviço.
    /// </summary>
    [Fact]
    public async Task Reverse_clears_the_reconciled_stamp_of_the_romaneio()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, link) = await LinkWithFirmAsync(seed);
        var stamped = await seed.Db.Context.StorageTransactions.SingleAsync(t => t.Key == link.StorageTransactionKey);
        stamped.FiscalReconciledAt = new DateTime(2026, 12, 20);
        stamped.FiscalReconciledBy = "ana";
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();

        await Service(seed).ExecuteAsync(link.Key, "motivo", "maria");

        await using var fresh = seed.FreshContext();
        var cleared = await fresh.StorageTransactions.AsNoTracking().SingleAsync(t => t.Key == link.StorageTransactionKey);
        Assert.Equal((null, null), (cleared.FiscalReconciledAt, cleared.FiscalReconciledBy));
    }
}
