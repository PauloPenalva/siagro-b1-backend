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

    /// <summary>Mais velho que o tempo mínimo para aceitar "esboço aberto ⇒ a efetivação não aconteceu".</summary>
    private static readonly TimeSpan Settled = SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1);

    /// <summary>
    /// Carga faturada (Confirmado com o esboço 131416) e uma efetivação no estado pedido, gravada há <paramref name="age"/>
    /// (nulo = agora). <paramref name="reference"/> nulo = a do esboço atual; outra = efetivação de um esboço ANTERIOR.
    /// </summary>
    private async Task<SalesInvoice> BilledWithConversionAsync(SapRequestStatus? conversion, TimeSpan? age = null,
        string? reference = null)
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        var invoice = _s.Invoice();
        await _s.Billing().ExecuteAsync(invoice, "tester");

        if (conversion is { } status)
        {
            reference ??= await _s.Log.FindDraftReferenceAsync(invoice.Key, DraftEntry);
            var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference!, "tester");
            if (status != SapRequestStatus.Pending)
                await _s.Log.CloseAsync(request, status, DraftEntry, error: "timeout");

            if (age is { } elapsed)
            {
                // Datas do pedido na hora local, como o registro grava (DateTime.Now).
                await using var other = new SiagroB1.Infra.Context.AppDbContext(TestDb.Options(_s.DatabaseName));
                var row = await other.SapDocumentRequests.SingleAsync(r => r.Key == request);
                row.CreatedAt = DateTime.Now - elapsed;
                row.UpdatedAt = row.UpdatedAt is null ? null : DateTime.Now - elapsed;
                await other.SaveChangesAsync();
            }
        }

        return await _s.Db.Context.SalesInvoices.Include(i => i.Items).SingleAsync();
    }

    private async Task<SapDocumentRequest> ConversionAsync() =>
        Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.ConvertDraft);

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
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, Settled);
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
        // Recente: a efetivação pode estar em andamento (rodada 3: passado o tempo mínimo, o estorno segue).
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, TimeSpan.FromMinutes(1));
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

    // ─── Rodada 2: tempo mínimo, conferência depois da exclusão, esboço anterior, falha da trava ───

    [Fact]
    public async Task Recent_unknown_conversion_with_the_draft_still_open_refuses_the_reversal()
    {
        // O SaveDraftToDocument pode ainda estar rodando: esboço aberto não prova nada antes do tempo mínimo.
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, TimeSpan.FromMinutes(1));
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        await AssertUntouchedAsync(invoice, db);
        Assert.Equal(SapRequestStatus.Unknown, (await ConversionAsync()).Status);
    }

    [Fact]
    public async Task Settled_unknown_conversion_without_invoice_nor_open_draft_lets_the_reversal_proceed()
    {
        // Rodada 3: esboço apagado à mão no SAP, ou por uma tentativa anterior cuja conferência falhou. Passado o tempo
        // mínimo, sem nota pela referência = não efetivou: o estorno segue (sem isso o usuário ficava num beco).
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, Settled);
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        // O DELETE do esboço que já não existe responde 404 = sucesso (aqui o falso completa).
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(2, _s.Sap.InvoiceLookups);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(SapRequestStatus.Failed, (await ConversionAsync()).Status);
    }

    [Fact]
    public async Task Invoice_appearing_after_the_draft_deletion_refuses_the_reversal_and_keeps_the_conversion_unknown()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, Settled);
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        // A efetivação terminou antes do DELETE, que respondeu 404 (= sucesso): a nota aparece na segunda busca.
        _s.Sap.InvoiceAfterDelete = SapInvoice();
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        Assert.Equal("Rollback", db.Log.Last());
        Assert.DoesNotContain("Commit", db.Log);
        Assert.Equal(2, _s.Sap.InvoiceLookups);
        // Fica Unknown: o "Transmitir", o "Atualizar situação" e a sincronização adotam a nota pela referência.
        Assert.Equal(SapRequestStatus.Unknown, (await ConversionAsync()).Status);
        Assert.Equal(DraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        var deletion = Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Failed, deletion.Status);
    }

    [Fact]
    public async Task Lookup_failing_after_the_draft_deletion_refuses_the_reversal_and_keeps_the_conversion_unknown()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, Settled);
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        _s.Sap.FailFindInvoiceAfterDeleteWith = new SapResultUnknownException("SAP fora do ar");
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Equal("Rollback", db.Log.Last());
        Assert.Equal(SapRequestStatus.Unknown, (await ConversionAsync()).Status);
        var deletion = Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Unknown, deletion.Status);
    }

    [Fact]
    public async Task Unknown_conversion_of_an_earlier_draft_whose_invoice_exists_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, reference: "0123456789AB");
        _s.Sap.InvoiceByReference = SapInvoice();
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Unknown_conversion_of_an_earlier_draft_without_invoice_does_not_block_the_current_draft()
    {
        // Recente e sem esboço aberto: para o esboço ATUAL isso recusaria; para o anterior, só a nota importa.
        var invoice = await BilledWithConversionAsync(SapRequestStatus.Unknown, reference: "0123456789AB");
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(1, _s.Sap.InvoiceLookups);
        // Não é encerrada aqui: diz respeito a outro esboço.
        Assert.Equal(SapRequestStatus.Unknown, (await ConversionAsync()).Status);
    }

    [Fact]
    public async Task Failure_opening_the_emission_lock_is_a_business_message()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            Reverse(db, new BrokenEmissionLock()).ExecuteAsync(invoice.Key, "tester"));

        Assert.IsType<DefaultException>(e);
        Assert.Equal("Não foi possível obter a trava de emissão deste documento. Tente de novo.", e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    /// <summary>Trava cuja conexão não abre (no real, SqlException ao abrir a conexão da sp_getapplock).</summary>
    private sealed class BrokenEmissionLock() : NfeNumberReservationService(null!, null!)
    {
        public override Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey) =>
            throw new InvalidOperationException("A network-related error occurred while establishing a connection.");
    }

    // ─── R24: nota pelo OINV.draftKey antes de apagar o esboço, em todo caso ───

    private const string ClosedOutside =
        "O esboço deste documento foi fechado no SAP fora do Siagro: confira no SAP se a nota foi lançada antes de " +
        "estornar, cancelar ou excluir.";

    /// <summary>Banco do SAP com a nota 310026 nascida do esboço 131416 (filial "01" = BPLId 1).</summary>
    private async Task<SiagroB1.Infra.Context.SapErpDbContext> SapWithInvoiceByDraftKeyAsync()
    {
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310026, DraftEntry, 1, SapDraftBillingScenario.Total);
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);
        return sap;
    }

    [Theory]
    [InlineData(SapDraftState.NotFound)]
    [InlineData(SapDraftState.Open)]
    [InlineData(SapDraftState.Closed)]
    public async Task Reversal_is_refused_when_an_invoice_exists_by_draft_key_whatever_the_draft_state(SapDraftState state)
    {
        // Sem efetivação incerta e sem nota pela referência (Comments editado no SAP): só o draftKey sabe da nota.
        var invoice = await BilledWithConversionAsync(conversion: null);
        using var sap = await SapWithInvoiceByDraftKeyAsync();
        _s.Sap.DraftStates[DraftEntry] = state;
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Cancellation_is_refused_when_an_invoice_exists_by_draft_key()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        using var sap = await SapWithInvoiceByDraftKeyAsync();
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Cancel(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Closed_draft_without_invoice_by_draft_key_nor_reference_is_still_refused_as_closed_outside()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb());
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.Closed;
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(ClosedOutside, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Draft_key_lookup_failure_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        _s.DraftKeyLookup = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        await AssertUntouchedAsync(invoice, db);
    }

    [Fact]
    public async Task Without_an_invoice_by_draft_key_the_reversal_of_an_open_draft_proceeds()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        // Nota de OUTRO esboço e o documento de cancelamento deste não contam.
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310020, DraftEntry + 1, 1, SapDraftBillingScenario.Total);
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, 310021, DraftEntry, 1, SapDraftBillingScenario.Total, canceled: "C");
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(["Begin", "Commit"], db.Log);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        await sap.DisposeAsync();
    }

    [Fact]
    public async Task Without_the_draft_key_lookup_the_reversal_behaves_as_before()
    {
        // Dependência ausente (STANDALONE, montagem antiga): nada é procurado pelo draftKey.
        var invoice = await BilledWithConversionAsync(conversion: null);
        var db = new Recorder(_s.Db);

        await Reverse(db).ExecuteAsync(invoice.Key, "tester");

        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Null((await ReloadAsync(invoice.Key)).SapDraftEntry);
    }

    [Fact]
    public async Task Invoice_appearing_by_draft_key_after_the_delete_refuses_the_reversal_and_keeps_the_draft()
    {
        // Esboço aberto e nenhuma nota antes; a efetivação termina no SAP entre a conferência e o DELETE.
        var invoice = await BilledWithConversionAsync(conversion: null);
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);
        _s.Sap.AfterDelete = () => SapDraftKeyTestSupport.AddInvoice(sap, 310026, DraftEntry, 1, SapDraftBillingScenario.Total);
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(InvoiceExists, e.Message);
        Assert.Equal("Rollback", db.Log.Last());
        Assert.DoesNotContain("Commit", db.Log);
        Assert.Equal([DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(DraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        var deletion = Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Failed, deletion.Status);
        await sap.DisposeAsync();
    }

    [Fact]
    public async Task Draft_key_lookup_failing_after_the_delete_refuses_the_reversal()
    {
        var invoice = await BilledWithConversionAsync(conversion: null);
        var lookup = new FailAfterDeleteLookup(_s.Sap);
        _s.DraftKeyLookup = lookup;
        var db = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(db).ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Equal("Rollback", db.Log.Last());
        Assert.Equal(DraftEntry, (await ReloadAsync(invoice.Key)).SapDraftEntry);
        Assert.Equal(SapRequestStatus.Unknown,
            Assert.Single(await _s.RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft).Status);
    }

    /// <summary>Banco do SAP que responde antes do DELETE e cai depois dele.</summary>
    private sealed class FailAfterDeleteLookup(FakeSapServiceLayerClient sap)
        : SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb())
    {
        public override Task<SapDraftKeyMatch?> FindInvoicesByDraftKeyAsync(int draftEntry, CancellationToken ct = default) =>
            sap.DeletedDrafts.Count > 0
                ? throw new InvalidOperationException("SQL fora do ar")
                : Task.FromResult<SapDraftKeyMatch?>(null);
    }
}
