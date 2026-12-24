using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.DocNumbers;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

public class PurchaseCoverageCreateLinkServiceTests
{
    private const int UsageCode = 1;

    /// <summary>Regra do produtor sem SAP: decide pelo valor dado.</summary>
    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private static PurchaseCoverageCreateLinkService Service(PurchaseCoverageSeed seed, FakeNfeNumberReservationService? reservation = null,
        string erp = "SAPB1", bool? producer = null) =>
        new(seed.Db.Context, TestConfiguration.Erp(erp), reservation ?? new FakeNfeNumberReservationService(),
            new PurchaseCoverageCarrierResolver(seed.Db, producer is { } stays ? new FakeRuralProducerRule(stays) : null),
            FinancialDocumentTestServices.FirmSync(seed.Db, null, erp));

    private static List<FinancialDocument> Firms(PurchaseCoverageSeed seed) =>
        seed.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation && d.Status != FinancialDocumentStatus.Canceled)
            .ToList();

    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> InvoiceAsync(
        PurchaseCoverageSeed seed, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: status);
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    [Fact]
    public async Task Link_with_transaction_on_confirmed_document_is_active_and_creates_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var key = await Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, transaction.Key, 10_000m, 20_000m), "ana");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal(key, link.Key);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
        Assert.Equal(FiscalCoverageSide.Purchase, link.Side);
        Assert.Equal(FiscalCoverageKind.Invoice, link.Kind);
        Assert.Equal(FiscalCoverageOrigin.Manual, link.Origin);
        Assert.Equal("ana", link.CreatedBy);
        Assert.Equal(transaction.Key, link.StorageTransactionKey);
        var firm = Assert.Single(Firms(seed));
        Assert.Equal(link.Key, firm.OriginKey);
        Assert.Equal(20_000m, firm.NetAmount);
    }

    [Fact]
    public async Task Link_on_pending_document_is_pending_without_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, InvoiceStatus.Pending);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, transaction.Key, 10_000m, 20_000m), "ana");

        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.ReadLinksAsync()).Status);
        Assert.Empty(Firms(seed));
    }

    [Fact]
    public async Task Contract_only_link_has_no_transaction_and_no_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);

        await Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Null(link.StorageTransactionKey);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
        Assert.Empty(Firms(seed));
    }

    [Fact]
    public async Task Busy_lock_refuses_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true })
            .ExecuteAsync(new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Lock_is_taken_once_on_the_invoice_key()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await InvoiceAsync(seed);
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana");

        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal([invoice.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Lock_comes_before_the_carrier_validation()
    {
        // NF de produtor com contra-nota seria recusada pelo resolvedor; com a trava ocupada, quem responde é a trava.
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, producerLine);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }, producer: true).ExecuteAsync(
                new PurchaseCoverageLinkRequest(producerLine.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
    }

    [Fact]
    public async Task Lock_is_released_after_a_refusal()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, producerLine);
        var reservation = new FakeNfeNumberReservationService();

        await Assert.ThrowsAsync<DefaultException>(() => Service(seed, reservation, producer: true).ExecuteAsync(
            new PurchaseCoverageLinkRequest(producerLine.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal(0, reservation.LocksHeld);
    }

    /// <summary>Numeração que recusa: o firme falha depois do Add, antes do SaveChanges.</summary>
    private sealed class RefusingSequence() : DocNumberSequenceService(null!)
    {
        public override Task<DocNumberAssignment> AssignAsync(DocNumberRequest request) =>
            throw new DefaultException("Numeração indisponível.");
    }

    [Fact]
    public async Task Firm_sync_refusal_leaves_nothing_written()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var transaction = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var service = new PurchaseCoverageCreateLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService(), new PurchaseCoverageCarrierResolver(seed.Db),
            new FinancialDocumentsFirmSyncService(seed.Db, new RefusingSequence(),
                new FinancialDocumentChangeLogService(seed.Db.Context),
                new SiagroB1.Application.Services.UsageService(seed.Db, NullLogger<SiagroB1.Application.Services.UsageService>.Instance), TestConfiguration.Erp("SAPB1"),
                new FinancialDocumentsNettingService(seed.Db)));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, transaction.Key, 10_000m, 20_000m), "ana"));

        Assert.Equal("Numeração indisponível.", ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
        Assert.Empty(Firms(seed));
    }

    [Theory]
    [InlineData("1.0005", "2.001", "1.000", "2.00")]
    [InlineData("1.000", "2.005", "1.000", "2.00")]
    [InlineData("1.0015", "2.003", "1.002", "2.00")]
    public async Task Kg_and_amount_are_rounded_to_even(string kg, string amount, string expectedKg, string expectedAmount)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);

        await Service(seed).ExecuteAsync(new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null,
            decimal.Parse(kg, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)), "ana");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal(decimal.Parse(expectedKg, System.Globalization.CultureInfo.InvariantCulture), link.Quantity);
        Assert.Equal(decimal.Parse(expectedAmount, System.Globalization.CultureInfo.InvariantCulture), link.Amount);
    }

    [Fact]
    public async Task Switch_off_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var settings = await seed.Db.Context.SapIntegrationSettings.SingleAsync();
        settings.PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal("A cobertura fiscal de compra não está ligada.", ex.Message);
    }

    [Fact]
    public async Task Standalone_refuses_as_switch_off()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, erp: "STANDALONE").ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal("A cobertura fiscal de compra não está ligada.", ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Producer_invoice_with_counter_note_refuses_naming_the_number()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, _) = await seed.AddCounterNoteAsync(producer, producerLine);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, producer: true).ExecuteAsync(
            new PurchaseCoverageLinkRequest(producerLine.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal($"A cobertura desta NF fica na contra-nota {note.InvoiceNumber}: vincule por ela.", ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Producer_invoice_without_counter_note_refuses_with_plan_message()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, producerLine) = await seed.AddProducerInvoiceAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, producer: true).ExecuteAsync(
            new PurchaseCoverageLinkRequest(producerLine.Key!.Value, seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal("Esta NF de produtor ainda não tem contra-nota: registre o plano de cobertura.", ex.Message);
    }

    [Fact]
    public async Task Zero_or_negative_amounts_refuse()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(line.Key!.Value, seed.Contract1.Key, null, 0m, 20_000m), "ana"));

        Assert.Equal("Informe kg e valor maiores que zero.", ex.Message);
    }

    [Fact]
    public async Task Unknown_line_is_not_found()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).ExecuteAsync(
            new PurchaseCoverageLinkRequest(Guid.NewGuid(), seed.Contract1.Key, null, 10_000m, 20_000m), "ana"));

        Assert.Equal("Linha de documento de entrada não encontrada.", ex.Message);
    }
}
