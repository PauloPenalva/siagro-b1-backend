using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Nfe;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Web.Actions.Nfe;
using SiagroB1.Web.Extensions;
using SiagroB1.Web.Functions.SalesInvoices;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Transmitir NF-e" em SAPB1 (GAC-1226 parte B, B11): efetiva o esboço em nota no SAP, acha a nota pela referência
/// (a efetivação responde 204 sem corpo) e grava número/série. Uma efetivação a mais é uma NF-e a mais: todo
/// resultado incerto é resolvido procurando a nota ANTES de efetivar de novo.
/// </summary>
public class SapSalesInvoiceIssueServiceTests : IDisposable
{
    private const int DraftEntry = SapDraftBillingScenario.DraftEntry;
    private const int InvoiceEntry = 310026;
    private const string Unconfirmed = "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de transmitir de novo.";
    private const string Refusal = "O SAP recusou: -10 - Quantidade insuficiente no depósito 02";

    /// <summary>Agora: 27/11/2026 10h em Brasília. O documento é gravado no mesmo fuso (o do relógio).</summary>
    private static readonly DateTime Today = new(2026, 11, 27, 9, 30, 0);

    private readonly SapDraftBillingScenario _s = new();
    private readonly FakeNfeNumberReservationService _lock = new();

    public void Dispose() => _s.Dispose();

    private static SapDocumentResult SapInvoice() =>
        new(InvoiceEntry, InvoiceEntry, SapDraftBillingScenario.Total, 198233, "1", []);

    /// <summary>Relógio fixo cujo fuso local é Brasília: o teste não depende do fuso da máquina.</summary>
    private sealed class BrasiliaClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 27, 13, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => NfeIssueInputAssembler.BrasiliaZone;
    }

    private SapSalesInvoiceIssueService Service(IUnitOfWork? db = null, string erp = "SAPB1") =>
        new(db ?? _s.Db, TaxTestServices.IssuanceGate(_s.Db, erp), _s.Sap, _s.Log, new BrasiliaClock(),
            NullLogger<SapSalesInvoiceIssueService>.Instance, _lock, _s.DraftKeyLookup);

    /// <summary>
    /// Documento Confirmado do Faturar em filial ligada: esboço 131416, data de hoje, e o pedido que criou o esboço
    /// (é dele que sai a referência para achar a nota).
    /// </summary>
    private async Task<SalesInvoice> ConfirmedAsync(bool linkedBranch = true, Action<SalesInvoice>? adjust = null,
        bool withDraftRequest = true)
    {
        await _s.SeedAsync(linkedBranch);
        var invoice = _s.Invoice();
        invoice.InvoiceStatus = InvoiceStatus.Confirmed;
        invoice.InvoiceDate = Today;
        invoice.SapDraftEntry = DraftEntry;
        adjust?.Invoke(invoice);
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();

        // O esboço do Faturar existe aberto no SAP (o Transmitir lê a situação antes de efetivar).
        if (invoice.SapDraftEntry is { } open)
            _s.Sap.SeedOpenDraft(open);

        if (withDraftRequest && invoice.SapDraftEntry is { } draft)
        {
            var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, "A1B2C3D4E5F6", "tester");
            await _s.Log.CloseAsync(request, SapRequestStatus.Succeeded, draftEntry: draft);
        }

        return invoice;
    }

    private async Task<SalesInvoice> ReloadAsync(Guid key)
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);
    }

    /// <summary>
    /// Regrava as datas dos pedidos de efetivação como se tivessem sido gravados há <paramref name="age"/>, na hora local
    /// do relógio do teste (o registro grava DateTime.Now; o serviço compara com o relógio injetado).
    /// </summary>
    private async Task AgeConversionsAsync(TimeSpan age)
    {
        var at = new BrasiliaClock().GetLocalNow().DateTime - age;
        await using var other = new SiagroB1.Infra.Context.AppDbContext(TestDb.Options(_s.DatabaseName));
        foreach (var row in await other.SapDocumentRequests.Where(r => r.Operation == SapRequestOperation.ConvertDraft).ToListAsync())
        {
            row.CreatedAt = at;
            row.UpdatedAt = row.UpdatedAt is null ? null : at;
        }
        await other.SaveChangesAsync();
    }

    private async Task<List<SapDocumentRequest>> ConversionsAsync() =>
        (await _s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.ConvertDraft).ToList();

    [Fact]
    public async Task Transmitting_converts_the_draft_and_stores_number_and_series()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice();

        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([DraftEntry], _s.Sap.ConvertedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(InvoiceEntry, saved.SapDocNum);
        Assert.Equal(DraftEntry, saved.SapDraftEntry);
        // Mesmo formato do vínculo com a NF do SAP (SapTaxDocumentFormat): a trava de duplicidade compara texto.
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);

        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, outcome.InvoiceStatus);
        Assert.Equal("Nota enviada ao SAP. Aguardando autorização.", outcome.Reason);

        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal("A1B2C3D4E5F6", request.Reference);
        Assert.Equal(InvoiceEntry, request.SapDocEntry);
        Assert.Equal(DraftEntry, request.SapDraftEntry);
        Assert.Equal(0, _lock.LocksHeld);
    }

    [Fact]
    public async Task Sap_refusal_keeps_the_document_confirmed_with_the_draft()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Refusal, e.Message);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(DraftEntry, saved.SapDraftEntry);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);

        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal(Refusal, request.LastError);
    }

    [Fact]
    public async Task Retry_after_a_refusal_converts_once_the_problem_is_fixed()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        _s.Sap.FailConvertWith = null;
        _s.Sap.InvoiceAfterConvert = SapInvoice();
        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([DraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal([SapRequestStatus.Failed, SapRequestStatus.Succeeded], (await ConversionsAsync()).Select(r => r.Status));
    }

    [Fact]
    public async Task Second_transmit_after_an_unknown_result_adopts_the_invoice_without_converting_again()
    {
        var invoice = await ConfirmedAsync();
        // O SAP efetivou, mas a resposta se perdeu.
        _s.Sap.InvoiceAfterConvert = SapInvoice();
        _s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(SapRequestStatus.Unknown, Assert.Single(await ConversionsAsync()).Status);

        _s.Sap.ConvertThenFailWith = null;
        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        // O pedido da adoção é o próprio pedido incerto, agora fechado com a nota.
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(InvoiceEntry, request.SapDocEntry);
    }

    [Fact]
    public async Task Unknown_result_without_an_invoice_in_sap_converts_on_the_next_attempt()
    {
        var invoice = await ConfirmedAsync();
        // Timeout antes de chegar ao SAP: nada foi efetivado.
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        _s.Sap.FailConvertWith = null;
        _s.Sap.InvoiceAfterConvert = SapInvoice();
        // O esboço continua ABERTO no SAP, e o pedido incerto já passou do tempo mínimo: a efetivação não aconteceu.
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        await AgeConversionsAsync(SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1));
        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([DraftEntry], _s.Sap.ConvertedDrafts);
        // Uma busca antes de efetivar (o pedido anterior era incerto) e outra depois.
        Assert.Equal(2, _s.Sap.InvoiceLookups);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal([SapRequestStatus.Unknown, SapRequestStatus.Succeeded], (await ConversionsAsync()).Select(r => r.Status));
    }

    [Fact]
    public async Task Unknown_result_without_invoice_nor_open_draft_does_not_convert_again()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        // Nem nota nem esboço aberto, pedido recente: o SAP pode estar atrasado ou ainda efetivando.
        _s.Sap.FailConvertWith = null;
        await AgeConversionsAsync(TimeSpan.FromMinutes(1));
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Single(await ConversionsAsync());
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Settled_unknown_result_without_invoice_nor_open_draft_asks_to_reverse_and_confirm_again()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        // Passado o tempo mínimo e sem nota, não efetivou; mas o esboço sumiu do SAP: não há o que efetivar.
        _s.Sap.FailConvertWith = null;
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.NotFound;
        await AgeConversionsAsync(SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1));
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Single(await ConversionsAsync());
    }

    [Fact]
    public async Task Recent_unknown_result_with_the_draft_still_open_does_not_convert_again()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        // Esboço aberto, mas o pedido incerto é de 1 minuto atrás: o SaveDraftToDocument pode ainda estar rodando.
        _s.Sap.FailConvertWith = null;
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        await AgeConversionsAsync(TimeSpan.FromMinutes(1));
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Single(await ConversionsAsync());
    }

    [Fact]
    public async Task Lookup_failure_after_an_unknown_result_does_not_convert()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        _s.Sap.FailConvertWith = null;
        _s.Sap.FailFindInvoiceWith = new SapResultUnknownException("SAP fora do ar");
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Single(await ConversionsAsync());
    }

    [Fact]
    public async Task Invoice_not_found_right_after_converting_leaves_the_request_unknown_and_is_adopted_next_time()
    {
        var invoice = await ConfirmedAsync();
        // Efetivou, mas a busca logo depois não acha (atraso do SAP).
        _s.Sap.FailFindInvoiceWith = new SapResultUnknownException("timeout na busca");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Equal([DraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(SapRequestStatus.Unknown, Assert.Single(await ConversionsAsync()).Status);

        _s.Sap.FailFindInvoiceWith = null;
        _s.Sap.InvoiceByReference = SapInvoice();
        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Save_failure_after_converting_is_adopted_on_the_next_attempt_without_converting_again()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(new FailingSaveUnitOfWork(_s.Db)).IssueAsync(invoice.Key, "tester", null));

        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
        var pending = Assert.Single(await ConversionsAsync());
        Assert.NotEqual(SapRequestStatus.Succeeded, pending.Status);

        // Nova requisição (o ChangeTracker foi limpo pelo ReloadAsync).
        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Single(_s.Sap.ConvertedDrafts);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await ConversionsAsync()).Status);
    }

    [Theory]
    [InlineData(NfeStatus.Processing)]
    [InlineData(NfeStatus.Authorized)]
    [InlineData(NfeStatus.Rejected)]
    [InlineData(NfeStatus.Cancelled)]
    public async Task Transmit_is_refused_once_the_sap_invoice_exists(NfeStatus status)
    {
        var invoice = await ConfirmedAsync(adjust: i =>
        {
            i.SapDocEntry = InvoiceEntry;
            i.NfeStatus = status;
        });

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("A nota fiscal deste documento já existe no SAP.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Second_transmit_after_success_is_refused_without_calling_sap()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice();
        await Service().IssueAsync(invoice.Key, "tester", null);
        _s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("A nota fiscal deste documento já existe no SAP.", e.Message);
        Assert.Single(_s.Sap.ConvertedDrafts);
        Assert.Equal(1, _s.Sap.InvoiceLookups);
    }

    [Fact]
    public async Task Concurrent_transmit_of_the_same_document_is_refused_by_the_emission_lock()
    {
        var invoice = await ConfirmedAsync();
        _lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("A emissão deste documento já está em andamento. Aguarde e consulte a situação.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Document_dated_yesterday_is_refused_with_the_sapb1_message()
    {
        var invoice = await ConfirmedAsync(adjust: i => i.InvoiceDate = Today.AddDays(-1));

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        // Em SAPB1 o Siagro não recalcula impostos: o texto do STANDALONE ("salve (os impostos são recalculados)") mentia.
        Assert.Equal(
            "A data do documento (26/11/2026) precisa ser a de hoje para transmitir a NF-e: estorne a confirmação, altere a data e confirme de novo.",
            e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Yesterdays_document_with_an_unknown_conversion_whose_invoice_exists_is_adopted()
    {
        // F8: a nota da tentativa de ontem existe no SAP; mandar estornar seria pedir uma segunda nota.
        var invoice = await ConfirmedAsync(adjust: i => i.InvoiceDate = Today.AddDays(-1));
        var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, "A1B2C3D4E5F6", "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Unknown, DraftEntry, error: "timeout");
        _s.Sap.InvoiceByReference = SapInvoice();

        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await ConversionsAsync()).Status);
    }

    [Fact]
    public async Task Yesterdays_document_without_a_previous_invoice_is_still_refused_before_converting()
    {
        var invoice = await ConfirmedAsync(adjust: i => i.InvoiceDate = Today.AddDays(-1));
        var request = await _s.Log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, "A1B2C3D4E5F6", "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Failed, DraftEntry, error: "recusa");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.StartsWith("A data do documento (26/11/2026) precisa ser a de hoje", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Document_with_a_manually_informed_tax_document_and_no_draft_is_not_transmitted()
    {
        // F1 (R18): faturado antes de ligar a filial, ou "Informar Nota Fiscal" no Pendente.
        var invoice = await ConfirmedAsync(adjust: i =>
        {
            i.SapDraftEntry = null;
            i.TaxDocumentNumber = "4512";
            i.TaxDocumentSeries = "1";
        });

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Este documento tem nota fiscal informada à mão e não é transmitido pelo Siagro.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal("4512", (await ReloadAsync(invoice.Key)).TaxDocumentNumber);
    }

    [Fact]
    public async Task Invoice_whose_total_differs_is_stored_with_a_pendency()
    {
        // F4: a nota existe no SAP — grava, mas marca para conferir.
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice() with { DocTotal = SapDraftBillingScenario.Total + 7.5m };

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(
            $"O total da nota no SAP ({SapDraftBillingScenario.Total + 7.5m:C2}) difere do total do documento ({SapDraftBillingScenario.Total:C2}): confira a nota no SAP.",
            saved.SapCancelPendingReason);
        Assert.NotNull(saved.SapCancelDetectedAt);
    }

    /// <summary>Rodada 3 (P1): 40.000 kg tolera R$ 0,05 de arredondamento do preço no SAP; 0,04 não vira pendência.</summary>
    [Fact]
    public async Task Invoice_total_within_the_rounding_tolerance_of_the_quantity_sets_no_pendency()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice() with { DocTotal = SapDraftBillingScenario.Total + 0.04m };

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
    }

    [Fact]
    public async Task Invoice_total_within_one_cent_sets_no_pendency()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.InvoiceAfterConvert = SapInvoice() with { DocTotal = SapDraftBillingScenario.Total + 0.01m };

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.False((await ReloadAsync(invoice.Key)).SapCancelPending);
    }

    [Fact]
    public async Task Closed_stock_period_is_refused()
    {
        var invoice = await ConfirmedAsync(adjust: i => i.Items.Single().MovesFiscalInventory = true);
        _s.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
        {
            BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed,
        });
        await _s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.StartsWith("O estoque fiscal de 11/2026 da filial 01 está fechado.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Draft_without_its_creation_request_is_refused_before_calling_sap()
    {
        var invoice = await ConfirmedAsync(withDraftRequest: false);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.", e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        Assert.Empty(await ConversionsAsync());
    }

    public enum Precondition { Pending, KindOther, NoDraft, BranchOff }

    [Theory]
    [InlineData(Precondition.Pending, "Só documento Confirmado pode ter a NF-e transmitida: confirme o documento antes.")]
    [InlineData(Precondition.KindOther, "Documento do tipo Outro não é transmitido como NF-e.")]
    [InlineData(Precondition.NoDraft, "Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.")]
    [InlineData(Precondition.BranchOff, "A filial 01 não emite NF-e pelo Siagro.")]
    public async Task Preconditions_are_refused_before_calling_sap(Precondition precondition, string message)
    {
        var invoice = await ConfirmedAsync(linkedBranch: precondition != Precondition.BranchOff, adjust: i =>
        {
            switch (precondition)
            {
                case Precondition.Pending: i.InvoiceStatus = InvoiceStatus.Pending; break;
                case Precondition.KindOther: i.TaxDocumentKind = TaxDocumentKind.Other; break;
                case Precondition.NoDraft: i.SapDraftEntry = null; break;
            }
        });

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(message, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.InvoiceLookups);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Unknown_document_is_not_found()
    {
        await _s.SeedAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Service().IssueAsync(Guid.NewGuid(), "tester", null));
    }

    [Fact]
    public void Sap_issuer_does_not_require_a_series_and_the_standalone_one_does()
    {
        Assert.False(Service().RequiresSeries);
        Assert.True(new SefazSalesInvoiceNfeIssuer(null!).RequiresSeries);
    }

    [Fact]
    public async Task Standalone_adapter_delegates_with_the_series()
    {
        var scenario = await NfeTestSeed.SeedAsync(InvoiceStatus.Confirmed);
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(key => FakeNfeSefazClient.Authorized(key));
        var reservation = new FakeNfeNumberReservationService();
        var config = NfeTestSeed.Config("STANDALONE");
        var options = new NfeOptions(config);
        var inner = new SalesInvoicesNfeIssueService(
            scenario.Db, new TaxCalculationGate(scenario.Db, config), new NfeReadinessValidator(scenario.Db, options),
            new BranchNfeSettingsService(scenario.Db, options, sefaz), reservation, sefaz,
            new SalesInvoiceNfeResultHandler(scenario.Db, new RecordingConfirmService(scenario.Db),
                NullLogger<SalesInvoiceNfeResultHandler>.Instance),
            options, NullLogger<SalesInvoicesNfeIssueService>.Instance, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone);

        var outcome = await new SefazSalesInvoiceNfeIssuer(inner).IssueAsync(scenario.InvoiceKey, "tester", 300);

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal([300], reservation.ReservedSeries);
    }

    [Fact]
    public void Each_mode_registers_its_issuer()
    {
        var standalone = new ServiceCollection().AddStandAloneServices();
        Assert.Equal(typeof(SefazSalesInvoiceNfeIssuer),
            standalone.Single(d => d.ServiceType == typeof(ISalesInvoiceNfeIssuer)).ImplementationType);
    }

    private static SalesInvoicesIssueNfeController Controller(ISalesInvoiceNfeIssuer issuer) => new(issuer)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    [Fact]
    public async Task Controller_requires_the_series_only_when_the_issuer_uses_it()
    {
        var key = Guid.NewGuid();
        var standalone = new RecordingIssuer(requiresSeries: true);
        var sapB1 = new RecordingIssuer(requiresSeries: false);

        var refused = await Controller(standalone).PostAsync(new ODataActionParameters { ["Key"] = key });
        var accepted = await Controller(sapB1).PostAsync(new ODataActionParameters { ["Key"] = key });
        var withSeries = await Controller(standalone).PostAsync(new ODataActionParameters { ["Key"] = key, ["Series"] = 300 });

        Assert.Equal("Parâmetros obrigatórios: Key, Series.", Assert.IsType<BadRequestODataResult>(refused).Error.Message);
        Assert.IsType<OkObjectResult>(accepted);
        Assert.Equal([(key, (int?)null)], sapB1.Calls);
        Assert.IsType<OkObjectResult>(withSeries);
        Assert.Equal([(key, (int?)300)], standalone.Calls);
    }

    [Fact]
    public async Task Controller_without_key_is_refused()
    {
        var issuer = new RecordingIssuer(requiresSeries: false);

        var result = await Controller(issuer).PostAsync(new ODataActionParameters());

        Assert.IsType<BadRequestODataResult>(result);
        Assert.Empty(issuer.Calls);
    }

    private sealed class RecordingIssuer(bool requiresSeries) : ISalesInvoiceNfeIssuer
    {
        public List<(Guid Key, int? Series)> Calls { get; } = [];
        public bool RequiresSeries => requiresSeries;

        public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series)
        {
            Calls.Add((key, series));
            return Task.FromResult(new NfeIssueOutcomeDto { NfeStatus = NfeStatus.Processing });
        }
    }

    [Fact]
    public async Task Last_error_is_the_refusal_of_the_most_recent_request()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Refusal, await _s.Log.LastErrorAsync(invoice.Key));
    }

    [Fact]
    public async Task Last_error_is_empty_after_a_success_and_without_requests()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new DefaultException(Refusal);
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));
        _s.Sap.FailConvertWith = null;
        _s.Sap.InvoiceAfterConvert = SapInvoice();
        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal(string.Empty, await _s.Log.LastErrorAsync(invoice.Key));
        Assert.Equal(string.Empty, await _s.Log.LastErrorAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Last_error_of_an_unknown_request_without_text_is_generic()
    {
        await _s.SeedAsync();
        var key = Guid.NewGuid();
        var request = await _s.Log.OpenAsync(key, SapRequestOperation.ConvertDraft, "A1B2C3D4E5F6", "tester");
        await _s.Log.CloseAsync(request, SapRequestStatus.Unknown);

        Assert.Equal(SapDocumentRequestLog.UnknownWithoutErrorMessage, await _s.Log.LastErrorAsync(key));
    }

    [Fact]
    public async Task Last_error_function_answers_empty_in_standalone()
    {
        var result = await new SalesInvoicesSapLastErrorController().GetAsync(Guid.NewGuid());

        Assert.Equal(string.Empty, Assert.IsType<OkObjectResult>(result).Value);
    }

    /// <summary>SaveChanges que falha uma vez: a queda entre a resposta do SAP e a gravação no Siagro.</summary>
    private sealed class FailingSaveUnitOfWork(IUnitOfWork inner) : IUnitOfWork
    {
        public SiagroB1.Infra.Context.AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();
        public Task SaveChangesAsync() => throw new DbUpdateException("Falha simulada ao gravar o documento.");
    }

    // ---------- P5 / R24: nunca efetivar esboço que não esteja comprovadamente aberto; nota pelo draftKey ----------
    // Conferido na base de teste em 27/11/2026: o SaveDraftToDocument sobre esboço já efetivado responde 204 e cria a
    // SEGUNDA nota (mesmo draftKey). O SAP não recusa.

    private const string ClosedOutside = "O esboço deste documento foi fechado no SAP fora do Siagro: localize a nota no SAP.";
    private const string NoDraft = "Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.";

    /// <summary>Banco do SAP com a nota 310026 nascida do esboço 131416 (filial "01" = BPLId 1).</summary>
    private async Task<SiagroB1.Infra.Context.SapErpDbContext> SapWithInvoiceByDraftKeyAsync(decimal? total = null)
    {
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, InvoiceEntry, DraftEntry, 1, total ?? SapDraftBillingScenario.Total);
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);
        return sap;
    }

    [Fact]
    public async Task First_transmit_of_a_draft_closed_in_sap_adopts_the_invoice_found_by_draft_key()
    {
        var invoice = await ConfirmedAsync();
        using var sap = await SapWithInvoiceByDraftKeyAsync();
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.Closed;

        var outcome = await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(InvoiceEntry, request.SapDocEntry);
    }

    [Fact]
    public async Task Invoice_found_by_draft_key_is_adopted_before_reading_the_draft_state()
    {
        var invoice = await ConfirmedAsync();
        using var sap = await SapWithInvoiceByDraftKeyAsync();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Draft_closed_in_sap_without_any_invoice_is_refused_without_converting()
    {
        var invoice = await ConfirmedAsync();
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb());
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.Closed;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(ClosedOutside, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
        Assert.Null((await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Draft_closed_in_sap_whose_invoice_is_found_by_reference_is_adopted_without_converting()
    {
        // Sem a leitura do draftKey (dependência ausente): a referência ainda acha a nota do esboço fechado.
        var invoice = await ConfirmedAsync();
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.Closed;
        _s.Sap.InvoiceByReference = SapInvoice();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Draft_closed_without_the_draft_key_lookup_and_without_invoice_is_still_refused()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.Closed;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(ClosedOutside, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Draft_that_no_longer_exists_is_refused_without_converting()
    {
        var invoice = await ConfirmedAsync();
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb());
        _s.Sap.DraftStates[DraftEntry] = SapDraftState.NotFound;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(NoDraft, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Open_draft_without_invoice_by_draft_key_is_converted_once()
    {
        var invoice = await ConfirmedAsync();
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(SapDraftKeyTestSupport.CreateSapDb());
        _s.Sap.InvoiceAfterConvert = SapInvoice();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Equal([DraftEntry], _s.Sap.ConvertedDrafts);
        Assert.Equal(1, _s.Sap.DraftStateLookups);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
    }

    [Fact]
    public async Task Draft_state_lookup_failure_is_refused_without_converting()
    {
        var invoice = await ConfirmedAsync();
        _s.Sap.FailDraftStateWith = new HttpRequestException("SAP fora do ar");

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
    }

    [Fact]
    public async Task Draft_key_lookup_failure_is_refused_without_converting()
    {
        var invoice = await ConfirmedAsync();
        _s.DraftKeyLookup = new SapDraftKeyTestSupport.FailingDraftKeyLookup(new InvalidOperationException("SQL fora do ar"));

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal(Unconfirmed, e.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(0, _s.Sap.DraftStateLookups);
    }

    [Fact]
    public async Task Unknown_previous_attempt_whose_invoice_is_found_only_by_draft_key_is_adopted()
    {
        // A efetivação incerta aconteceu, mas o Comments da nota foi editado no SAP: a referência não acha nada.
        var invoice = await ConfirmedAsync();
        _s.Sap.FailConvertWith = new SapResultUnknownException("timeout");
        await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));
        _s.Sap.FailConvertWith = null;
        await AgeConversionsAsync(TimeSpan.FromMinutes(1));
        using var sap = await SapWithInvoiceByDraftKeyAsync();

        await Service().IssueAsync(invoice.Key, "tester", null);

        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Equal(InvoiceEntry, (await ReloadAsync(invoice.Key)).SapDocEntry);
        // O pedido da adoção é o próprio pedido incerto.
        var request = Assert.Single(await ConversionsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
    }

    [Fact]
    public async Task Adoption_by_transmit_clears_the_draft_pendency()
    {
        var invoice = await ConfirmedAsync(adjust: i =>
        {
            i.SapCancelPending = true;
            i.SapCancelPendingReason = SapInvoiceSyncService.DraftClosedOutsideMessage;
            i.SapCancelDetectedAt = Today;
        });
        using var sap = await SapWithInvoiceByDraftKeyAsync();

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
        Assert.Null(saved.SapCancelPendingReason);
        Assert.Null(saved.SapCancelDetectedAt);
    }

    [Fact]
    public async Task Adoption_by_transmit_replaces_the_draft_pendency_with_the_total_mismatch()
    {
        var invoice = await ConfirmedAsync(adjust: i =>
        {
            i.SapCancelPending = true;
            i.SapCancelPendingReason = SapInvoiceSyncService.VanishedDraftMessage;
        });
        using var sap = await SapWithInvoiceByDraftKeyAsync(total: SapDraftBillingScenario.Total + 5m);

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(SapSalesInvoiceIssueService.TotalMismatchMessage(SapDraftBillingScenario.Total + 5m,
            SapDraftBillingScenario.Total), saved.SapCancelPendingReason);
    }

    [Fact]
    public async Task Transmit_adopting_with_two_live_invoices_of_the_draft_marks_the_duplicate_pendency()
    {
        var invoice = await ConfirmedAsync();
        using var sap = await SapWithInvoiceByDraftKeyAsync();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, InvoiceEntry + 1, DraftEntry, 1, SapDraftBillingScenario.Total + 5m,
            serial: 198234);

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry + 1, saved.SapDocEntry);
        Assert.True(saved.SapCancelPending);
        // Diz qual NF o Siagro adotou (a mais nova) e qual cancelar: cancelar a adotada cancelaria o documento.
        Assert.Equal(
            "Há mais de uma nota no SAP para o esboço 131416: o Siagro ficou com a NF 000198234; cancele no SAP a(s) outra(s): NF 000198233.",
            saved.SapCancelPendingReason);
        Assert.Empty(_s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Adopted_invoice_without_a_total_in_sap_skips_the_total_check()
    {
        var invoice = await ConfirmedAsync();
        var sap = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sap, InvoiceEntry, DraftEntry, 1, total: null);
        _s.DraftKeyLookup = new SapInvoiceDraftKeyLookup(sap);

        await Service().IssueAsync(invoice.Key, "tester", null);

        var saved = await ReloadAsync(invoice.Key);
        Assert.Equal(InvoiceEntry, saved.SapDocEntry);
        Assert.False(saved.SapCancelPending);
        await sap.DisposeAsync();
    }

    /// <summary>GAC-1226 §6.4: devolução com a nota do cliente informada não transmite; o SAP nem é chamado.</summary>
    [Fact]
    public async Task Return_with_the_customer_note_informed_is_refused_before_any_sap_call()
    {
        var invoice = await ConfirmedAsync(adjust: i =>
        {
            i.InvoiceType = SalesInvoiceType.Return;
            i.IsNfeReturn = true;
            i.TaxDocumentIssuedByThirdParty = true;
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service().IssueAsync(invoice.Key, "tester", null));

        Assert.Equal("Esta devolução já tem a nota do cliente informada.", ex.Message);
        Assert.Empty(_s.Sap.ConvertedDrafts);
        Assert.Empty(await ConversionsAsync());
    }
}
