using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using Recorder = SiagroB1.Application.Tests.ShipmentLoads.SapDraftBillingScenario.RecordingUnitOfWork;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226 parte B (R14): estornar/cancelar/excluir depois de uma efetivação incerta. Com a efetivação pendente ou
/// Unknown a nota pode existir no SAP sem <c>SapDocEntry</c> no documento; apagar o esboço já consumido responde 404 =
/// sucesso e a reconfirmação criaria OUTRO esboço — duas notas fiscais. A exclusão só segue com o esboço comprovadamente
/// aberto no SAP. E a trava de emissão impede apagar o esboço enquanto a transmissão está em andamento.
/// </summary>
public class SalesInvoiceSapConversionGuardTests : IDisposable
{
    private const int DraftEntry = SapDraftBillingScenario.DraftEntry;
    private const string Unconfirmed =
        "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de estornar, cancelar ou excluir.";
    private const string InvoiceExists = "A nota fiscal deste documento já existe no SAP: use Atualizar situação.";

    private readonly SapDraftBillingScenario _s = new();

    public void Dispose() => _s.Dispose();

    private static SapDocumentResult SapInvoice() => new(310026, 310026, SapDraftBillingScenario.Total, 198233, "1", []);

    /// <summary>Carga faturada (Confirmado com o esboço 131416) e uma efetivação desse esboço no estado pedido.</summary>
    private async Task<SalesInvoice> BilledWithConversionAsync(SapRequestStatus? conversion)
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        var invoice = _s.Invoice();
        await _s.Billing().ExecuteAsync(invoice, "tester");

        if (conversion is { } status)
        {
            var reference = await _s.Log.FindDraftReferenceAsync(invoice.Key, DraftEntry);
            var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference!, "tester");
            if (status != SapRequestStatus.Pending)
                await _s.Log.CloseAsync(request, status, DraftEntry, error: "timeout");
        }

        return await _s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync();
    }

    private SalesInvoicesReverseConfirmService Reverse(Recorder db, NfeNumberReservationService? emissionLock = null) => new(db,
        new SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentReleasesRecalculateShippedService(db.Context),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
        new FakeStringLocalizer<Resource>(),
        erpDraft: _s.DraftService(db, emissionLock: emissionLock));

    private SalesInvoicesCancelService Cancel(Recorder db) => new(db,
        new SalesShipmentReleasesRecalculateShippedService(db.Context),
        new SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesCancelService>.Instance,
        erpDraft: _s.DraftService(db));

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    private async Task AssertUntouchedAsync(SalesInvoice invoice, Recorder db)
    {
        Assert.Equal("Rollback", db.Log.Last());
        Assert.DoesNotContain("Commit", db.Log);
        Assert.Empty(_s.Sap.DeletedDrafts);
        // O InMemory não desfaz o que o estorno salvou antes (a situação); o rollback acima é a prova de atomicidade.
        // O esboço, que é o que importa aqui, nunca saiu do documento.
        Assert.Equal(DraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        Assert.DoesNotContain(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
    }

    [Fact]
    public async Task Unknown_conversion_whose_invoice_exists_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown);
        _s.Sap.InvoiceByReference = SapInvoice();
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Unknown_conversion_with_the_draft_still_open_lets_the_reversal_delete_it()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown);
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapDraftEntry);
        // A efetivação incerta foi encerrada: o esboço estava aberto e não existe mais. Não trava o próximo estorno.
        var conversion = Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Failed, conversion.Status);
    }

    [Fact]
    public async Task Unknown_conversion_without_invoice_nor_open_draft_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Unknown_conversion_whose_lookup_fails_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown);
        _s.Sap.FailFindInvoiceWith = new SapResultUnknownException("SAP fora do ar");
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Refused_conversion_does_not_block_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Failed);
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
    }

    [Fact]
    public async Task Pending_conversion_whose_invoice_exists_refuses_the_cancellation()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Pending);
        _s.Sap.InvoiceByReference = SapInvoice();
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Cancel(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Unknown_conversion_whose_invoice_exists_refuses_the_draft_deletion_used_by_delete()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown);
        _s.Sap.InvoiceByReference = SapInvoice();

        var e = await Assert.ThrowsAsync<DefaultException>(() => _s.DraftService(_s.Db).DeleteAsync(invoice, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Equal(DraftEntry, invoice.SapDraftEntry);
    }

    [Fact]
    public async Task Reversal_while_the_nfe_is_being_transmitted_is_refused()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        var emissionLock = new FakeNfeNumberReservationService { EmissionBusy = true };
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db, emissionLock).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal("A NF-e deste documento está sendo transmitida. Aguarde e tente de novo.", e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Draft_deletion_holds_the_emission_lock_only_while_it_runs()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        var emissionLock = new FakeNfeNumberReservationService();
        var db = new Recorder(_s.Db);

        await Reverse(db, emissionLock).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(1, emissionLock.LockAttempts);
        Assert.Equal(0, emissionLock.LocksHeld);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Invoice_stored_by_a_concurrent_transmission_is_seen_from_the_database()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        // A transmissão gravou a nota por outra conexão; o documento rastreado aqui ainda está sem ela.
        await using (var other = new SiagroB1.Infra.Context.AppDbContext(TestDb.Options(_s.DatabaseName)))
        {
            var stored = await other.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
            stored.SapDocEntry = 310026;
            await other.SaveChangesAsync();
        }

        var e = await Assert.ThrowsAsync<DefaultException>(() => _s.DraftService(_s.Db).DeleteAsync(invoice, "tester"));

        Assert.Equal(SalesInvoiceNfeLock.SapIssuedInvoiceMessage, e.Message);
        Assert.Null(invoice.SapDocEntry);
        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    /// <summary>A registração do SAPB1 entrega a trava ao serviço do esboço (parâmetro opcional do construtor).</summary>
    [Fact]
    public async Task Container_supplies_the_emission_lock_to_the_draft_service()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        var emissionLock = new FakeNfeNumberReservationService { EmissionBusy = true };
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork>(_ => _s.Db);
        services.AddSingleton(TaxTestServices.IssuanceGate(_s.Db, "SAPB1"));
        services.AddSingleton<ISapServiceLayerClient>(_s.Sap);
        services.AddSingleton(_s.Log);
        services.AddSingleton<ILogger<SapSalesInvoiceDraftService>>(NullLogger<SapSalesInvoiceDraftService>.Instance);
        services.AddSingleton<NfeNumberReservationService>(emissionLock);
        services.AddScoped<ISalesInvoiceErpDraft, SapSalesInvoiceDraftService>();
        await using var provider = services.BuildServiceProvider();

        var draft = provider.CreateScope().ServiceProvider.GetRequiredService<ISalesInvoiceErpDraft>();
        var e = await Assert.ThrowsAsync<DefaultException>(() => draft.DeleteAsync(invoice, "tester"));

        Assert.Equal("A NF-e deste documento está sendo transmitida. Aguarde e tente de novo.", e.Message);
    }
}
