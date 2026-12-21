using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Web.Actions.FiscalCoverage;
using System.Security.Claims;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.4: estornar vínculo (motivo obrigatório, devolve o saldo da NF, a sincronização não recria) e vincular
/// saldo à mão (entrega do mesmo cliente e produto, a partir do início, documento vivo; situação da NF; teto da linha
/// lido depois da trava). Cenário da <see cref="FiscalCoverageSeed"/>: CV000045 a R$ 2,00/kg.
/// </summary>
public class FiscalCoverageManualLinkTests
{
    private const string User = "maria";

    private static IConfiguration Erp(string erp = "SAPB1") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp }).Build();

    private static FiscalCoverageReverseLinkService Reverse(UnitOfWork db, string erp = "SAPB1",
        NfeNumberReservationService? reservation = null) =>
        new(db.Context, Erp(erp), reservation ?? new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageCreateLinkService Create(UnitOfWork db, string erp = "SAPB1",
        NfeNumberReservationService? reservation = null) =>
        new(db.Context, Erp(erp), reservation ?? new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageSummaryService Summary(UnitOfWork db, IUserPermissions? permissions = null) =>
        new(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), permissions ?? new FakeUserPermissions());

    private static async Task SettingsAsync(FiscalCoverageSeed seed, Action<SapIntegrationSettings> change)
    {
        var db = seed.NewDb();
        change(await db.Context.SapIntegrationSettings.SingleAsync());
        await db.SaveChangesAsync();
    }

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    /// <summary>NF de 40.000 kg no CV000045 com o vínculo do sistema estornado à mão: a linha inteira fica livre.</summary>
    private static async Task<SalesInvoice> FreeNoteAsync(FiscalCoverageSeed seed, NfeStatus nfeStatus = NfeStatus.None)
    {
        var note = await seed.InvoiceAsync(40_000m, seed.Contract45, nfeStatus);
        var link = (await seed.LinksAsync()).Single(l => l.SalesInvoiceItemKey == ItemOf(note));
        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, "Vínculo refeito à mão", User);
        return note;
    }

    /// <summary>Entrega "Sem NF" do mesmo cliente, no CV000045: não tem vínculo próprio.</summary>
    private static Task<SalesInvoice> DeliveryAsync(FiscalCoverageSeed seed, decimal kg = 30_000m,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null) =>
        seed.InvoiceAsync(kg, seed.Contract45, configure: (invoice, item) =>
        {
            invoice.WithoutTaxDocument = true;
            configure?.Invoke(invoice, item);
        });

    // ---------------------------------------------------------------- estornar

    [Fact]
    public async Task Reversing_returns_the_balance_and_keeps_the_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var link = (await seed.LinksAsync()).Single();

        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, "  Entrega errada  ", User);

        var reversed = (await seed.LinksAsync()).Single();
        Assert.Equal(FiscalCoverageStatus.Reversed, reversed.Status);
        Assert.True(reversed.ReversedManually);
        Assert.Equal("Entrega errada", reversed.ReversalReason);
        Assert.Equal(User, reversed.ReversedBy);
        Assert.NotNull(reversed.ReversedAt);

        var db = seed.NewDb();
        Assert.Equal(NfeStatus.Authorized, (await db.Context.SalesInvoices.SingleAsync(i => i.Key == note.Key)).NfeStatus);

        var line = Assert.Single((await Summary(seed.NewDb()).ForInvoiceAsync(note.Key)).LineBalances);
        Assert.Equal((ItemOf(note), 40_000m, 80_000m, 0m, 0m),
            (line.SalesInvoiceItemKey, line.LineQuantity, line.LineAmount, line.LinkedQuantity, line.LinkedAmount));

        // A sincronização não recria o vínculo estornado à mão enquanto a NF vive.
        var touch = seed.NewDb();
        (await touch.Context.SalesInvoices.SingleAsync(i => i.Key == note.Key)).FiscalKeyVerifiedAt = DateTime.Now;
        await touch.SaveChangesAsync();
        Assert.Single(await seed.LinksAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Reversing_requires_a_reason(string? reason)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var link = (await seed.LinksAsync()).Single();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Reverse(seed.NewDb()).ExecuteAsync(link.Key, reason, User));

        Assert.Equal("Informe o motivo do estorno do vínculo.", e.Message);
        Assert.Equal(FiscalCoverageStatus.Active, (await seed.LinksAsync()).Single().Status);
    }

    [Fact]
    public async Task Reversing_twice_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var link = (await seed.LinksAsync()).Single();
        // A tela foi aberta antes do primeiro estorno: o segundo lê a situação do banco, não a rastreada.
        var stale = seed.NewDb();
        await stale.Context.FiscalCoverageLinks.SingleAsync(l => l.Key == link.Key);
        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, "primeiro", User);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Reverse(stale).ExecuteAsync(link.Key, "segundo", User));

        Assert.Equal("Este vínculo já foi estornado.", e.Message);
        Assert.Equal("primeiro", (await seed.LinksAsync()).Single().ReversalReason);
    }

    [Fact]
    public async Task Reversing_an_unknown_link_is_not_found()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Reverse(seed.NewDb()).ExecuteAsync(Guid.NewGuid(), "motivo", User));
    }

    // ---------------------------------------------------------------- vincular

    [Theory]
    [InlineData(NfeStatus.None, FiscalCoverageStatus.Pending)]
    [InlineData(NfeStatus.Authorized, FiscalCoverageStatus.Active)]
    public async Task Linking_creates_with_the_status_of_the_note(NfeStatus nfeStatus, FiscalCoverageStatus expected)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed, nfeStatus);
        var delivery = await DeliveryAsync(seed);

        var key = await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key,
            30_000.0004m, 60_000.004m, User);

        var link = (await seed.LinksAsync()).Single(l => l.Key == key);
        Assert.Equal(expected, link.Status);
        Assert.Equal(FiscalCoverageOrigin.Manual, link.Origin);
        Assert.Equal(FiscalCoverageKind.Invoice, link.Kind);
        Assert.Equal((ItemOf(note), ItemOf(delivery), seed.Contract45.Key, (Guid?)seed.Load.Key),
            (link.SalesInvoiceItemKey, link.DeliveryItemKey, link.SalesContractKey, link.ShipmentLoadKey));
        Assert.Equal((30_000.000m, 60_000.00m), (link.Quantity, link.Amount));
        Assert.Equal(User, link.CreatedBy);
        Assert.False(link.ReversedManually);

        var line = Assert.Single((await Summary(seed.NewDb()).ForInvoiceAsync(note.Key)).LineBalances);
        Assert.Equal((30_000m, 60_000m), (line.LinkedQuantity, line.LinkedAmount));
    }

    [Fact]
    public async Task Linking_above_the_balance_is_refused_in_kg_and_in_value()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed, NfeStatus.Authorized);
        var delivery = await DeliveryAsync(seed, 50_000m);
        await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 30_000m, 60_000m, User);

        var kg = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 10_001m, 1m, User));
        var value = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1m, 20_000.01m, User));

        Assert.Equal("O vínculo passa do saldo da NF. Disponível: 10.000,000 kg e R$ 20.000,00.", kg.Message);
        Assert.Equal(kg.Message, value.Message);
        // Dentro da tolerância de 0,001 kg e com o valor exato, passa.
        await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 10_000.001m, 20_000m, User);
        Assert.Equal(2, (await seed.LinksAsync()).Count(l => l.Origin == FiscalCoverageOrigin.Manual));
    }

    [Fact]
    public async Task Linking_another_item_is_refused_when_the_rule_is_on()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed, configure: (_, item) => item.ItemCode = "100002");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal("A NF é do produto 100001 e a entrega é do 100002.", e.Message);
    }

    [Fact]
    public async Task Linking_another_item_is_accepted_when_the_rule_is_off()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await SettingsAsync(seed, s => s.CoverageRequireSameItem = false);
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed, configure: (_, item) => item.ItemCode = "100002");

        var key = await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User);

        Assert.Contains(await seed.LinksAsync(), l => l.Key == key);
    }

    [Fact]
    public async Task Linking_to_another_customer_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed, configure: (invoice, _) => invoice.CardCode = "C0002");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal("A NF é do cliente C0001 e a entrega é do C0002.", e.Message);
    }

    [Fact]
    public async Task Linking_to_a_contract_without_allocation_in_the_delivery_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract46.Key, 1_000m, 2_000m, User));

        Assert.Equal($"A entrega do documento {delivery.InvoiceNumber} não tem volume no contrato CV000046.", e.Message);
    }

    [Fact]
    public async Task Linking_a_cancelled_note_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        // A tela foi aberta (documento rastreado no contexto da requisição) e a NF foi cancelada depois.
        var screen = seed.NewDb();
        await screen.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == note.Key);
        await seed.CancelAsync(note.Key, User);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(screen).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal($"A NF {note.InvoiceNumber} está cancelada ou com a confirmação estornada e não pode cobrir entregas.", e.Message);
        Assert.DoesNotContain(await seed.LinksAsync(), l => l.Origin == FiscalCoverageOrigin.Manual);
    }

    [Fact]
    public async Task Linking_a_cancelled_delivery_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        await seed.CancelAsync(delivery.Key, User);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal($"O documento {delivery.InvoiceNumber} da entrega não está confirmado.", e.Message);
    }

    [Fact]
    public async Task Linking_documents_before_the_start_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var older = await DeliveryAsync(seed, configure: (invoice, _) => invoice.InvoiceDate = new DateTime(2026, 11, 30));

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(older), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal($"O documento {older.InvoiceNumber} da entrega é anterior ao início da cobertura fiscal (01/12/2026).", e.Message);
    }

    [Fact]
    public async Task Linking_a_note_without_tax_document_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var withoutNote = await DeliveryAsync(seed);
        var delivery = await DeliveryAsync(seed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(withoutNote), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal($"O documento {withoutNote.InvoiceNumber} não tem NF e não pode cobrir entregas.", e.Message);
    }

    [Fact]
    public async Task Linking_a_return_line_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var refusal = await seed.ReturnAsync(origin, 5_000m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(refusal), ItemOf(origin), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal("Linha de devolução não se vincula à mão: o vínculo dela segue a entrega de origem.", e.Message);
    }

    [Fact]
    public async Task Linking_a_standalone_note_is_accepted_but_it_is_not_a_delivery()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // Nota avulsa com efeito no contrato (natureza de operação): sem vínculo automático.
        var standalone = seed.NewInvoice(SalesInvoiceType.Normal, 10_000m, NfeStatus.Authorized);
        var line = FiscalCoverageSeed.NewLine(10_000m, seed.Contract45.Price, seed.Contract45);
        standalone.AddItem(line);
        seed.Db.Context.SalesInvoices.Add(standalone);
        seed.Db.Context.SalesContractsAllocations.Add(FiscalCoverageSeed.NewAllocation(line, seed.Contract45, line.Quantity,
            SalesContractAllocationOrigin.FiscalAdjustment));
        await seed.Db.SaveChangesAsync();
        var delivery = await DeliveryAsync(seed);
        var note = await FreeNoteAsync(seed);

        var key = await Create(seed.NewDb()).ExecuteAsync(ItemOf(standalone), ItemOf(delivery), seed.Contract45.Key, 10_000m, 20_000m, User);
        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(standalone), seed.Contract45.Key, 1_000m, 2_000m, User));

        Assert.Equal(FiscalCoverageStatus.Active, (await seed.LinksAsync()).Single(l => l.Key == key).Status);
        Assert.Equal($"A linha do documento {standalone.InvoiceNumber} é de nota avulsa de ajuste e não é entrega.", e.Message);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    [InlineData(-1, 10)]
    public async Task Linking_zero_or_negative_is_refused(int quantity, int amount)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, quantity, amount, User));

        Assert.Equal("Informe kg e valor maiores que zero.", e.Message);
    }

    [Fact]
    public async Task Both_actions_refuse_with_coverage_off_or_in_standalone()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        var link = (await seed.LinksAsync()).Single();

        var standalone = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb(), "STANDALONE").ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));
        await SettingsAsync(seed, s => s.FiscalCoverageEnabled = false);
        var off = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb()).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));
        var reverse = await Assert.ThrowsAsync<DefaultException>(() => Reverse(seed.NewDb()).ExecuteAsync(link.Key, "motivo", User));

        Assert.All(new[] { standalone, off, reverse }, x => Assert.Equal("A cobertura fiscal não está ligada.", x.Message));
    }

    [Fact]
    public async Task Linking_takes_the_lock_of_both_documents_and_refuses_while_busy()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };

        await Create(seed.NewDb(), reservation: reservation).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key,
            1_000m, 2_000m, User);
        Assert.Equal((2, 0), (reservation.LockAttempts, reservation.LocksHeld));

        reservation.EmissionBusy = true;
        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb(), reservation: reservation).ExecuteAsync(
            ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 1_000m, 2_000m, User));
        Assert.Equal("Outra operação está em andamento neste documento. Tente novamente em instantes.", e.Message);
    }

    // ---------------------------------------------------------------- entrega que deixa de estar confirmada

    /// <summary>NF livre vinculada à mão a 30.000 kg de uma entrega com NF própria pendente (que tem o vínculo do sistema).</summary>
    private static async Task<(SalesInvoice Note, SalesInvoice Delivery, Guid Manual)> LinkedDeliveryAsync(FiscalCoverageSeed seed)
    {
        var note = await FreeNoteAsync(seed, NfeStatus.Authorized);
        var delivery = await seed.InvoiceAsync(50_000m, seed.Contract45);
        var manual = await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(delivery), seed.Contract45.Key, 30_000m, 60_000m, User);
        return (note, delivery, manual);
    }

    private static async Task<(FiscalCoverageLink Manual, FiscalCoverageLink Own)> AfterAsync(FiscalCoverageSeed seed,
        SalesInvoice delivery, Guid manual)
    {
        var links = await seed.LinksAsync();
        return (links.Single(l => l.Key == manual),
            links.Single(l => l.SalesInvoiceItemKey == ItemOf(delivery) && l.Origin == FiscalCoverageOrigin.System));
    }

    private static async Task ChangeDeliveryAsync(FiscalCoverageSeed seed, SalesInvoice delivery, Action<SalesInvoice> change)
    {
        var db = seed.NewDb();
        change(await db.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Cancelling_the_delivery_reverses_the_links_of_other_notes()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (note, delivery, manual) = await LinkedDeliveryAsync(seed);

        await seed.CancelAsync(delivery.Key, User);

        var (link, own) = await AfterAsync(seed, delivery, manual);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason, false, User),
            (link.Status, link.ReversalReason, link.ReversedManually, link.ReversedBy));
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.CancelledReason), (own.Status, own.ReversalReason));
        var line = Assert.Single((await Summary(seed.NewDb()).ForInvoiceAsync(note.Key)).LineBalances);
        Assert.Equal((0m, 0m), (line.LinkedQuantity, line.LinkedAmount));
    }

    [Fact]
    public async Task Reversing_the_delivery_confirmation_reverses_the_links_of_other_notes()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (_, delivery, manual) = await LinkedDeliveryAsync(seed);

        await seed.ReverseConfirmationAsync(delivery.Key, User);

        var (link, own) = await AfterAsync(seed, delivery, manual);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason, false),
            (link.Status, link.ReversalReason, link.ReversedManually));
        Assert.Equal(FiscalCoverageRules.ConfirmationReversedReason, own.ReversalReason);
    }

    [Fact]
    public async Task Delivery_note_cancelled_in_SAP_keeps_the_link_of_the_other_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (_, delivery, manual) = await LinkedDeliveryAsync(seed);

        await ChangeDeliveryAsync(seed, delivery, i => i.SapNoteCancelledAt = DateTime.Now);

        var (link, own) = await AfterAsync(seed, delivery, manual);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.CancelledReason), (own.Status, own.ReversalReason));
    }

    [Fact]
    public async Task Delivery_switched_to_without_tax_document_or_returned_keeps_the_link_of_the_other_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (_, delivery, manual) = await LinkedDeliveryAsync(seed);

        await ChangeDeliveryAsync(seed, delivery, i => i.InvoiceStatus = InvoiceStatus.Returned);
        await ChangeDeliveryAsync(seed, delivery, i => i.WithoutTaxDocument = true);

        var (link, own) = await AfterAsync(seed, delivery, manual);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
        Assert.Equal(FiscalCoverageRules.WithoutTaxDocumentReason, own.ReversalReason);
    }

    [Fact]
    public async Task Sweep_reverses_the_links_of_a_delivery_cancelled_out_of_the_sync()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (_, delivery, manual) = await LinkedDeliveryAsync(seed);
        // Cancelamento que não passou pela sincronização (concorrência com o vínculo, escrita direta).
        var raw = TestDb.CreateUnitOfWork(seed.DatabaseName);
        (await raw.Context.SalesInvoices.SingleAsync(i => i.Key == delivery.Key)).InvoiceStatus = InvoiceStatus.Cancelled;
        await raw.Context.SaveChangesAsync();
        Assert.Equal(FiscalCoverageStatus.Active, (await seed.LinksAsync()).Single(l => l.Key == manual).Status);

        var reversed = await new FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None);

        var (link, own) = await AfterAsync(seed, delivery, manual);
        Assert.Equal(2, reversed);
        Assert.Equal((FiscalCoverageStatus.Reversed, FiscalCoverageRules.DeliveryCancelledReason), (link.Status, link.ReversalReason));
        Assert.Equal(FiscalCoverageRules.CancelledReason, own.ReversalReason);
        Assert.Equal(0, await new FiscalCoverageSweepService(seed.NewDb().Context).ExecuteAsync(CancellationToken.None));
    }

    // ---------------------------------------------------------------- travas (rodada de revisão 1)

    /// <summary>Trava que registra as chaves na ordem em que foram pedidas; ocupada, recusa como a real.</summary>
    private sealed class RecordingReservation() : NfeNumberReservationService(null!, null!)
    {
        public List<Guid> Acquired { get; } = [];
        public bool Busy { get; set; }
        public int Held { get; private set; }

        public override Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            if (Busy)
                throw new DefaultException("A emissão deste documento já está em andamento. Aguarde e consulte a situação.");
            Acquired.Add(invoiceKey);
            Held++;
            return Task.FromResult<IAsyncDisposable>(new Release(this));
        }

        private sealed class Release(RecordingReservation owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                owner.Held--;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static SalesContractsReallocationCreateService Reallocate(UnitOfWork db, NfeNumberReservationService reservation,
        string erp = "SAPB1") =>
        new(db, new SalesShipmentReleaseMovementGuardService(db.Context),
            coverageLock: new FiscalCoverageDocumentLockService(db.Context, Erp(erp), reservation));

    private static SalesContractsReallocationDeleteService Unallocate(UnitOfWork db, NfeNumberReservationService reservation,
        string erp = "SAPB1") =>
        new(db, NullLogger<SalesContractsReallocationDeleteService>.Instance,
            coverageLock: new FiscalCoverageDocumentLockService(db.Context, Erp(erp), reservation));

    private static async Task<Guid> LastMoveAsync(FiscalCoverageSeed seed) =>
        (await seed.NewDb().Context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.ReallocationGroupKey != null)
            .OrderByDescending(a => a.ApprovedAt)
            .FirstAsync()).Key;

    [Fact]
    public async Task Reallocation_and_its_reversal_take_the_delivery_lock_with_coverage_on()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var reservation = new RecordingReservation();

        await Reallocate(seed.NewDb(), reservation).ExecuteWithTransactionAsync(ItemOf(delivery), seed.Contract45.Key,
            seed.Contract46.Key, null, 10_000m, User);
        await Unallocate(seed.NewDb(), reservation).ExecuteWithTransactionAsync(await LastMoveAsync(seed), User);

        Assert.Equal([delivery.Key, delivery.Key], reservation.Acquired);
        Assert.Equal(0, reservation.Held);
    }

    [Theory]
    [InlineData("SAPB1", false)]
    [InlineData("STANDALONE", true)]
    public async Task Reallocation_takes_no_lock_with_coverage_off_or_in_standalone(string erp, bool enabled)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: enabled);
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var reservation = new RecordingReservation { Busy = true };

        await Reallocate(seed.NewDb(), reservation, erp).ExecuteWithTransactionAsync(ItemOf(delivery), seed.Contract45.Key,
            seed.Contract46.Key, null, 10_000m, User);
        await Unallocate(seed.NewDb(), reservation, erp).ExecuteWithTransactionAsync(await LastMoveAsync(seed), User);

        Assert.Empty(reservation.Acquired);
    }

    [Fact]
    public async Task Busy_delivery_refuses_the_reallocation_and_changes_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await Reallocate(seed.NewDb(), new RecordingReservation()).ExecuteWithTransactionAsync(ItemOf(delivery),
            seed.Contract45.Key, seed.Contract46.Key, null, 10_000m, User);
        var move = await LastMoveAsync(seed);
        async Task<(int Allocations, int Links)> CountAsync()
        {
            var db = seed.NewDb();
            return (await db.Context.SalesContractsAllocations.CountAsync(), await db.Context.FiscalCoverageLinks.CountAsync());
        }
        var before = await CountAsync();
        var busy = new RecordingReservation { Busy = true };

        var create = await Assert.ThrowsAsync<DefaultException>(() => Reallocate(seed.NewDb(), busy)
            .ExecuteWithTransactionAsync(ItemOf(delivery), seed.Contract45.Key, seed.Contract46.Key, null, 5_000m, User));
        var delete = await Assert.ThrowsAsync<DefaultException>(() => Unallocate(seed.NewDb(), busy)
            .ExecuteWithTransactionAsync(move, User));

        Assert.All(new[] { create, delete }, e =>
            Assert.Equal("Outra operação está em andamento neste documento. Tente novamente em instantes.", e.Message));
        Assert.Equal(before, await CountAsync());
    }

    [Fact]
    public async Task Reversing_locks_the_note_and_the_delivery_in_key_order()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        var linking = new RecordingReservation();
        var key = await Create(seed.NewDb(), reservation: linking).ExecuteAsync(ItemOf(note), ItemOf(delivery),
            seed.Contract45.Key, 1_000m, 2_000m, User);
        var reversing = new RecordingReservation();

        await Reverse(seed.NewDb(), reservation: reversing).ExecuteAsync(key, "motivo", User);

        var expected = new[] { note.Key, delivery.Key }.Order().ToList();
        Assert.Equal(expected, linking.Acquired);
        Assert.Equal(expected, reversing.Acquired);
        Assert.Equal((0, 0), (linking.Held, reversing.Held));
    }

    [Fact]
    public async Task Reversing_a_return_link_by_hand_is_allowed()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var refusal = await seed.ReturnAsync(origin, 5_000m);
        var link = (await seed.LinksAsync()).Single(l => l.Kind == FiscalCoverageKind.Return);

        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, "Devolução vinculada errado", User);

        var reversed = (await seed.LinksAsync()).Single(l => l.Key == link.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, true, "Devolução vinculada errado"),
            (reversed.Status, reversed.ReversedManually, reversed.ReversalReason));
        var line = Assert.Single((await Summary(seed.NewDb()).ForInvoiceAsync(refusal.Key)).LineBalances);
        Assert.Equal((-5_000m, -10_000m, 0m, 0m), (line.LineQuantity, line.LineAmount, line.LinkedQuantity, line.LinkedAmount));
    }

    [Fact]
    public async Task Reversing_with_a_reason_over_500_characters_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var link = (await seed.LinksAsync()).Single();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Reverse(seed.NewDb()).ExecuteAsync(link.Key, new string('x', 501), User));

        Assert.Equal("O motivo do estorno deve ter até 500 caracteres.", e.Message);
        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, new string('x', 500), User);
    }

    /// <summary>
    /// Conferência real de 21/12/2026 (correção 3): NF antecipada de 40.000 kg numa carga que expediu 38.000 (ticket 37.920),
    /// vínculo estornado à mão. Refazer o vínculo na MESMA entrega é recompor o estornado: o teto é o saldo da linha da NF,
    /// não o que falta de NF na entrega. A tela sabe disso pelo <c>RestoresReversedLink</c> da entrega oferecida.
    /// </summary>
    [Fact]
    public async Task Delivery_of_a_link_reversed_by_hand_is_offered_as_a_restore_and_takes_the_whole_line_balance()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed, NfeStatus.Authorized);
        var other = await DeliveryAsync(seed);

        var offered = await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(note));

        Assert.True(Assert.Single(offered, d => d.DeliveryItemKey == ItemOf(note)).RestoresReversedLink);
        Assert.False(Assert.Single(offered, d => d.DeliveryItemKey == ItemOf(other)).RestoresReversedLink);

        // O servidor limita só pelo saldo da linha da NF: os 40.000 kg inteiros voltam a ser vinculados.
        await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), ItemOf(note), seed.Contract45.Key, 40_000m, 80_000m, User);
        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((40_000m, 80_000m, FiscalCoverageOrigin.Manual), (live.Quantity, live.Amount, live.Origin));
    }

    /// <summary>
    /// Rodada 2 (I2): a linha de 40.000 kg cobre 20.000 no CV000045 e 20.000 no CV000046. Estornado à mão o do 45 e
    /// recomposto, a marca do 45 apaga (nada mais a recompor); estornar depois o do 46 não a religa.
    /// </summary>
    [Fact]
    public async Task Restorable_quantity_drops_to_zero_once_restored_and_is_per_delivery_and_contract()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = seed.NewInvoice(SalesInvoiceType.Normal, 40_000m, NfeStatus.Authorized);
        note.ShipmentLoadKey = seed.Load.Key;
        var line = FiscalCoverageSeed.NewLine(40_000m, 2.00m, seed.Contract45);
        note.AddItem(line);
        seed.Db.Context.SalesInvoices.Add(note);
        seed.Db.Context.SalesContractsAllocations.AddRange(
            FiscalCoverageSeed.NewAllocation(line, seed.Contract45, 20_000m, SalesContractAllocationOrigin.Billing),
            FiscalCoverageSeed.NewAllocation(line, seed.Contract46, 20_000m, SalesContractAllocationOrigin.Billing));
        await seed.Db.SaveChangesAsync();
        var item = line.Key!.Value;
        var links = await seed.LinksAsync();
        var of45 = links.Single(l => l.SalesContractKey == seed.Contract45.Key);
        var of46 = links.Single(l => l.SalesContractKey == seed.Contract46.Key);

        async Task<SiagroB1.Domain.Dtos.FiscalCoverageDeliveryDto> OfferedAsync(SalesContract contract) =>
            Assert.Single(await Summary(seed.NewDb()).LinkableDeliveriesAsync(item),
                d => d.DeliveryItemKey == item && d.SalesContractKey == contract.Key);

        await Reverse(seed.NewDb()).ExecuteAsync(of45.Key, "Refazer", User);
        var before = await OfferedAsync(seed.Contract45);
        Assert.Equal((true, 20_000m, 40_000m), (before.RestoresReversedLink, before.RestorableQuantity, before.RestorableAmount));
        Assert.Equal((false, 0m), ((await OfferedAsync(seed.Contract46)).RestoresReversedLink, (await OfferedAsync(seed.Contract46)).RestorableQuantity));

        await Create(seed.NewDb()).ExecuteAsync(item, item, seed.Contract45.Key, 20_000m, 40_000m, User);
        var restored = await OfferedAsync(seed.Contract45);
        Assert.Equal((false, 0m, 0m), (restored.RestoresReversedLink, restored.RestorableQuantity, restored.RestorableAmount));

        await Reverse(seed.NewDb()).ExecuteAsync(of46.Key, "Refazer", User);
        Assert.Equal((false, 0m), ((await OfferedAsync(seed.Contract45)).RestoresReversedLink, (await OfferedAsync(seed.Contract45)).RestorableQuantity));
        Assert.Equal((true, 20_000m), ((await OfferedAsync(seed.Contract46)).RestoresReversedLink, (await OfferedAsync(seed.Contract46)).RestorableQuantity));

        // O manual da recomposição, estornado à mão, volta a deixar os 20.000 a recompor (não 40.000).
        var manual = (await seed.LinksAsync()).Single(l => l.Origin == FiscalCoverageOrigin.Manual);
        await Reverse(seed.NewDb()).ExecuteAsync(manual.Key, "De novo", User);
        Assert.Equal(20_000m, (await OfferedAsync(seed.Contract45)).RestorableQuantity);
    }

    /// <summary>Rodada 2 (I2): dois vínculos do sistema estornados à mão no mesmo par linha × entrega × contrato somam.</summary>
    [Fact]
    public async Task Two_reversed_system_links_of_the_same_pair_add_up()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var item = ItemOf(note);
        var first = Assert.Single(await seed.LinksAsync());
        var db = seed.NewDb();
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = item, SalesContractKey = seed.Contract45.Key, DeliveryItemKey = item,
            ShipmentLoadKey = first.ShipmentLoadKey, Quantity = 5_000m, Amount = 10_000m, Kind = FiscalCoverageKind.Invoice,
            Origin = FiscalCoverageOrigin.System, Status = FiscalCoverageStatus.Reversed, ReversedManually = true,
            ReversedAt = DateTime.Now.AddDays(-1), ReversedBy = User, ReversalReason = "Antigo", CreatedAt = DateTime.Now.AddDays(-2),
            CreatedBy = User,
        });
        await db.SaveChangesAsync();
        await Reverse(seed.NewDb()).ExecuteAsync(first.Key, "Refazer", User);

        var offered = Assert.Single(await Summary(seed.NewDb()).LinkableDeliveriesAsync(item), d => d.DeliveryItemKey == item);
        Assert.Equal((true, 45_000m, 90_000m), (offered.RestoresReversedLink, offered.RestorableQuantity, offered.RestorableAmount));
    }

    // --- Rodada 3 (conferência real de 21/12/2026, P2): R$ na proporção do saldo da linha ---

    /// <summary>Linha livre de 30.000 kg / R$ 59.499,99 (preço 1,983333) e entrega "Sem NF" de 30.000 kg no CV000045.</summary>
    private static async Task<(Guid Note, Guid Delivery, Guid NoteInvoice)> ProportionScenarioAsync(FiscalCoverageSeed seed, decimal unitPrice = 1.983333m)
    {
        var note = await seed.InvoiceAsync(30_000m, seed.Contract45, configure: (_, item) => item.UnitPrice = unitPrice);
        var link = (await seed.LinksAsync()).Single(l => l.SalesInvoiceItemKey == ItemOf(note));
        await Reverse(seed.NewDb()).ExecuteAsync(link.Key, "Vínculo refeito à mão", User);
        var delivery = await DeliveryAsync(seed, 30_000m);
        return (ItemOf(note), ItemOf(delivery), note.Key);
    }

    [Fact]
    public async Task Partial_kg_with_the_whole_line_amount_is_refused_with_the_expected_value()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (note, delivery, _) = await ProportionScenarioAsync(seed);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Create(seed.NewDb())
            .ExecuteAsync(note, delivery, seed.Contract45.Key, 20_000m, 59_499.99m, User));

        Assert.Equal("O valor informado (R$ 59.499,99) não corresponde a 20.000 kg desta linha. Esperado: R$ 39.666,66.", e.Message);
        Assert.DoesNotContain(await seed.LinksAsync(), l => l.Origin == FiscalCoverageOrigin.Manual);
    }

    [Theory]
    [InlineData(39_666.66, true)]
    [InlineData(39_666.67, true)]
    [InlineData(39_666.65, true)]
    [InlineData(39_666.68, false)]
    [InlineData(39_666.64, false)]
    public async Task Proportional_amount_is_accepted_within_one_cent(double amount, bool accepted)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (note, delivery, _) = await ProportionScenarioAsync(seed);

        var create = () => Create(seed.NewDb()).ExecuteAsync(note, delivery, seed.Contract45.Key, 20_000m, (decimal)amount, User);

        if (accepted)
            await create();
        else
            Assert.StartsWith("O valor informado (R$ ", (await Assert.ThrowsAsync<DefaultException>(create)).Message);
    }

    [Fact]
    public async Task Whole_line_balance_takes_exactly_the_remaining_amount()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (note, delivery, _) = await ProportionScenarioAsync(seed);

        await Create(seed.NewDb()).ExecuteAsync(note, delivery, seed.Contract45.Key, 30_000m, 59_499.99m, User);

        var manual = Assert.Single(await seed.LinksAsync(), l => l.Origin == FiscalCoverageOrigin.Manual);
        Assert.Equal((30_000m, 59_499.99m), (manual.Quantity, manual.Amount));
    }

    /// <summary>
    /// 30.000 kg × 1,98333333 = R$ 59.500,00. Três vínculos de 10.000 kg: 19.833,33, depois 19.833,34 (proporção do saldo
    /// de 20.000 kg / 39.666,67) e o último leva o resto, 19.833,33. Fecham exatamente a linha.
    /// </summary>
    [Fact]
    public async Task Consecutive_partials_close_exactly_the_line_and_the_last_takes_the_remaining_cent()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var (note, delivery, noteInvoice) = await ProportionScenarioAsync(seed, 1.98333333m);

        await Create(seed.NewDb()).ExecuteAsync(note, delivery, seed.Contract45.Key, 10_000m, 19_833.33m, User);
        await Create(seed.NewDb()).ExecuteAsync(note, delivery, seed.Contract45.Key, 10_000m, 19_833.34m, User);
        await Create(seed.NewDb()).ExecuteAsync(note, delivery, seed.Contract45.Key, 10_000m, 19_833.33m, User);

        var manual = (await seed.LinksAsync()).Where(l => l.Origin == FiscalCoverageOrigin.Manual).ToList();
        Assert.Equal((30_000m, 59_500.00m), (manual.Sum(l => l.Quantity), manual.Sum(l => l.Amount)));
        var line = Assert.Single((await Summary(seed.NewDb()).ForInvoiceAsync(noteInvoice)).LineBalances);
        Assert.Equal((0m, 0m), (line.LineQuantity - line.LinkedQuantity, line.LineAmount - line.LinkedAmount));
    }

    [Fact]
    public async Task Every_offered_delivery_is_accepted_by_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        await DeliveryAsync(seed);
        await DeliveryAsync(seed, configure: (invoice, _) => invoice.InvoiceStatus = InvoiceStatus.Returned);
        await seed.InvoiceAsync(10_000m, seed.Contract45);
        await DeliveryAsync(seed, configure: (invoice, _) => invoice.InvoiceDate = FiscalCoverageSeed.StartDate);
        await DeliveryAsync(seed, configure: (invoice, _) => invoice.InvoiceDate = FiscalCoverageSeed.StartDate.AddSeconds(-1));

        var offered = await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(note));

        Assert.Equal(5, offered.Count);
        foreach (var delivery in offered)
            await Create(seed.NewDb()).ExecuteAsync(ItemOf(note), delivery.DeliveryItemKey, delivery.SalesContractKey, 1m, 2m, User);
    }

    [Fact]
    public async Task Ineligible_covering_line_offers_no_delivery()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var refusal = await seed.ReturnAsync(origin, 5_000m);
        var withoutNote = await DeliveryAsync(seed);
        var cancelled = await FreeNoteAsync(seed);
        await seed.CancelAsync(cancelled.Key, User);

        foreach (var line in new[] { refusal, withoutNote, cancelled })
            Assert.Empty(await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(line)));
        Assert.NotEmpty(await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(origin)));
    }

    [Theory]
    [InlineData("abc", 1d)]
    [InlineData(1d, "abc")]
    [InlineData(double.NaN, 1d)]
    [InlineData(1d, double.PositiveInfinity)]
    public async Task Non_numeric_quantity_or_amount_is_a_bad_request(object quantity, object amount)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        var db = seed.NewDb();
        var controller = WithUser(new FiscalCoverageCreateLinkController(Create(db),
            Summary(db, new FakeUserPermissions(PermissionCodes.FiscalCoverageManage))));

        var result = await controller.PostAsync(new ODataActionParameters
        {
            ["SalesInvoiceItemKey"] = ItemOf(note), ["DeliveryItemKey"] = ItemOf(delivery),
            ["SalesContractKey"] = seed.Contract45.Key, ["Quantity"] = quantity, ["Amount"] = amount,
        });

        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
    }

    // ---------------------------------------------------------------- entregas oferecidas

    [Fact]
    public async Task Linkable_deliveries_are_alive_of_the_same_customer_and_item_from_the_start()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var good = await DeliveryAsync(seed);
        await DeliveryAsync(seed, configure: (invoice, _) => invoice.CardCode = "C0002");
        await DeliveryAsync(seed, configure: (_, item) => item.ItemCode = "100002");
        await DeliveryAsync(seed, configure: (invoice, _) => invoice.InvoiceDate = new DateTime(2026, 11, 30));
        var cancelled = await DeliveryAsync(seed);
        await seed.CancelAsync(cancelled.Key, User);

        var offered = await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(note));

        Assert.Equal(new[] { ItemOf(note), ItemOf(good) }.Order(), offered.Select(d => d.DeliveryItemKey).Order());
        var row = offered.Single(d => d.DeliveryItemKey == ItemOf(good));
        Assert.Equal((good.Key, seed.Contract45.Key, (Guid?)seed.Load.Key, "CV000045", "CG000001"),
            (row.SalesInvoiceKey, row.SalesContractKey, row.ShipmentLoadKey, row.ContractCode, row.LoadCode));

        await SettingsAsync(seed, s => s.CoverageRequireSameItem = false);
        Assert.Equal(3, (await Summary(seed.NewDb()).LinkableDeliveriesAsync(ItemOf(note))).Count);
    }

    [Fact]
    public async Task Line_balances_are_only_in_the_document_scope()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, (_, item) => item.ItemName = "SOJA");

        var invoice = await Summary(seed.NewDb()).ForInvoiceAsync(note.Key);
        var load = await Summary(seed.NewDb()).ForLoadAsync(seed.Load.Key);

        var line = Assert.Single(invoice.LineBalances);
        Assert.Equal(("100001", "SOJA", 40_000m, 80_000m, 40_000m, 80_000m),
            (line.ItemCode, line.ItemName, line.LineQuantity, line.LineAmount, line.LinkedQuantity, line.LinkedAmount));
        Assert.Empty(load.LineBalances);
    }

    // ---------------------------------------------------------------- permissão

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, User)], "test")) },
        };
        return controller;
    }

    [Fact]
    public async Task Both_actions_require_FISCAL_COVERAGE_MANAGE()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await FreeNoteAsync(seed);
        var delivery = await DeliveryAsync(seed);
        var link = (await seed.LinksAsync()).Single();
        var createParameters = new ODataActionParameters
        {
            ["SalesInvoiceItemKey"] = ItemOf(note), ["DeliveryItemKey"] = ItemOf(delivery),
            ["SalesContractKey"] = seed.Contract45.Key, ["Quantity"] = 1_000d, ["Amount"] = 2_000d,
        };

        var db = seed.NewDb();
        var denied = new[]
        {
            await WithUser(new FiscalCoverageCreateLinkController(Create(db), Summary(db))).PostAsync(createParameters),
            await WithUser(new FiscalCoverageReverseLinkController(Reverse(db), Summary(db)))
                .PostAsync(new ODataActionParameters { ["Key"] = link.Key, ["Reason"] = "motivo" }),
        };

        Assert.All(denied, result =>
        {
            var objectResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(403, objectResult.StatusCode);
            Assert.Equal("Você não tem permissão para alterar a cobertura fiscal.", objectResult.Value);
        });
        Assert.DoesNotContain(await seed.LinksAsync(), l => l.Origin == FiscalCoverageOrigin.Manual);

        var allowed = seed.NewDb();
        var permissions = new FakeUserPermissions(PermissionCodes.FiscalCoverageManage);
        var created = await WithUser(new FiscalCoverageCreateLinkController(Create(allowed), Summary(allowed, permissions)))
            .PostAsync(createParameters);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeActionResult>(created).StatusCode);
        // Sem os parâmetros (Edm ausente), 400 e não exceção.
        var empty = await WithUser(new FiscalCoverageReverseLinkController(Reverse(allowed), Summary(allowed, permissions)))
            .PostAsync(null);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(empty).StatusCode);
    }
}
