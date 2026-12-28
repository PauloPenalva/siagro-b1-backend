using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>"Encerrar remessas" e "Reabrir remessas" da NF mãe (GAC-1226 parte B, spec §8).</summary>
public class PurchaseFutureDeliveryCloseRemittancesServiceTests
{
    private static async Task CloseAsync(Seed seed, Guid key, string? reason = "acordo")
    {
        seed.Db.Context.ChangeTracker.Clear();
        await new PurchaseFutureDeliveryCloseRemittancesService(seed.Db, TestConfiguration.Erp(seed.Erp), seed.Locks)
            .CloseAsync(key, reason, "ana");
    }

    private static async Task ReopenAsync(Seed seed, Guid key)
    {
        seed.Db.Context.ChangeTracker.Clear();
        await new PurchaseFutureDeliveryCloseRemittancesService(seed.Db, TestConfiguration.Erp(seed.Erp), seed.Locks)
            .ReopenAsync(key, "bia");
    }

    private static Task<PurchaseInvoice> ClosedMotherAsync(Seed seed, InvoiceStatus status = InvoiceStatus.Confirmed) =>
        seed.AddMotherAsync(status, change: i => (i.FutureDeliveryClosedAt, i.FutureDeliveryClosedBy, i.FutureDeliveryClosedReason) =
            (new DateTime(2026, 12, 1), "fiscal", "primeiro motivo"));

    private static async Task AssertRefusedAsync(Seed seed, Func<Task> action, Guid key, string message)
    {
        var before = await ClosingAsync(seed, key);

        Assert.Equal(message, (await Assert.ThrowsAsync<DefaultException>(action)).Message);

        Assert.Equal(before, await ClosingAsync(seed, key));
        Assert.Equal(0, seed.Locks.LocksHeld);
    }

    private static async Task<(DateTime?, string?, string?)> ClosingAsync(Seed seed, Guid key)
    {
        var i = await seed.LoadAsync(key);
        return (i.FutureDeliveryClosedAt, i.FutureDeliveryClosedBy, i.FutureDeliveryClosedReason);
    }

    /// <summary>Mãe de 100 t com o contrato aberto e 60 t remetidas.</summary>
    [Fact]
    public async Task Closing_turns_the_shortage_into_a_pending_return_and_reopening_undoes_it()
    {
        var seed = await Seed.CreateAsync();
        var (mother, line, _) = await seed.Coverage.AddLinkedMotherAsync(seed.Coverage.Contract1, 100_000m);
        var (_, remitted) = await seed.Coverage.AddRemittanceAsync(mother, 60_000m);
        remitted.PurchaseInvoiceItemOriginKey = line.Key;
        await seed.Db.SaveChangesAsync();
        Assert.Equal(PurchaseFutureDeliverySituation.InProgress, (await BalanceAsync()).Situation);

        var start = DateTime.Now;
        await CloseAsync(seed, mother.Key, "  produtor não entrega o resto  ");

        var (at, by, reason) = await ClosingAsync(seed, mother.Key);
        Assert.InRange(at!.Value, start, DateTime.Now);
        Assert.Equal(("ana", "produtor não entrega o resto"), (by, reason));
        var closed = await BalanceAsync();
        Assert.Equal((PurchaseFutureDeliverySituation.PendingReturn, 40_000m, true),
            (closed.Situation, closed.Lines.Single().BalanceKg, closed.ClosedManually));
        Assert.Equal([mother.Key], seed.Locks.LockedKeys);
        Assert.Equal(0, seed.Locks.LocksHeld);

        await ReopenAsync(seed, mother.Key);

        Assert.Equal((null, null, null), await ClosingAsync(seed, mother.Key));
        Assert.Equal("bia", (await seed.LoadAsync(mother.Key)).UpdatedBy);
        Assert.Equal(PurchaseFutureDeliverySituation.InProgress, (await BalanceAsync()).Situation);

        async Task<PurchaseFutureDeliveryBalance> BalanceAsync() =>
            (await new PurchaseFutureDeliveryBalanceService(seed.Coverage.FreshContext(), TestConfiguration.Erp("SAPB1"))
                .ForMotherAsync(mother.Key))!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Closing_needs_a_reason(string? reason)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();

        await AssertRefusedAsync(seed, () => CloseAsync(seed, mother.Key, reason), mother.Key, "Informe o motivo.");
    }

    [Fact]
    public async Task The_reason_goes_up_to_the_size_of_the_column()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();

        await AssertRefusedAsync(seed, () => CloseAsync(seed, mother.Key, new string('x', 501)), mother.Key,
            "O motivo deve ter até 500 caracteres.");
        await CloseAsync(seed, mother.Key, $" {new string('x', 500)} ");

        Assert.Equal(new string('x', 500), (await seed.LoadAsync(mother.Key)).FutureDeliveryClosedReason);
    }

    [Theory]
    [InlineData(None)]
    [InlineData(Remittance)]
    public async Task Only_a_mother_can_be_closed_or_reopened(PurchaseFutureDeliveryRole role)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(role);

        await AssertRefusedAsync(seed, () => CloseAsync(seed, invoice.Key), invoice.Key, PurchaseFutureDeliveryBalanceService.NotAMotherMessage);
        await AssertRefusedAsync(seed, () => ReopenAsync(seed, invoice.Key), invoice.Key, PurchaseFutureDeliveryBalanceService.NotAMotherMessage);
    }

    [Theory]
    [InlineData(InvoiceStatus.Pending)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task Only_a_confirmed_mother_can_be_closed(InvoiceStatus status)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(status);

        await AssertRefusedAsync(seed, () => CloseAsync(seed, mother.Key), mother.Key,
            "Só NF mãe confirmada pode ter as remessas encerradas.");
    }

    [Fact]
    public async Task A_closed_mother_is_not_closed_again_and_an_open_one_is_not_reopened()
    {
        var seed = await Seed.CreateAsync();
        var closed = await ClosedMotherAsync(seed);
        var open = await seed.AddMotherAsync();

        await AssertRefusedAsync(seed, () => CloseAsync(seed, closed.Key), closed.Key, "As remessas desta NF mãe já estão encerradas.");
        await AssertRefusedAsync(seed, () => ReopenAsync(seed, open.Key), open.Key, "As remessas desta NF mãe não estão encerradas.");
    }

    /// <summary>A mãe encerrada que voltou a Pendente (cancelada no SAP) só muda de papel depois de reaberta: a ação tem de aceitar.</summary>
    [Fact]
    public async Task A_closed_mother_back_to_pending_can_be_reopened()
    {
        var seed = await Seed.CreateAsync();
        var mother = await ClosedMotherAsync(seed, InvoiceStatus.Pending);

        await ReopenAsync(seed, mother.Key);

        Assert.Equal((null, null, null), await ClosingAsync(seed, mother.Key));
    }

    [Fact]
    public async Task Busy_lock_refuses_both()
    {
        var seed = await Seed.CreateAsync();
        var open = await seed.AddMotherAsync();
        var closed = await ClosedMotherAsync(seed);
        seed.Locks.EmissionBusy = true;

        await AssertRefusedAsync(seed, () => CloseAsync(seed, open.Key), open.Key, FiscalCoverageManualGuard.BusyMessage);
        await AssertRefusedAsync(seed, () => ReopenAsync(seed, closed.Key), closed.Key, FiscalCoverageManualGuard.BusyMessage);
    }

    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public async Task Without_the_feature_both_are_refused(string erp)
    {
        var seed = await Seed.CreateAsync();
        var open = await seed.AddMotherAsync();
        var closed = await ClosedMotherAsync(seed);
        if (erp == "SAPB1")
            await seed.TurnOffAsync();
        seed.Erp = erp;

        await AssertRefusedAsync(seed, () => CloseAsync(seed, open.Key), open.Key, FiscalCoverageManualGuard.DisabledMessage);
        await AssertRefusedAsync(seed, () => ReopenAsync(seed, closed.Key), closed.Key, FiscalCoverageManualGuard.DisabledMessage);
        Assert.Equal(0, seed.Locks.LockAttempts);
    }

    [Fact]
    public async Task Unknown_document_is_not_found()
    {
        var seed = await Seed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => CloseAsync(seed, Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => ReopenAsync(seed, Guid.NewGuid()));
    }
}
