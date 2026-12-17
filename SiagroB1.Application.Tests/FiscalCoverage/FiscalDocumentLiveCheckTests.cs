using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Deltas;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using SiagroB1.Web.Controllers;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §8 (tarefa 12): antes de faturar a carga, cancelar a NF, encerrar o contrato e encerrar a conferência que
/// conclui a carga, o Siagro pergunta ao SAP e ao add-on fiscal se as notas continuam válidas. A nota achada cancelada
/// tem o cancelamento aplicado e a ação para com o aviso da tarefa 11; sem resposta, recusa — menos na conferência, que
/// segue e anota na carga. SAP (banco em memória), add-on e TaxPlus de mentira; nada real é chamado.
/// </summary>
public class FiscalDocumentLiveCheckTests
{
    private const int DraftEntry = 131416;
    private const int InvoiceEntry = 310026;
    private const string Number = "198300";
    private const string TaxId = "12345678000199";
    private const string AccessKey = "35" + "2612" + "12345678000199" + "55" + "001" + "000198300" + "1" + "00000001" + "5";

    private const string Unavailable =
        "Não foi possível conferir as notas no SAP e na SEFAZ agora. Tente novamente em instantes.";
    private const string Reopened =
        "A NF 198300 foi cancelada no SAP. Os vínculos foram estornados e a carga foi reaberta.";
    private const string UncheckedAlert =
        "Não foi possível conferir no SAP e na SEFAZ se as notas da carga continuam válidas.";

    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);
    private readonly InMemorySapInvoiceSyncLock _lock = new();
    private readonly CountingFiscal _fiscal = new();
    private readonly List<int[]> _sapReads = [];

    /// <summary>Trava do documento como a do SQL Server: não reentrante (quem a segura e pede de novo é recusado).</summary>
    private readonly FakeNfeNumberReservationService _emission = new() { NonReentrant = true };
    private Exception? _sapFailure;
    private TimeSpan _deadline = SapFiscalDocumentLiveCheck.DefaultDeadline;
    private ServiceProvider _provider = null!;

    private DateTime Now => _clock.GetLocalNow().DateTime;

    // ---------- faturar a carga ----------

    [Fact]
    public async Task Billing_with_sap_down_leaves_nothing_behind()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _sapFailure = new FakeDbException();
        var before = await SnapshotAsync(s);
        var draft = new RecordingDraft();

        var e = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            s.Billing(s.NewDb(), draft, liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));

        Assert.Equal(Unavailable, e.Message);
        Assert.Single(_sapReads);
        Assert.Equal(0, draft.Created);
        var after = await SnapshotAsync(s);
        Assert.Equal(before.Invoices, after.Invoices);
        Assert.Equal(before.Allocations, after.Allocations);
        Assert.Equal(before.Movements, after.Movements);
        Assert.Equal(before.ChangeLogs, after.ChangeLogs);
        Assert.Equal(before.Load, after.Load);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(s.DatabaseName, prior.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Billing_finds_the_previous_note_cancelled_and_stops()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        var draft = new RecordingDraft();

        var e = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            s.Billing(s.NewDb(), draft, liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));

        Assert.Equal(Reopened, e.Message);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(s.DatabaseName, prior.Key)).InvoiceStatus);
        var load = await s.LoadAsync();
        Assert.Equal(Reopened, load.FiscalAlert);
        Assert.Equal(0m, load.InvoicedQuantity);
        await using var read = s.Read();
        Assert.Equal(1, await read.SalesInvoices.CountAsync());
        Assert.Equal(0, draft.Created);
    }

    /// <summary>A nota morta já conhecida (marcada antes) não é "achada" de novo: vale a recusa do faturamento da tarefa 11.</summary>
    [Fact]
    public async Task Billing_with_a_known_dead_note_keeps_the_billing_refusal()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        var db = s.NewDb();
        db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN000001", CardCode = AdvanceBillingScenario.CardCode,
            Direction = FinancialDirection.Receivable, DueDate = new DateTime(2027, 1, 10), NetAmount = 20_000m,
            SettledAmount = 100m, Status = FinancialDocumentStatus.PartiallySettled, Currency = CurrencyType.Brl,
            SalesInvoiceKey = prior.Key,
        });
        var stored = await db.Context.SalesInvoices.SingleAsync(i => i.Key == prior.Key);
        stored.SapNoteCancelledAt = Now.AddHours(-1);
        stored.SapCancelPending = true;
        stored.SapCancelPendingReason = "O documento DS000009 possui baixa financeira (título FN000001). Cancelamento não permitido.";
        await db.SaveChangesAsync();
        await SapInvoiceAsync(InvoiceEntry, "Y");

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));

        Assert.Single(_sapReads);
        Assert.Equal(
            "A NF 198300 foi cancelada no SAP, mas o documento DS000009 ainda não pôde ser cancelado: O documento DS000009 " +
            "possui baixa financeira (título FN000001). Cancelamento não permitido. Resolva antes de emitir outra.", e.Message);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(s.DatabaseName, prior.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Billing_with_valid_notes_goes_on()
    {
        var s = await BillingScenarioAsync();
        await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");

        await s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester");

        Assert.Single(_sapReads);
        Assert.Equal([InvoiceEntry], _fiscal.Asked);
        Assert.Equal(20_000m, (await s.LoadAsync()).InvoicedQuantity);
    }

    [Fact]
    public async Task Billing_a_load_without_sap_notes_calls_nothing()
    {
        var s = await BillingScenarioAsync();
        await PriorNoteAsync(s, inSap: false);

        await s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester");

        Assert.Empty(_sapReads);
        Assert.Empty(_fiscal.Asked);
    }

    [Fact]
    public async Task Without_the_addon_configured_only_sap_is_asked_and_that_is_an_answer()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _fiscal.Configured = false;

        var result = await LiveCheck().CheckAsync([prior.Key], recentOnly: false);

        Assert.True(result.Available);
        Assert.Empty(result.CancelledNotes);
        Assert.Single(_sapReads);
        Assert.Empty(_fiscal.Asked);
    }

    [Fact]
    public async Task Busy_sync_is_treated_as_unavailable()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        await using var held = await _lock.TryAcquireAsync(new FakeCompanyContext().Current!.Code);

        var result = await LiveCheck().CheckAsync([prior.Key], recentOnly: false);

        Assert.False(result.Available);
        Assert.Empty(result.CancelledNotes);
        Assert.Empty(_sapReads);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(s.DatabaseName, prior.Key)).InvoiceStatus);
        var e = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));
        Assert.Equal(Unavailable, e.Message);
    }

    // ---------- cancelar ----------

    [Fact]
    public async Task Cancel_with_addon_down_is_refused()
    {
        var api = TaxPlus();
        var seed = await CoverageScenarioAsync(SiagroCancellation(api));
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _fiscal.Silent.Add(InvoiceEntry);

        using var scope = _provider.CreateScope();
        var e = await Assert.ThrowsAnyAsync<DefaultException>(() => scope.ServiceProvider
            .GetRequiredService<SapSalesInvoiceCancelService>()
            .CancelAsync(invoice.Key, "Pedido cancelado pelo cliente antes da saída", "tester"));

        Assert.Equal(Unavailable, e.Message);
        Assert.Equal([InvoiceEntry], _fiscal.Asked);
        Assert.Empty(api.CancellationRequests);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Cancel_of_a_note_already_cancelled_in_sap_applies_it_and_answers_with_the_alert()
    {
        var api = TaxPlus();
        var seed = await CoverageScenarioAsync(SiagroCancellation(api));
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await SapInvoiceAsync(InvoiceEntry, "Y");

        using var scope = _provider.CreateScope();
        var e = await Assert.ThrowsAnyAsync<DefaultException>(() => scope.ServiceProvider
            .GetRequiredService<SapSalesInvoiceCancelService>()
            .CancelAsync(invoice.Key, "Pedido cancelado pelo cliente antes da saída", "tester"));

        Assert.Equal(Reopened, e.Message);
        Assert.Empty(api.CancellationRequests);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
        // A consulta veio antes da trava do "Cancelar": a sincronização tomou a trava do documento sem ser recusada.
        Assert.Equal(1, _emission.LockAttempts);
        Assert.Equal(0, _emission.ReentrantRefusals);
    }

    // ---------- encerrar o contrato ----------

    [Fact]
    public async Task Closing_the_contract_asks_the_addon_only_for_recent_notes()
    {
        var seed = await CoverageScenarioAsync();
        for (var i = 0; i < 10; i++)
        {
            var recent = i < 2;
            await IssuedAsync(seed, 400_000 + i, $"{200_000 + i}",
                authorizedAt: recent ? Now.AddDays(-1) : Now.AddDays(-30));
            await SapInvoiceAsync(400_000 + i, "N");
        }

        await CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester");

        var read = Assert.Single(_sapReads);
        Assert.Equal(10, read.Length);
        Assert.Equal([400_000, 400_001], _fiscal.Asked.Order().ToList());
        Assert.Equal(ContractStatus.Finished,
            (await seed.NewDb().Context.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract45.Key)).Status);
    }

    [Fact]
    public async Task Closing_the_contract_with_a_cancelled_note_stops_and_with_sap_down_is_refused()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        _sapFailure = new FakeDbException();

        var down = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));
        Assert.Equal(Unavailable, down.Message);

        _sapFailure = null;
        var cancelled = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));
        Assert.Equal(Reopened, cancelled.Message);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
        Assert.Equal(ContractStatus.Approved,
            (await seed.NewDb().Context.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract45.Key)).Status);
    }

    // ---------- encerrar a conferência ----------

    [Fact]
    public async Task Closing_the_last_delivery_with_sap_down_proceeds_with_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _sapFailure = new FakeDbException();
        var itemKey = invoice.Items.Single().Key!.Value;

        var unchecked_ = await Closing(seed).BeforeClosingAsync(itemKey);

        Assert.Equal(seed.Load.Key, unchecked_);
        Assert.Single(_sapReads);
        await CloseDeliveryAsync(seed, itemKey);
        await Closing(seed).AfterClosingAsync(seed.Load.Key);

        var load = await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        Assert.Equal(ShipmentLoadStatus.Completed, load.Status);
        Assert.Equal(UncheckedAlert, load.FiscalAlert);
        Assert.Equal(Now, load.FiscalAlertAt);
    }

    [Fact]
    public async Task Closing_the_last_delivery_keeps_a_dead_note_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        var dead = await IssuedAsync(seed, InvoiceEntry + 1, "198301", configure: i =>
        {
            i.InvoiceStatus = InvoiceStatus.Returned;
            i.SapNoteCancelledAt = Now.AddHours(-1);
            i.SapCancelPending = true;
            i.SapCancelPendingReason = "Título baixado.";
        });
        await InvoicedLoadAsync(seed, 2_000m);
        var deadAlert = "A NF 198301 foi cancelada no SAP. Os vínculos foram estornados, mas o documento " +
                        $"{dead.InvoiceNumber} ainda não pôde ser cancelado: Título baixado.";
        await ChangeLoadAsync(seed, l => { l.FiscalAlert = deadAlert; l.FiscalAlertAt = Now.AddHours(-1); });
        _sapFailure = new FakeDbException();
        var itemKey = invoice.Items.Single().Key!.Value;

        var unchecked_ = await Closing(seed).BeforeClosingAsync(itemKey);
        await CloseDeliveryAsync(seed, itemKey);
        await Closing(seed).AfterClosingAsync(unchecked_!.Value);

        var load = await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        Assert.Equal(ShipmentLoadStatus.Completed, load.Status);
        Assert.Equal(deadAlert, load.FiscalAlert);
    }

    [Fact]
    public async Task Closing_the_last_delivery_that_finds_the_note_cancelled_stops()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "Y");

        var e = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            Closing(seed).BeforeClosingAsync(invoice.Items.Single().Key!.Value));

        Assert.Equal(Reopened, e.Message);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Closing_a_delivery_that_does_not_complete_the_load_does_not_query()
    {
        var seed = await CoverageScenarioAsync();
        var first = await IssuedAsync(seed, InvoiceEntry, Number);
        await IssuedAsync(seed, InvoiceEntry + 1, "198301");
        await InvoicedLoadAsync(seed, 2_000m);
        await SapInvoiceAsync(InvoiceEntry, "Y");

        var unchecked_ = await Closing(seed).BeforeClosingAsync(first.Items.Single().Key!.Value);

        Assert.Null(unchecked_);
        Assert.Empty(_sapReads);
        Assert.Empty(_fiscal.Asked);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(seed.DatabaseName, first.Key)).InvoiceStatus);
    }

    // ---------- desligado ----------

    [Fact]
    public async Task Coverage_off_or_standalone_never_queries()
    {
        // Cobertura desligada: faturar, encerrar contrato e conferência não consultam nada.
        var off = await BillingScenarioAsync(coverageEnabled: false);
        await PriorNoteAsync(off);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        await off.Billing(off.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(off.Invoice(10_000m), "tester");

        var seed = await CoverageScenarioAsync(coverageEnabled: false);
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        Assert.Null(await Closing(seed).BeforeClosingAsync(invoice.Items.Single().Key!.Value));
        await CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester");

        // STANDALONE: o faturamento não pergunta nem com a consulta registrada por engano.
        var standalone = await BillingScenarioAsync(erp: "STANDALONE");
        await PriorNoteAsync(standalone);
        await standalone.Billing(standalone.NewDb(), liveCheck: LiveCheck())
            .ExecuteAsync(standalone.Invoice(10_000m), "tester");

        Assert.Empty(_sapReads);
        Assert.Empty(_fiscal.Asked);
    }

    // ---------- revisão 1, Important 1: contrato com nota morta já conhecida ----------

    /// <summary>
    /// Documento vivo com alocação no contrato e a nota já marcada morta (pendência gravada antes): o encerramento é recusado
    /// com o texto da recusa de faturamento, trocando só o fim. A trava do documento ocupada segura o documento vivo.
    /// </summary>
    [Fact]
    public async Task Closing_the_contract_with_a_known_dead_note_is_refused()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number, configure: i =>
        {
            i.SapNoteCancelledAt = Now.AddHours(-1);
            i.SapCancelPending = true;
            i.SapCancelPendingReason = "Título baixado.";
        });
        await SapInvoiceAsync(InvoiceEntry, "Y");
        _emission.EmissionBusy = true;

        var e = await Assert.ThrowsAnyAsync<Exception>(() => CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));

        Assert.Equal($"A NF 198300 foi cancelada no SAP, mas o documento {invoice.InvoiceNumber} ainda não pôde ser " +
                     "cancelado: Título baixado. Resolva antes de encerrar o contrato.", e.Message);
        Assert.Equal(ContractStatus.Approved,
            (await seed.NewDb().Context.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract45.Key)).Status);
    }

    /// <summary>Contrato inexistente ou não aprovado: recusa sem perguntar nada ao SAP.</summary>
    [Fact]
    public async Task Closing_a_contract_that_is_not_approved_asks_nothing()
    {
        var seed = await CoverageScenarioAsync();
        await IssuedAsync(seed, InvoiceEntry, Number);
        await SapInvoiceAsync(InvoiceEntry, "N");
        var db = seed.NewDb();
        (await db.Context.SalesContracts.SingleAsync(c => c.Key == seed.Contract45.Key)).Status = ContractStatus.Finished;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));
        await Assert.ThrowsAsync<NotFoundException>(() => CloseContract(seed).ExecuteAsync(Guid.NewGuid(), "tester"));

        Assert.Empty(_sapReads);
        Assert.Empty(_fiscal.Asked);
    }

    // ---------- revisão 1, Important 2: "não encontrada" é resposta; só falha é "sem resposta" ----------

    /// <summary>Vínculo manual antigo que o TaxPlus não conhece (a API respondeu "não há o lote"): o faturamento segue.</summary>
    [Fact]
    public async Task Billing_with_an_old_manual_link_unknown_to_taxplus_goes_on()
    {
        var api = new FakeTaxPlusApiClient("93", TaxId, "9313999999", 999999, AccessKey, Number, FiscalCoverageSeed.Customer);
        var s = await BillingScenarioAsync(extra: services => services.AddScoped<ISapFiscalDocumentSource>(sp =>
            new TaxPlusApiFiscalDocumentSource(api, new TaxPlusBatchResolver(),
                new TaxPlusInvoiceProbeBuilder(_sap, sp.GetRequiredService<AppDbContext>()),
                NullLogger<TaxPlusApiFiscalDocumentSource>.Instance)));
        var prior = await PriorNoteAsync(s);
        await ChangeInvoiceAsync(s.DatabaseName, prior.Key, i => (i.SapDraftEntry, i.ChaveNFe) = (null, null));
        await SapInvoiceAsync(InvoiceEntry, "N", customer: AdvanceBillingScenario.CardCode);

        await s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester");

        Assert.True(api.DocumentQueries > 0);
        Assert.Equal(20_000m, (await s.LoadAsync()).InvoicedQuantity);
    }

    [Fact]
    public async Task Addon_not_found_is_an_answer_and_failure_is_not()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");

        _fiscal.Unknown.Add(InvoiceEntry);
        Assert.True((await LiveCheck().CheckAsync([prior.Key], recentOnly: false)).Available);

        _fiscal.Unknown.Clear();
        _fiscal.Silent.Add(InvoiceEntry);
        Assert.False((await LiveCheck().CheckAsync([prior.Key], recentOnly: false)).Available);
    }

    // ---------- revisão 1, Important 3: cancelada no SAP nunca sai "válida" ----------

    /// <summary>
    /// Pendência sem relação (gravada antes) + trava do documento ocupada + nota cancelada no SAP: o documento não foi
    /// tratado; a consulta não diz "válida".
    /// </summary>
    [Fact]
    public async Task Cancelled_in_sap_with_an_unrelated_pendency_and_busy_document_is_no_answer()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number, configure: i =>
        {
            i.SapCancelPending = true;
            i.SapCancelPendingReason = "O total da nota no SAP difere do documento.";
        });
        await SapInvoiceAsync(InvoiceEntry, "Y");
        _emission.EmissionBusy = true;

        var result = await LiveCheck().CheckAsync([invoice.Key], recentOnly: false);

        Assert.False(result.Available);
        Assert.Empty(result.CancelledNotes);
        var stored = await InvoiceAsync(seed.DatabaseName, invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Null(stored.SapNoteCancelledAt);
        var e = await Assert.ThrowsAnyAsync<DefaultException>(() => CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));
        Assert.Equal(Unavailable, e.Message);
    }

    /// <summary>
    /// Nota adotada cancelada no SAP com outra nota viva do mesmo esboço: o documento fica vivo com a pendência. Faturar e
    /// encerrar o contrato são recusados com o texto dela; o "Cancelar" do próprio documento segue como antes.
    /// </summary>
    [Fact]
    public async Task Adopted_note_cancelled_with_a_live_sibling_refuses_billing_and_contract_with_the_pendency()
    {
        var s = await BillingScenarioAsync(extra: services => services.AddScoped(_ => new SapInvoiceDraftKeyLookup(_sap)));
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "Y", draftKey: DraftEntry);
        await SapInvoiceAsync(InvoiceEntry + 1, "N", draftKey: DraftEntry);
        var pendency = SapInvoicePendencies.AdoptedCancelledWithSiblingMessage(
            SapInvoicePendencies.InvoiceLabel(InvoiceEntry, InvoiceEntry),
            [SapInvoicePendencies.InvoiceLabel(InvoiceEntry + 1, InvoiceEntry + 1)]);

        var billing = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));

        Assert.Equal($"A NF 198300 foi cancelada no SAP, mas o documento DS000009 ainda não pôde ser cancelado: " +
                     $"{pendency.TrimEnd('.')}. Resolva antes de emitir outra.", billing.Message);
        var stored = await InvoiceAsync(s.DatabaseName, prior.Key);
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Equal(pendency, stored.SapCancelPendingReason);
        Assert.Null(stored.SapNoteCancelledAt);

        var contract = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            ContractClose(s).ExecuteAsync(s.Contract.Key, "tester"));
        Assert.Equal($"A NF 198300 foi cancelada no SAP, mas o documento DS000009 ainda não pôde ser cancelado: " +
                     $"{pendency.TrimEnd('.')}. Resolva antes de encerrar o contrato.", contract.Message);

        // O "Cancelar" do documento não é recusado pela consulta: segue para o cancelamento de sempre.
        var cancel = await LiveCheck().CheckAsync([prior.Key], recentOnly: false);
        Assert.True(cancel.Available);
        Assert.Empty(cancel.CancelledNotes);
        await LiveCheck().EnsureAsync([prior.Key], recentOnly: false);
    }

    // ---------- revisão 1, minor 4: prazo total da consulta ----------

    [Fact]
    public async Task Live_check_has_a_total_deadline_counted_as_no_answer_and_releases_the_sync_lock()
    {
        var s = await BillingScenarioAsync();
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _fiscal.Hang = true;
        _deadline = TimeSpan.FromMilliseconds(300);
        BuildProvider(() => s.NewDb().Context);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await LiveCheck().CheckAsync([prior.Key], recentOnly: false);

        Assert.False(result.Available);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"demorou {watch.Elapsed}");
        await using var lockAgain = await _lock.TryAcquireAsync(new FakeCompanyContext().Current!.Code);
        Assert.NotNull(lockAgain);
        Assert.Equal(TimeSpan.FromSeconds(30), SapFiscalDocumentLiveCheck.DefaultDeadline);
    }

    // ---------- revisão 1, minor 5: a regra "conclui a carga" bate com a do recálculo ----------

    /// <summary>
    /// A cópia da regra em <see cref="ShipmentLoadsDeliveryClosingCheckService.CompletedLoadAsync"/> contra
    /// <see cref="ShipmentLoadsRecalculateInvoicedService.EvaluateClosureAsync"/> (pelo recálculo), nos mesmos dados.
    /// </summary>
    [Theory]
    [InlineData("uma nota, uma linha")]
    [InlineData("outra nota com linha aberta")]
    [InlineData("outra nota já encerrada")]
    [InlineData("outra nota pendente")]
    [InlineData("outra nota cancelada com linha aberta")]
    [InlineData("carga não faturada")]
    [InlineData("linha já encerrada")]
    [InlineData("devolução sem carga")]
    public async Task Completed_load_rule_matches_the_recalculation(string dataSet)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var first = await seed.InvoiceAsync(1_000m, seed.Contract45);
        var total = 1_000m;
        var lineKey = first.Items.Single().Key!.Value;
        switch (dataSet)
        {
            case "outra nota com linha aberta":
                await seed.InvoiceAsync(1_000m, seed.Contract45);
                total = 2_000m;
                break;
            case "outra nota já encerrada":
                await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (_, item) =>
                    (item.DeliveryStatus, item.DeliveredQuantity) = (SalesInvoiceDeliveryStatus.Closed, item.Quantity));
                total = 2_000m;
                break;
            case "outra nota pendente":
                await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Pending);
                total = 2_000m;
                break;
            case "outra nota cancelada com linha aberta":
                await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Cancelled);
                break;
            case "carga não faturada":
                total = 50_000m;
                break;
            case "linha já encerrada":
                await ChangeItemAsync(seed, lineKey, item =>
                    (item.DeliveryStatus, item.DeliveredQuantity) = (SalesInvoiceDeliveryStatus.Closed, item.Quantity));
                break;
            case "devolução sem carga":
                var back = await seed.ReturnAsync(first, 100m, (i, _) => i.ShipmentLoadKey = null);
                lineKey = back.Items.Single().Key!.Value;
                break;
        }

        await ChangeLoadAsync(seed, l => l.TotalQuantity = total);
        var db = seed.NewDb();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, seed.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
        var statusBefore = (await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key)).Status;

        var copy = await new ShipmentLoadsDeliveryClosingCheckService(seed.NewDb().Context, _clock).CompletedLoadAsync(lineKey);

        // A regra do recálculo: encerra a linha (sem gravar) e recalcula a carga no mesmo contexto.
        var truth = seed.NewDb();
        var line = await truth.Context.SalesInvoicesItems.SingleAsync(i => i.Key == lineKey);
        (line.DeliveryStatus, line.DeliveredQuantity) = (SalesInvoiceDeliveryStatus.Closed, line.Quantity);
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(truth.Context, seed.Load.Key, excludedInvoiceKeys: null);
        var completes = statusBefore != ShipmentLoadStatus.Completed
                        && (await truth.Context.ShipmentLoads.SingleAsync(l => l.Key == seed.Load.Key)).Status
                        == ShipmentLoadStatus.Completed;

        Assert.Equal(completes, copy == seed.Load.Key);
        Assert.Equal(dataSet is "uma nota, uma linha" or "outra nota já encerrada" or "outra nota cancelada com linha aberta",
            completes);
    }

    // ---------- revisão 1, minor 6: o controller da linha ----------

    [Fact]
    public async Task Patch_that_finds_the_note_cancelled_answers_bad_request_with_the_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        var itemKey = invoice.Items.Single().Key!.Value;

        var result = await Controller(seed.NewDb()).Patch(itemKey, ClosingPatch(1_000m));

        Assert.Equal(Reopened, Assert.IsType<BadRequestODataResult>(result).Error.Message);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
        Assert.Equal(SalesInvoiceDeliveryStatus.Open, (await ItemAsync(seed, itemKey)).DeliveryStatus);
    }

    [Fact]
    public async Task Put_that_finds_the_note_cancelled_answers_bad_request_with_the_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        var itemKey = invoice.Items.Single().Key!.Value;
        var entity = await ItemAsync(seed, itemKey);
        (entity.DeliveryStatus, entity.DeliveredQuantity) = (SalesInvoiceDeliveryStatus.Closed, entity.Quantity);

        var result = await Controller(seed.NewDb()).Put(itemKey, entity);

        Assert.Equal(Reopened, Assert.IsType<BadRequestODataResult>(result).Error.Message);
        Assert.Equal(SalesInvoiceDeliveryStatus.Open, (await ItemAsync(seed, itemKey)).DeliveryStatus);
    }

    [Fact]
    public async Task Patch_with_sap_down_closes_and_then_writes_the_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _sapFailure = new FakeDbException();
        var itemKey = invoice.Items.Single().Key!.Value;

        var result = await Controller(seed.NewDb()).Patch(itemKey, ClosingPatch(1_000m));

        Assert.IsType<NoContentResult>(result);
        var load = await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        Assert.Equal(ShipmentLoadStatus.Completed, load.Status);
        Assert.Equal(UncheckedAlert, load.FiscalAlert);
    }

    [Fact]
    public async Task Put_with_sap_down_closes_and_then_writes_the_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "N");
        _sapFailure = new FakeDbException();
        var itemKey = invoice.Items.Single().Key!.Value;
        var entity = await ItemAsync(seed, itemKey);
        (entity.DeliveryStatus, entity.DeliveredQuantity) = (SalesInvoiceDeliveryStatus.Closed, entity.Quantity);

        var result = await Controller(seed.NewDb()).Put(itemKey, entity);

        Assert.IsType<NoContentResult>(result);
        var load = await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        Assert.Equal(ShipmentLoadStatus.Completed, load.Status);
        Assert.Equal(UncheckedAlert, load.FiscalAlert);
    }

    /// <summary>
    /// Dois PATCHes no mesmo AppDbContext (o $batch do OData divide o escopo entre as requisições: conferido rodando o
    /// pipeline do OData 9.4.1). O primeiro rastreia as notas da carga (o recálculo); no segundo, que conclui a carga, a
    /// consulta grava em outro escopo a pendência do add-on na outra nota. O contexto compartilhado não pode seguir com a
    /// nota velha.
    /// </summary>
    [Fact]
    public async Task Two_patches_sharing_one_context_see_what_the_live_check_wrote()
    {
        var seed = await CoverageScenarioAsync();
        var first = await IssuedAsync(seed, InvoiceEntry, Number);
        var second = await IssuedAsync(seed, InvoiceEntry + 1, "198301");
        await InvoicedLoadAsync(seed, 2_000m);
        await SapInvoiceAsync(InvoiceEntry, "N");
        await SapInvoiceAsync(InvoiceEntry + 1, "N");
        _fiscal.Keys[InvoiceEntry + 1] = AccessKey.Replace("000198300", "000198301");
        _fiscal.Cancelled.Add(InvoiceEntry + 1);
        var shared = seed.NewDb();
        var controller = Controller(shared);

        Assert.IsType<NoContentResult>(await controller.Patch(first.Items.Single().Key!.Value, ClosingPatch(1_000m)));
        Assert.Empty(_sapReads);
        Assert.IsType<NoContentResult>(await controller.Patch(second.Items.Single().Key!.Value, ClosingPatch(1_000m)));

        Assert.Single(_sapReads);
        Assert.True((await InvoiceAsync(seed.DatabaseName, second.Key)).SapCancelPending);
        var tracked = await shared.Context.SalesInvoices.SingleAsync(i => i.Key == second.Key);
        Assert.True(tracked.SapCancelPending);
        Assert.Equal(ShipmentLoadStatus.Completed,
            (await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key)).Status);
    }

    // ---------- revisão 1, minor 7: falha ao gravar o aviso ----------

    [Fact]
    public async Task After_closing_logs_and_swallows_a_failure_to_save_the_alert()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await CloseDeliveryAsync(seed, invoice.Items.Single().Key!.Value);
        var logger = new TestLogger<ShipmentLoadsDeliveryClosingCheckService>();
        var failing = TestDb.CreateUnitOfWork(seed.DatabaseName, new FailingSave()).Context;

        await new ShipmentLoadsDeliveryClosingCheckService(failing, _clock, LiveCheck(), logger).AfterClosingAsync(seed.Load.Key);

        Assert.Single(logger.Entries, e => e.Message.Contains(seed.Load.Key.ToString()));
        Assert.Null((await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key)).FiscalAlert);
    }

    // ---------- revisão 2: documento com cancelamento pedido pelo Siagro em aberto ----------

    /// <summary>Pedido <c>CancelNfe</c> do Siagro gravado para o documento, como a máquina do cancelamento o deixa.</summary>
    private async Task OpenSiagroCancellationAsync(Guid key, SapRequestStatus status)
    {
        using var scope = _provider.CreateScope();
        var requests = scope.ServiceProvider.GetRequiredService<SapDocumentRequestLog>();
        var request = await requests.OpenAsync(key, SapRequestOperation.CancelNfe, SapDocumentRequestLog.NewReference(), "tester");
        if (status != SapRequestStatus.Pending)
            await requests.CloseAsync(request, status);
    }

    /// <summary>
    /// Pedido do Siagro em aberto e a nota já cancelada no SAP: o documento não é tratado pela consulta (é da máquina do
    /// cancelamento), mas a resposta não é "válida": o faturamento é recusado como sem resposta.
    /// </summary>
    [Fact]
    public async Task Billing_with_an_open_siagro_cancellation_and_the_note_cancelled_in_sap_is_refused()
    {
        var s = await BillingScenarioAsync(extra: SiagroCancellation(TaxPlus()));
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        await OpenSiagroCancellationAsync(prior.Key, SapRequestStatus.Succeeded);
        var draft = new RecordingDraft();

        var e = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            s.Billing(s.NewDb(), draft, liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester"));

        Assert.Equal(Unavailable, e.Message);
        Assert.Single(_sapReads);
        Assert.Empty(_fiscal.Asked);
        Assert.Equal(0, draft.Created);
        var stored = await InvoiceAsync(s.DatabaseName, prior.Key);
        Assert.Equal(InvoiceStatus.Confirmed, stored.InvoiceStatus);
        Assert.Null(stored.SapNoteCancelledAt);
    }

    /// <summary>Pedido em aberto com a nota ainda viva no SAP: o pedido sozinho não muda a resposta.</summary>
    [Fact]
    public async Task Billing_with_an_open_siagro_cancellation_and_the_note_live_in_sap_goes_on()
    {
        var s = await BillingScenarioAsync(extra: SiagroCancellation(TaxPlus()));
        var prior = await PriorNoteAsync(s);
        await SapInvoiceAsync(InvoiceEntry, "N");
        await OpenSiagroCancellationAsync(prior.Key, SapRequestStatus.Pending);

        await s.Billing(s.NewDb(), liveCheck: LiveCheck()).ExecuteAsync(s.Invoice(10_000m), "tester");

        Assert.Single(_sapReads);
        Assert.Empty(_fiscal.Asked);
        Assert.Equal(20_000m, (await s.LoadAsync()).InvoicedQuantity);
    }

    [Fact]
    public async Task Closing_the_contract_with_an_open_siagro_cancellation_and_the_note_cancelled_in_sap_is_refused()
    {
        var seed = await CoverageScenarioAsync(SiagroCancellation(TaxPlus()));
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        await OpenSiagroCancellationAsync(invoice.Key, SapRequestStatus.Succeeded);

        var e = await Assert.ThrowsAnyAsync<DefaultException>(() => CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));

        Assert.Equal(Unavailable, e.Message);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
        Assert.Equal(ContractStatus.Approved,
            (await seed.NewDb().Context.SalesContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract45.Key)).Status);
    }

    /// <summary>A conferência que conclui a carga segue sem resposta e anota a carga.</summary>
    [Fact]
    public async Task Closing_the_last_delivery_with_an_open_siagro_cancellation_and_the_note_cancelled_in_sap_proceeds_with_alert()
    {
        var seed = await CoverageScenarioAsync(SiagroCancellation(TaxPlus()));
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await SapInvoiceAsync(InvoiceEntry, "Y");
        await OpenSiagroCancellationAsync(invoice.Key, SapRequestStatus.Succeeded);
        var itemKey = invoice.Items.Single().Key!.Value;

        var result = await Controller(seed.NewDb()).Patch(itemKey, ClosingPatch(1_000m));

        Assert.IsType<NoContentResult>(result);
        var load = await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key);
        Assert.Equal(ShipmentLoadStatus.Completed, load.Status);
        Assert.Equal(UncheckedAlert, load.FiscalAlert);
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
    }

    /// <summary>
    /// O "Cancelar" do próprio documento fica livre da regra: o cancelamento interrompido depois de o SAP cancelar a nota
    /// (NF-e cancelada na SEFAZ, nota cancelada no SAP, documento recusado por um título baixado) é retomado e concluído
    /// pelo usuário depois de resolver o título. No meio, faturar a carga é recusado (sem resposta).
    /// </summary>
    [Fact]
    public async Task Cancel_interrupted_after_sap_cancelled_the_note_is_resumed_and_finished_by_the_user()
    {
        var api = TaxPlus();
        var seed = await CoverageScenarioAsync(SiagroCancellation(api));
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number, configure: i => i.ChaveNFe = AccessKey);
        await SapInvoiceAsync(InvoiceEntry, "N", serial: int.Parse(Number));

        // 1º "Cancelar": o pedido chega ao TaxPlus, que ainda está processando (situação 8): o pedido fica aberto.
        api.Answer(() => api.Document(TaxPlusStatus.CancellationRequested));
        await CancelInvoiceAsync(invoice.Key);
        Assert.Single(api.CancellationRequests);

        // Enquanto isso o título é baixado. Na continuação a SEFAZ cancela e o SAP cancela a nota; o documento é recusado
        // pelo título e fica vivo, com o pedido aberto: o cancelamento foi interrompido depois do SAP.
        var titleKey = Guid.NewGuid();
        var db = seed.NewDb();
        db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = titleKey, Code = "FN000001", CardCode = FiscalCoverageSeed.Customer,
            Direction = FinancialDirection.Receivable, DueDate = new DateTime(2027, 1, 10), NetAmount = 2_000m,
            SettledAmount = 100m, Status = FinancialDocumentStatus.PartiallySettled, Currency = CurrencyType.Brl,
            SalesInvoiceKey = invoice.Key,
        });
        await db.SaveChangesAsync();
        api.Answer(() => api.Document(10));
        var refused = await Assert.ThrowsAnyAsync<DefaultException>(() => CancelInvoiceAsync(invoice.Key));
        Assert.StartsWith(SapSalesInvoiceCancelService.DocumentRefusedPrefix, refused.Message);
        var interrupted = await InvoiceAsync(seed.DatabaseName, invoice.Key);
        Assert.Equal(InvoiceStatus.Confirmed, interrupted.InvoiceStatus);
        Assert.Equal(SapSalesInvoiceCancelService.SapPendingReason, interrupted.NfeStatusReason);
        await MarkSapCancelledAsync(InvoiceEntry);

        // No meio: o contrato não encerra (a nota está cancelada no SAP e o documento é da máquina do cancelamento).
        var closing = await Assert.ThrowsAnyAsync<DefaultException>(() =>
            CloseContract(seed).ExecuteAsync(seed.Contract45.Key, "tester"));
        Assert.Equal(Unavailable, closing.Message);

        // O usuário resolve o título e retoma pelo "Cancelar": a consulta não o recusa, a máquina conclui.
        var fix = seed.NewDb();
        fix.Context.FinancialDocuments.Remove(await fix.Context.FinancialDocuments.SingleAsync(f => f.Key == titleKey));
        await fix.SaveChangesAsync();

        await CancelInvoiceAsync(invoice.Key);

        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(seed.DatabaseName, invoice.Key)).InvoiceStatus);
        Assert.Single(api.CancellationRequests);
    }

    private async Task CancelInvoiceAsync(Guid key)
    {
        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SapSalesInvoiceCancelService>()
            .CancelAsync(key, "Pedido cancelado pelo cliente antes da saída", "tester");
    }

    private async Task MarkSapCancelledAsync(int docEntry)
    {
        (await _sap.SapInvoices.SingleAsync(i => i.DocEntry == docEntry)).Canceled = "Y";
        await _sap.SaveChangesAsync();
    }

    /// <summary>
    /// Falha ao gravar o aviso: a carga sai do rastreio, e a próxima requisição do mesmo $batch (mesmo contexto) não tenta
    /// gravá-la de novo.
    /// </summary>
    [Fact]
    public async Task After_closing_failure_detaches_the_load_so_the_next_save_does_not_write_it()
    {
        var seed = await CoverageScenarioAsync();
        var invoice = await IssuedAsync(seed, InvoiceEntry, Number);
        await InvoicedLoadAsync(seed, 1_000m);
        await CloseDeliveryAsync(seed, invoice.Items.Single().Key!.Value);
        var failOnce = new FailingSave { Remaining = 1 };
        var shared = TestDb.CreateUnitOfWork(seed.DatabaseName, failOnce).Context;

        await new ShipmentLoadsDeliveryClosingCheckService(shared, _clock, LiveCheck()).AfterClosingAsync(seed.Load.Key);

        Assert.False(shared.ChangeTracker.HasChanges());
        await shared.SaveChangesAsync();
        Assert.Null((await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key)).FiscalAlert);
    }

    // ---------- cenários ----------

    /// <summary>Carga com 30 t expedidas (sem emissão antecipada) e o provedor dos escopos da sincronização.</summary>
    private async Task<AdvanceBillingScenario> BillingScenarioAsync(bool coverageEnabled = true, string erp = "SAPB1",
        Action<IServiceCollection>? extra = null)
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: false, coverageEnabled: coverageEnabled, erp: erp);
        await s.ShipAsync(30_000m);
        var db = s.NewDb();
        db.Context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = TaxId });
        await db.SaveChangesAsync();
        BuildProvider(() => s.NewDb().Context, extra);
        return s;
    }

    private async Task<FiscalCoverageSeed> CoverageScenarioAsync(Action<IServiceCollection>? extra = null,
        bool coverageEnabled = true)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var db = seed.NewDb();
        db.Context.Branchs.Add(new Branch { Code = "3", BranchName = "Filial 3", TaxId = TaxId });
        await db.SaveChangesAsync();
        BuildProvider(() => seed.NewDb().Context, extra);
        return seed;
    }

    /// <summary>Os mesmos serviços que os escopos da sincronização usam no container (cancelamento e pendência).</summary>
    private void BuildProvider(Func<AppDbContext> newContext, Action<IServiceCollection>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => newContext());
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddScoped<ShipmentLoadsMovementLogService>();
        services.AddScoped<ShipmentLoadsBalanceHookService>();
        services.AddScoped<SalesShipmentReleasesRecalculateShippedService>();
        services.AddScoped<SalesContractsAllocationDeleteForInvoiceService>();
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddScoped<SalesInvoicesCancelService>();
        services.AddScoped<SalesInvoicesDeleteService>();
        services.AddScoped<SalesInvoicesChangeLogService>();
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<NfeNumberReservationService>(_emission);
        services.AddScoped<SapInvoiceSyncService>(sp => new TestSync(this, sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetService<SapSalesInvoiceCancelService>(),
            sp.GetService<ISapFiscalDocumentSource>(), sp.GetService<SapInvoiceDraftKeyLookup>()));
        services.AddScoped<IFiscalDocumentLiveCheck>(sp =>
            new SapFiscalDocumentLiveCheck(sp.GetRequiredService<AppDbContext>(), sp) { Deadline = _deadline });
        extra?.Invoke(services);
        _provider = services.BuildServiceProvider();
    }

    /// <summary>A consulta num escopo novo do provedor (o mesmo banco do cenário).</summary>
    private IFiscalDocumentLiveCheck LiveCheck() =>
        _provider.CreateScope().ServiceProvider.GetRequiredService<IFiscalDocumentLiveCheck>();

    private SalesContractsCloseService CloseContract(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        return new SalesContractsCloseService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestNotificationOutbox.For(db.Context), TestConfiguration.Empty(),
            NullLogger<SalesContractsCloseService>.Instance, LiveCheck());
    }

    private ShipmentLoadsDeliveryClosingCheckService Closing(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, _clock, LiveCheck());

    /// <summary>Nota anterior da carga, emitida pelo Siagro (esboço efetivado na nota 310026), NF-e 198300 autorizada.</summary>
    /// <param name="inSap">Falso: documento sem nota no SAP (sem esboço nem <c>SapDocEntry</c>).</param>
    private async Task<SalesInvoice> PriorNoteAsync(AdvanceBillingScenario s, bool inSap = true)
    {
        var db = s.NewDb();
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = AdvanceBillingScenario.CardCode, BranchCode = "3", ShipmentLoadKey = s.Load.Key,
            InvoiceNumber = "DS000009", InvoiceType = SalesInvoiceType.Normal, InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceDate = new DateTime(2026, 12, 16), TaxDocumentKind = TaxDocumentKind.Nfe, GrossWeight = 10_000m,
            NetWeight = 10_000m, TruckingCompanyCode = AdvanceBillingScenario.Carrier,
            NfeStatus = NfeStatus.Authorized, NfeAuthorizedAt = Now.AddHours(-2), SapDraftEntry = DraftEntry,
            SapDocEntry = InvoiceEntry, SapDocNum = InvoiceEntry, TaxDocumentNumber = Number, TaxDocumentSeries = "001",
            ChaveNFe = AccessKey,
        };
        if (!inSap)
            (invoice.SapDraftEntry, invoice.SapDocEntry, invoice.SapDocNum) = (null, null, null);
        var item = new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10_000m,
            UnitPrice = AdvanceBillingScenario.Price, SalesContractKey = s.Contract.Key, SalesShipmentReleaseKey = s.Release.Key,
        };
        invoice.AddItem(item);
        db.Context.SalesInvoices.Add(invoice);
        db.Context.SalesContractsAllocations.Add(FiscalCoverageSeed.NewAllocation(item, s.Contract, 10_000m,
            SalesContractAllocationOrigin.Billing));
        await db.SaveChangesAsync();

        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, s.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
        return invoice;
    }

    /// <summary>Documento emitido pelo Siagro na carga e no contrato 45 do cenário da cobertura, NF-e autorizada.</summary>
    private Task<SalesInvoice> IssuedAsync(FiscalCoverageSeed seed, int docEntry, string number,
        DateTime? authorizedAt = null, Action<SalesInvoice>? configure = null) =>
        seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized, (i, _) =>
        {
            i.BranchCode = "3";
            i.SapDraftEntry = docEntry - 1_000;
            i.SapDocEntry = docEntry;
            i.SapDocNum = docEntry;
            i.TaxDocumentNumber = number;
            i.TaxDocumentSeries = "001";
            i.NfeAuthorizedAt = authorizedAt ?? Now.AddHours(-2);
            configure?.Invoke(i);
        });

    private async Task SapInvoiceAsync(int docEntry, string canceled, string? customer = null, int? draftKey = null,
        int? serial = null)
    {
        _sap.SapInvoices.Add(new SapInvoice
        {
            DocEntry = docEntry, DocNum = docEntry, CardCode = customer ?? FiscalCoverageSeed.Customer, BPLId = 3,
            Canceled = canceled, Serial = serial ?? docEntry, SeriesStr = "1", DraftKey = draftKey,
        });
        await _sap.SaveChangesAsync();
    }

    /// <summary>A carga só com o volume faturado: o recálculo a deixa Faturada, à espera da conferência.</summary>
    private static async Task InvoicedLoadAsync(FiscalCoverageSeed seed, decimal total)
    {
        await ChangeLoadAsync(seed, l => l.TotalQuantity = total);
        var db = seed.NewDb();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, seed.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced,
            (await seed.NewDb().Context.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == seed.Load.Key)).Status);
    }

    /// <summary>O que o PATCH da conferência grava: a linha Encerrada e a situação da carga recalculada.</summary>
    private static async Task CloseDeliveryAsync(FiscalCoverageSeed seed, Guid itemKey)
    {
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == itemKey);
        item.DeliveredQuantity = item.Quantity;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(db.Context, seed.Load.Key, excludedInvoiceKeys: null);
        await db.SaveChangesAsync();
    }

    private SalesContractsCloseService ContractClose(AdvanceBillingScenario s)
    {
        var db = s.NewDb();
        return new SalesContractsCloseService(db.Context, new SalesContractsFixedVolumeService(db.Context),
            TestNotificationOutbox.For(db.Context), TestConfiguration.Empty(),
            NullLogger<SalesContractsCloseService>.Instance, LiveCheck());
    }

    /// <summary>O controller da linha como o container o monta: serviços e consulta sobre o MESMO contexto (um escopo).</summary>
    private SalesInvoicesItemsController Controller(UnitOfWork db) =>
        new(null!, new SalesInvoicesItemsGetService(db, NullLogger<SalesInvoicesItemsGetService>.Instance),
            new SalesInvoicesItemsUpdateService(db,
                new FakeItemService(new Dictionary<string, string> { [FiscalCoverageSeed.Product] = "SOJA EM GRAOS" }),
                new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
                TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
                PurchaseDischargeTestServices.Sync(db), NullLogger<SalesInvoicesUpdateService>.Instance),
            null!, new ShipmentLoadsDeliveryClosingCheckService(db.Context, _clock, LiveCheck()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    /// <summary>O PATCH da conferência: entrega encerrada com a quantidade entregue.</summary>
    private static Delta<SalesInvoiceItem> ClosingPatch(decimal delivered)
    {
        var patch = new Delta<SalesInvoiceItem>();
        patch.TrySetPropertyValue(nameof(SalesInvoiceItem.DeliveredQuantity), delivered);
        patch.TrySetPropertyValue(nameof(SalesInvoiceItem.DeliveryStatus), SalesInvoiceDeliveryStatus.Closed);
        return patch;
    }

    private static async Task<SalesInvoiceItem> ItemAsync(FiscalCoverageSeed seed, Guid itemKey) =>
        await seed.NewDb().Context.SalesInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == itemKey);

    private static async Task ChangeItemAsync(FiscalCoverageSeed seed, Guid itemKey, Action<SalesInvoiceItem> change)
    {
        var db = seed.NewDb();
        change(await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == itemKey));
        await db.SaveChangesAsync();
    }

    private static async Task ChangeInvoiceAsync(string databaseName, Guid key, Action<SalesInvoice> change)
    {
        await using var c = new AppDbContext(TestDb.Options(databaseName));
        change(await c.SalesInvoices.SingleAsync(i => i.Key == key));
        await c.SaveChangesAsync();
    }

    /// <summary>Toda gravação falha (banco fora do ar no meio).</summary>
    private sealed class FailingSave : SaveChangesInterceptor
    {
        /// <summary>Quantas gravações ainda falham; nulo = todas.</summary>
        public int? Remaining { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Remaining is null or > 0)
            {
                Remaining--;
                throw new FakeDbException();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static async Task ChangeLoadAsync(FiscalCoverageSeed seed, Action<ShipmentLoad> change)
    {
        var db = seed.NewDb();
        change(await db.Context.ShipmentLoads.SingleAsync(l => l.Key == seed.Load.Key));
        await db.SaveChangesAsync();
    }

    private static async Task<SalesInvoice> InvoiceAsync(string databaseName, Guid key)
    {
        await using var c = new AppDbContext(TestDb.Options(databaseName));
        return await c.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    private sealed record Snapshot(int Invoices, int Allocations, int Movements, int ChangeLogs, string Load);

    private static async Task<Snapshot> SnapshotAsync(AdvanceBillingScenario s)
    {
        await using var c = s.Read();
        var load = await c.ShipmentLoads.AsNoTracking().SingleAsync(l => l.Key == s.Load.Key);
        return new Snapshot(
            await c.SalesInvoices.CountAsync(), await c.SalesContractsAllocations.CountAsync(),
            await c.ShipmentLoadMovements.CountAsync(), await c.ShipmentLoadsChangeLogs.CountAsync(),
            $"{load.Status}|{load.InvoicedQuantity}|{load.UpdatedAt:O}|{load.FiscalAlert}|" +
            Convert.ToBase64String(load.RowVersion ?? []));
    }

    // ---------- cancelamento pelo Siagro (TaxPlus e Service Layer de mentira) ----------

    private Action<IServiceCollection> SiagroCancellation(FakeTaxPlusApiClient api) =>
        services =>
        {
            services.AddSingleton(_sap);
            services.AddSingleton<ITaxPlusApiClient>(api);
            services.AddSingleton<TaxPlusBatchResolver>();
            services.AddScoped<TaxPlusInvoiceProbeBuilder>();
            services.AddScoped<TaxPlusSalesInvoiceLocator>();
            services.AddTransient(_ => new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_TESTE", "manager",
                "senha", false, "SBO_TESTE"));
            services.AddSingleton<ISapServiceLayerClient>(new FakeSapServiceLayerClient());
            services.AddScoped(sp => new SapDocumentRequestLog(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICompanyContext>()));
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<SapSalesInvoiceCancelService>(sp,
                new Func<TimeSpan, CancellationToken, Task>((_, _) => Task.CompletedTask)));
        };

    private static FakeTaxPlusApiClient TaxPlus() =>
        new("93", TaxId, "9313" + InvoiceEntry, InvoiceEntry, AccessKey, Number, FiscalCoverageSeed.Customer);

    // ---------- fakes ----------

    /// <summary>A sincronização com o SAP em memória, contando as leituras do OINV e simulando o banco fora do ar.</summary>
    private sealed class TestSync(FiscalDocumentLiveCheckTests t, AppDbContext context, IServiceScopeFactory scopes,
        SapSalesInvoiceCancelService? siagroCancel, ISapFiscalDocumentSource? fiscal, SapInvoiceDraftKeyLookup? draftKeyLookup)
        : SapInvoiceSyncService(context, t._sap, fiscal ?? t._fiscal, scopes, t._clock,
            NullLogger<SapInvoiceSyncService>.Instance, new FakeCompanyContext(), t._lock, draftKeyLookup: draftKeyLookup,
            siagroCancel: siagroCancel)
    {
        protected override Task<List<SapInvoiceStatus>> ReadSapChunkAsync(int[] docEntries, CancellationToken ct)
        {
            t._sapReads.Add(docEntries);
            if (t._sapFailure is { } failure)
                throw failure;
            return base.ReadSapChunkAsync(docEntries, ct);
        }
    }

    /// <summary>
    /// Add-on de uma chamada por nota (como o TaxPlus): anota cada nota perguntada. A de <see cref="Silent"/> fica sem
    /// resposta porque a API FALHOU nela (vai em <see cref="LastFailedDocEntries"/>); a de <see cref="Unknown"/> a API
    /// respondeu "não encontrada" (fica fora do resultado, mas é resposta); as demais respondem autorizada, com a chave
    /// de <see cref="Keys"/> (sem ela, chave nula) ou cancelada quando em <see cref="Cancelled"/>. <see cref="Hang"/>: a
    /// API não responde até a consulta ser cancelada.
    /// </summary>
    private sealed class CountingFiscal : ISapFiscalDocumentSource
    {
        private readonly List<int> _failed = [];
        public List<int> Asked { get; } = [];
        public HashSet<int> Silent { get; } = [];
        public HashSet<int> Unknown { get; } = [];
        public HashSet<int> Cancelled { get; } = [];
        public Dictionary<int, string> Keys { get; } = [];
        public bool Hang { get; set; }
        /// <summary>Falso = nenhum add-on configurado (a fonte nula do SAPB1).</summary>
        public bool Configured { get; set; } = true;
        public bool IsAvailable => Configured;
        public bool QueriesPerDocument => true;
        public IReadOnlyCollection<int> LastFailedDocEntries => _failed;

        public async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            await AnswerAsync(invoices, ct);

        public async Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
            IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
            (await AnswerAsync(invoices, ct)).ToDictionary(p => p.Key, p => (IReadOnlyList<SapFiscalDocumentInfo>)[p.Value]);

        private async Task<Dictionary<int, SapFiscalDocumentInfo>> AnswerAsync(IReadOnlyCollection<SapInvoiceRef> invoices,
            CancellationToken ct)
        {
            _failed.Clear();
            Asked.AddRange(invoices.Select(r => r.DocEntry));
            if (Hang)
                await Task.Delay(Timeout.Infinite, ct);
            _failed.AddRange(invoices.Select(r => r.DocEntry).Where(Silent.Contains));
            return invoices.Where(r => !Silent.Contains(r.DocEntry) && !Unknown.Contains(r.DocEntry))
                .ToDictionary(r => r.DocEntry, r => Cancelled.Contains(r.DocEntry)
                    ? new SapFiscalDocumentInfo(r.DocEntry, Keys.GetValueOrDefault(r.DocEntry), false, true, null)
                    : new SapFiscalDocumentInfo(r.DocEntry, Keys.GetValueOrDefault(r.DocEntry), true, false, null));
        }
    }

    private sealed class RecordingDraft : ISalesInvoiceErpDraft
    {
        public int Created { get; private set; }

        public Task CreateAsync(SalesInvoice invoice, string userName)
        {
            Created++;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;

        public Task CompensateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
    }

    private sealed class FakeDbException() : DbException("SAP fora do ar (simulado)");
}
