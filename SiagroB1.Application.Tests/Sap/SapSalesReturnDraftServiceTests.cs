using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using Recorder = SiagroB1.Application.Tests.ShipmentLoads.SapDraftBillingScenario.RecordingUnitOfWork;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Esboço da nota de crédito na confirmação da devolução em SAPB1 (GAC-1226 fatia 2, spec §7.1): nasce em toda
/// confirmação de devolução marcada para nota (recusa de carga, substituta da reabertura, "Confirmar" da tela),
/// imediatamente antes do commit do dono da transação; falha do SAP desfaz a operação inteira e apaga os esboços já
/// criados nela; cancelar a devolução apaga o esboço; STANDALONE nunca chama o ERP.
/// </summary>
/// <remarks>
/// O InMemory não desfaz nada no rollback: a atomicidade é provada pelo protocolo da transação (Begin/Commit/Rollback)
/// e pelos esboços compensados no SAP de mentira.
/// </remarks>
public sealed class SapSalesReturnDraftServiceTests : IDisposable
{
    private const int FirstDraftEntry = 131500;
    private const int SaleDocEntry = 500;
    private const decimal Price = 2m; // preço da venda do NfeTestSeed

    private NfeLoadRefusalScenario _s = null!;
    private readonly FakeSapServiceLayerClient _sap = new();
    private ServiceProvider _scopes = null!;
    private SapDocumentRequestLog _log = null!;
    private SapErpDbContext _sapErp = null!;
    private int _nextEntry = FirstDraftEntry;

    public void Dispose()
    {
        _scopes?.Dispose();
        _sapErp?.Dispose();
    }

    private async Task SeedAsync(int documents = 1, bool sapLines = true)
    {
        _s = await NfeLoadRefusalTestSeed.SeedAsync(documents);
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(_s, _s.SaleKeys.ToArray());

        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_s.DatabaseName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        _scopes = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_scopes.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());

        _sapErp = new SapErpDbContext(new DbContextOptionsBuilder<SapErpDbContext>()
            .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);
        if (sapLines)
        {
            for (var i = 0; i < documents; i++)
                _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
                {
                    DocEntry = SaleDocEntry + i, LineNum = 0, ItemCode = "SOJA", Quantity = 30_000m, Price = Price,
                });
            await _sapErp.SaveChangesAsync();
        }

        // Um DocEntry por esboço; o total do SAP é o da devolução (o SAP copia o preço da nota de saída).
        _sap.DraftFactory = d => new SapDocumentResult(_nextEntry++, null, d.DocumentLines.Sum(l => l.Quantity) * Price,
            null, null, d.DocumentLines.Select(_ => new SapDocumentLineResult("RTS-0001", "1202")).ToList());
    }

    private SapSalesInvoiceDraftService DraftService(IUnitOfWork db, string erp = "SAPB1") =>
        new(db, TaxTestServices.IssuanceGate(_s.Db, erp), _sap, _log, NullLogger<SapSalesInvoiceDraftService>.Instance,
            sapErp: _sapErp);

    private RefusalRequest Request(decimal quantity, RefusalDestination destination = RefusalDestination.Rebilling,
        string? warehouse = null) =>
        new(_s.Load.Key, _s.SaleKeys.Select(k => new RefusalLine(k, quantity)).ToList(), destination, warehouse,
            "Recusado por umidade");

    private Task<List<SalesInvoice>> ReturnsAsync()
    {
        _s.Db.Context.ChangeTracker.Clear();
        return _s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return).OrderBy(i => i.InvoiceNumber).ToListAsync();
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var context = new AppDbContext(TestDb.Options(_s.DatabaseName));
        return await context.SapDocumentRequests.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<int> SaleUsageAsync() =>
        (await _s.Db.Context.SalesInvoicesItems.AsNoTracking().FirstAsync(i => i.SalesInvoiceKey == _s.SaleKeys[0]))
        .UsageCode!.Value;

    // ---------------------------------------------------------------- recusa de carga

    [Fact]
    public async Task Refusal_in_sapb1_creates_the_based_credit_memo_draft_right_before_the_commit()
    {
        await SeedAsync();
        var recorder = new Recorder(_s.Db);
        var saleUsage = await SaleUsageAsync();

        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
            .ExecuteAsync(Request(10_000m), "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        var returned = Assert.Single(await ReturnsAsync());
        Assert.Equal(FirstDraftEntry, returned.SapDraftEntry);
        Assert.Null(returned.SapDocEntry);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Equal("1202", returned.Items.Single().Cfop);

        var draft = Assert.Single(_sap.CreatedDrafts);
        Assert.Equal("oCreditNotes", draft.DocObjectCode);
        Assert.Equal(44, draft.SequenceCode);
        Assert.Equal(1, draft.BPL_IDAssignedToInvoice);
        Assert.Equal(SapDraftLine.Based(13, SaleDocEntry, 0, 10_000m, "02", saleUsage), Assert.Single(draft.DocumentLines));

        var request = Assert.Single(await RequestsAsync());
        Assert.Equal(SapRequestDocumentType.SalesReturn, request.DocumentType);
        Assert.Equal(SapRequestOperation.CreateDraft, request.Operation);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(FirstDraftEntry, request.SapDraftEntry);
        Assert.Equal(returned.Key, request.DocumentKey);
        Assert.StartsWith($"SIAGRO {request.Reference} DOC {returned.InvoiceNumber} CARGA CG000001 Recusa da carga CG000001.",
            draft.Comments);
        Assert.EndsWith("Motivo: Recusado por umidade", draft.Comments);
    }

    [Fact]
    public async Task Refusal_of_two_documents_creates_one_draft_per_return()
    {
        await SeedAsync(documents: 2);
        var recorder = new Recorder(_s.Db);

        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
            .ExecuteAsync(Request(10_000m), "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        var returns = await ReturnsAsync();
        Assert.Equal(2, returns.Count);
        Assert.Equal([FirstDraftEntry, FirstDraftEntry + 1], returns.Select(r => r.SapDraftEntry!.Value).Order());
        Assert.Equal([SaleDocEntry, SaleDocEntry + 1],
            _sap.CreatedCreditMemoDrafts.Select(d => d.DocumentLines.Single().BaseEntry!.Value).Order());
        Assert.All(await RequestsAsync(), r => Assert.Equal(SapRequestDocumentType.SalesReturn, r.DocumentType));
    }

    [Fact]
    public async Task Sap_refusing_the_second_draft_undoes_the_whole_refusal_and_deletes_the_first()
    {
        await SeedAsync(documents: 2);
        var recorder = new Recorder(_s.Db);
        _sap.FailCreateWith = new InvalidOperationException("SAP recusou: período fechado.");
        _sap.FailCreateOnAttempt = 2;

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
                .ExecuteAsync(Request(10_000m), "tester"));

        Assert.Equal("SAP recusou: período fechado.", e.Message);
        Assert.Equal(["Begin", "Rollback"], recorder.Log);
        Assert.Equal([FirstDraftEntry], _sap.DeletedDrafts);

        var requests = await RequestsAsync();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal(SapRequestStatus.Failed, r.Status));
        Assert.StartsWith("Confirmação da devolução desfeita: esboço 131500 apagado no SAP.",
            requests.Single(r => r.SapDraftEntry == FirstDraftEntry).LastError);
        Assert.Equal("SAP recusou: período fechado.", requests.Single(r => r.SapDraftEntry is null).LastError);
    }

    [Fact]
    public async Task Commit_failure_after_the_drafts_deletes_them_and_a_failed_delete_is_left_for_the_orphan_cleaner()
    {
        await SeedAsync(documents: 2);
        var recorder = new Recorder(_s.Db, failCommit: true);
        var deletes = 0;
        _sap.AfterDelete = () =>
        {
            // O segundo apagamento falha: o esboço fica para a limpeza de órfãos.
            if (++deletes == 1) _sap.FailDeleteWith = new SapResultUnknownException("timeout");
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
                .ExecuteAsync(Request(10_000m), "tester"));

        Assert.Equal(["Begin", "Commit", "Rollback"], recorder.Log);
        var deleted = Assert.Single(_sap.DeletedDrafts);

        var requests = await RequestsAsync();
        var compensated = requests.Single(r => r.SapDraftEntry == deleted);
        Assert.Equal(SapRequestStatus.Failed, compensated.Status);
        var orphan = requests.Single(r => r.SapDraftEntry != deleted);
        Assert.Equal(SapRequestStatus.Succeeded, orphan.Status);
        Assert.Equal(SapRequestDocumentType.SalesReturn, orphan.DocumentType);
        Assert.StartsWith("Confirmação da devolução desfeita, mas o esboço", orphan.LastError);
    }

    [Fact]
    public async Task Item_missing_from_the_sap_invoice_refuses_the_refusal_without_writing_in_sap()
    {
        await SeedAsync(sapLines: false);
        var recorder = new Recorder(_s.Db);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
                .ExecuteAsync(Request(10_000m), "tester"));

        Assert.Equal(string.Format(SapSalesReturnDraftBuilder.OriginLineNotFoundMessage, "SOJA", "1"), e.Message);
        Assert.Equal(["Begin", "Rollback"], recorder.Log);
        Assert.Equal(0, _sap.CreateAttempts);
        Assert.Empty(await RequestsAsync());
    }

    [Fact]
    public async Task Sap_line_ambiguous_for_the_item_refuses_without_writing_in_sap()
    {
        await SeedAsync();
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine { DocEntry = SaleDocEntry, LineNum = 1, ItemCode = "SOJA", Quantity = 1m });
        await _sapErp.SaveChangesAsync();
        var recorder = new Recorder(_s.Db);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", recorder, DraftService(recorder))
                .ExecuteAsync(Request(10_000m), "tester"));

        Assert.Equal(string.Format(SapSalesReturnDraftBuilder.OriginLineAmbiguousMessage, "SOJA", "1"), e.Message);
        Assert.Equal(0, _sap.CreateAttempts);
    }

    // ---------------------------------------------------------------- STANDALONE

    /// <summary>Esboço no ERP de mentira que só conta as chamadas: o STANDALONE nunca chega nele.</summary>
    private sealed class CountingErpDraft : ISalesInvoiceErpDraft
    {
        public int Calls { get; private set; }
        public Task CreateAsync(SalesInvoice invoice, string userName) { Calls++; return Task.CompletedTask; }
        public Task DeleteAsync(SalesInvoice invoice, string userName) { Calls++; return Task.CompletedTask; }
        public Task CompensateAsync(SalesInvoice invoice, string userName) { Calls++; return Task.CompletedTask; }
    }

    [Fact]
    public async Task Standalone_refusal_and_confirmation_never_call_the_erp_draft()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var counting = new CountingErpDraft();

        await NfeLoadRefusalTestSeed.RefuseService(s.Db, erpDraft: counting).ExecuteAsync(
            new RefusalRequest(s.Load.Key, [new RefusalLine(s.SaleKeys[0], 10_000m)], RefusalDestination.Rebilling, null,
                "Recusado por umidade"), "tester");
        s.Db.Context.ChangeTracker.Clear();

        var pending = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(s.Db, s.SaleKeys[0], 1_000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Db, erpDraft: counting).ExecuteAsync(pending, "tester");

        Assert.Equal(0, counting.Calls);
        Assert.Equal(2, await s.Db.Context.SalesInvoices.CountAsync(
            i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus == InvoiceStatus.Confirmed));
    }

    // ---------------------------------------------------------------- "Confirmar" da tela

    [Fact]
    public async Task Confirming_a_pending_tracked_return_creates_the_draft_before_its_own_commit()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        var recorder = new Recorder(_s.Db);

        await NfeLoadRefusalTestSeed.ConfirmService(recorder, erp: "SAPB1", erpDraft: DraftService(recorder))
            .ExecuteAsync(key, "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        var returned = Assert.Single(await ReturnsAsync());
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.Equal(FirstDraftEntry, returned.SapDraftEntry);
        Assert.Equal(5_000m, Assert.Single(Assert.Single(_sap.CreatedCreditMemoDrafts).DocumentLines).Quantity);
        Assert.Equal(SapRequestDocumentType.SalesReturn, Assert.Single(await RequestsAsync()).DocumentType);
    }

    [Fact]
    public async Task Sap_refusing_the_draft_rolls_the_confirmation_back()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        var recorder = new Recorder(_s.Db);
        _sap.FailCreateWith = new InvalidOperationException("SAP fora do ar.");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.ConfirmService(recorder, erp: "SAPB1", erpDraft: DraftService(recorder))
                .ExecuteAsync(key, "tester"));

        Assert.Equal(["Begin", "Rollback"], recorder.Log);
        Assert.Empty(_sap.CreatedDrafts);
        Assert.Null(Assert.Single(await ReturnsAsync()).SapDraftEntry);
    }

    [Fact]
    public async Task Return_line_without_usage_refuses_the_confirmation_before_sap()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        (await _s.Db.Context.SalesInvoicesItems.SingleAsync(i => i.SalesInvoiceKey == key)).UsageCode = null;
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        var recorder = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.ConfirmService(recorder, erp: "SAPB1", erpDraft: DraftService(recorder))
                .ExecuteAsync(key, "tester"));

        Assert.Equal(
            "A devolução do documento 000002388 não tem natureza de operação: confira a natureza na venda de origem.",
            e.Message);
        Assert.Equal(["Begin", "Rollback"], recorder.Log);
        Assert.Equal(0, _sap.CreateAttempts);
    }

    [Fact]
    public async Task Timeout_creating_the_draft_adopts_the_credit_memo_draft_found_by_reference()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        var recorder = new Recorder(_s.Db);
        _sap.FailCreateWith = new SapResultUnknownException("timeout");
        _sap.CreditMemoDraftByReference = new SapDocumentResult(131777, null, 10_000m, null, null, []);
        // Esboço de nota de saída com a mesma referência: nunca é o da devolução.
        _sap.DraftByReference = new SapDocumentResult(999, null, 10_000m, null, null, []);

        await NfeLoadRefusalTestSeed.ConfirmService(recorder, erp: "SAPB1", erpDraft: DraftService(recorder))
            .ExecuteAsync(key, "tester");

        Assert.Equal(131777, Assert.Single(await ReturnsAsync()).SapDraftEntry);
        Assert.Equal(1, _sap.CreateAttempts);
    }

    /// <summary>
    /// Rodada residual 2 (Q4): sem resposta na criação do esboço NA CONFIRMAÇÃO e sem o esboço achado, a confirmação é
    /// desfeita e ninguém procura o esboço depois — o texto manda conferir no SAP e refazer, não "aguardar".
    /// </summary>
    [Fact]
    public async Task Timeout_creating_the_draft_without_finding_it_undoes_the_confirmation_with_its_own_text()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        var recorder = new Recorder(_s.Db);
        _sap.FailCreateWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.ConfirmService(recorder, erp: "SAPB1", erpDraft: DraftService(recorder))
                .ExecuteAsync(key, "tester"));

        Assert.Contains(SapSalesInvoiceDraftService.ReturnConfirmTimeoutMessage, e.Message);
        Assert.Contains("confira no SAP se ficou um esboço", e.Message);
        Assert.DoesNotContain("Aguarde", e.Message);
    }

    // ---------------------------------------------------------------- desfazer

    private async Task<SalesInvoice> ConfirmedWithDraftAsync()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        await NfeLoadRefusalTestSeed.ConfirmService(_s.Db, erp: "SAPB1", erpDraft: DraftService(_s.Db))
            .ExecuteAsync(key, "tester");
        return Assert.Single(await ReturnsAsync());
    }

    [Fact]
    public async Task Cancelling_the_confirmed_return_deletes_its_credit_memo_draft()
    {
        var returned = await ConfirmedWithDraftAsync();
        var recorder = new Recorder(_s.Db);

        await NfeLoadRefusalTestSeed.CancelService(_s.Db, erpDraft: DraftService(recorder), transaction: recorder)
            .ExecuteAsync(returned.Key, "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        Assert.Equal([FirstDraftEntry], _sap.DeletedDrafts);
        var cancelled = Assert.Single(await ReturnsAsync());
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.InvoiceStatus);
        Assert.Null(cancelled.SapDraftEntry);

        var requests = await RequestsAsync();
        var deletion = Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(requests.Single(r => r.Operation == SapRequestOperation.CreateDraft).Reference, deletion.Reference);
    }

    [Fact]
    public async Task Draft_closed_in_sap_with_a_credit_memo_found_by_reference_blocks_the_cancel()
    {
        var returned = await ConfirmedWithDraftAsync();
        _sap.DraftStates[FirstDraftEntry] = SapDraftState.Closed;
        _sap.CreditMemoByReference = new SapDocumentResult(18785, 18785, 10_000m, 198240, "1", []);
        _sap.InvoiceByReference = null;

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.CancelService(_s.Db, erpDraft: DraftService(_s.Db)).ExecuteAsync(returned.Key, "tester"));

        Assert.Equal(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage, e.Message);
        Assert.Equal(1, _sap.CreditMemoLookups);
        Assert.Equal(0, _sap.InvoiceLookups);
        Assert.Empty(_sap.DeletedDrafts);
    }

    [Fact]
    public async Task Reversing_a_load_return_is_refused_before_sap_and_keeps_the_draft()
    {
        var returned = await ConfirmedWithDraftAsync();
        var recorder = new Recorder(_s.Db);
        var reverse = new SalesInvoicesReverseConfirmService(recorder,
            new SalesContractsAllocationDeleteForInvoiceService(recorder),
            new ShipmentReleasesRecalculateShippedService(recorder.Context),
            new ShipmentLoadsBalanceHookService(recorder.Context, new ShipmentLoadsMovementLogService(recorder.Context)),
            new ShipmentLoadsClosureHookService(recorder.Context, new ShipmentLoadsChangeLogService(recorder.Context)),
            new FakeStringLocalizer<Resource>(),
            erpDraft: DraftService(recorder));

        var e = await Assert.ThrowsAsync<DefaultException>(() => reverse.ExecuteAsync(returned.Key, "tester"));

        Assert.Equal(SalesInvoicesReverseConfirmService.RefusalReturnPendingMessage, e.Message);
        Assert.Empty(recorder.Log);
        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(FirstDraftEntry, Assert.Single(await ReturnsAsync()).SapDraftEntry);
    }

    private SalesInvoicesReverseConfirmService Reverse(Recorder recorder) => new(recorder,
        new SalesContractsAllocationDeleteForInvoiceService(recorder),
        new ShipmentReleasesRecalculateShippedService(recorder.Context),
        new ShipmentLoadsBalanceHookService(recorder.Context, new ShipmentLoadsMovementLogService(recorder.Context)),
        new ShipmentLoadsClosureHookService(recorder.Context, new ShipmentLoadsChangeLogService(recorder.Context)),
        new FakeStringLocalizer<Resource>(),
        erpDraft: DraftService(recorder));

    /// <summary>
    /// "Devolver" sem carga nem recusa: o estorno é permitido. O esboço nasce com a devolução ainda ligada à carga (o gate
    /// do SAPB1 exige) e o vínculo é tirado depois, para chegar ao único estorno de devolução marcada que a regra aceita.
    /// </summary>
    private async Task<SalesInvoice> ReversibleConfirmedWithDraftAsync()
    {
        var returned = await ConfirmedWithDraftAsync();
        (await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returned.Key)).ShipmentLoadKey = null;
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        return returned;
    }

    [Fact]
    public async Task Reversing_an_allowed_return_deletes_its_credit_memo_draft()
    {
        var returned = await ReversibleConfirmedWithDraftAsync();
        var recorder = new Recorder(_s.Db);

        await Reverse(recorder).ExecuteAsync(returned.Key, "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        Assert.Equal([FirstDraftEntry], _sap.DeletedDrafts);
        var reversed = Assert.Single(await ReturnsAsync());
        Assert.Equal(InvoiceStatus.Pending, reversed.InvoiceStatus);
        Assert.Null(reversed.SapDraftEntry);

        var requests = await RequestsAsync();
        var deletion = Assert.Single(requests, r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(requests.Single(r => r.Operation == SapRequestOperation.CreateDraft).Reference, deletion.Reference);
    }

    /// <summary>Como no estorno da venda: o SAP recusa apagar o esboço → o estorno é recusado e desfeito, e o esboço fica.</summary>
    [Fact]
    public async Task Sap_refusing_the_delete_refuses_the_reverse_and_keeps_the_draft()
    {
        var returned = await ReversibleConfirmedWithDraftAsync();
        _sap.FailDeleteEntries.Add(FirstDraftEntry);
        var recorder = new Recorder(_s.Db);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Reverse(recorder).ExecuteAsync(returned.Key, "tester"));

        Assert.Equal($"SAP recusou a exclusão do esboço {FirstDraftEntry}.", e.Message);
        Assert.Equal("Rollback", recorder.Log.Last());
        Assert.DoesNotContain("Commit", recorder.Log);
        Assert.Empty(_sap.DeletedDrafts);
        // O InMemory não desfaz o que o estorno salvou antes (a situação); o rollback acima é a prova de atomicidade.
        // O esboço, que é o que importa aqui, nunca saiu do documento.
        Assert.Equal(FirstDraftEntry, Assert.Single(await ReturnsAsync()).SapDraftEntry);
        var deletion = Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Failed, deletion.Status);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
    }

    [Fact]
    public async Task Deleting_a_pending_return_with_a_leftover_draft_deletes_it_in_sap()
    {
        await SeedAsync();
        var key = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(_s.Db, _s.SaleKeys[0], 5_000m, "SAPB1");
        (await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == key)).SapDraftEntry = 131999;
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        var created = await _log.OpenAsync(key, SapRequestOperation.CreateDraft, "ABCDEF123456", "tester",
            SapRequestDocumentType.SalesReturn);
        await _log.CloseAsync(created, SapRequestStatus.Succeeded, draftEntry: 131999);
        _sap.SeedOpenDraft(131999);
        var recorder = new Recorder(_s.Db);

        await new SalesInvoicesDeleteService(recorder,
                new ShipmentLoadsBalanceHookService(recorder.Context, new ShipmentLoadsMovementLogService(recorder.Context)),
                NullLogger<SalesInvoicesDeleteService>.Instance, DraftService(recorder))
            .ExecuteAsync(key, "tester");

        Assert.Equal([131999], _sap.DeletedDrafts);
        var deletion = Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
        Assert.Equal("ABCDEF123456", deletion.Reference);
    }

    /// <summary>
    /// Reabertura com os efeitos de pé (transbordo aberto, Task 5): a substituta nasce Confirmada com o esboço dela, criado
    /// ANTES de o da cancelada sair, e os dois chamados ficam na transação do cancelamento.
    /// </summary>
    [Fact]
    public async Task Cancelling_a_refusal_return_with_a_replacement_drafts_the_replacement_and_deletes_the_old_draft()
    {
        await SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService(_s.Db)).ExecuteAsync(
            Request(10_000m, RefusalDestination.Transshipment, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");
        var original = Assert.Single(await ReturnsAsync());
        Assert.Equal(FirstDraftEntry, original.SapDraftEntry);

        var recorder = new Recorder(_s.Db);
        var draft = DraftService(recorder);
        await NfeLoadRefusalTestSeed.CancelService(_s.Db, NfeLoadRefusalTestSeed.Complete(_s.Db),
                NfeLoadRefusalTestSeed.Reopen(_s.Db, "SAPB1", erpDraft: draft), erpDraft: draft, transaction: recorder)
            .ExecuteAsync(original.Key, "tester");

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        Assert.Equal([FirstDraftEntry], _sap.DeletedDrafts);
        var returns = await ReturnsAsync();
        Assert.Equal(InvoiceStatus.Cancelled, returns.Single(r => r.Key == original.Key).InvoiceStatus);
        var replacement = returns.Single(r => r.Key != original.Key);
        Assert.Equal(InvoiceStatus.Confirmed, replacement.InvoiceStatus);
        Assert.Equal(FirstDraftEntry + 1, replacement.SapDraftEntry);
        Assert.Equal(2, _sap.CreatedCreditMemoDrafts.Count());
    }

    [Fact]
    public async Task Failing_to_delete_the_old_draft_compensates_the_replacement_draft()
    {
        await SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService(_s.Db)).ExecuteAsync(
            Request(10_000m, RefusalDestination.Transshipment, NfeLoadRefusalTestSeed.DestinationWarehouse), "tester");
        var original = Assert.Single(await ReturnsAsync());

        var recorder = new Recorder(_s.Db);
        var draft = DraftService(recorder);
        // A exclusão do esboço da cancelada falha; a compensação apaga o da substituta, e a cancelada fica como estava.
        _sap.FailDeleteEntries.Add(FirstDraftEntry);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NfeLoadRefusalTestSeed.CancelService(_s.Db, NfeLoadRefusalTestSeed.Complete(_s.Db),
                    NfeLoadRefusalTestSeed.Reopen(_s.Db, "SAPB1", erpDraft: draft), erpDraft: draft, transaction: recorder)
                .ExecuteAsync(original.Key, "tester"));

        Assert.Equal(["Begin", "Rollback"], recorder.Log);
        Assert.Equal(2, _sap.CreatedCreditMemoDrafts.Count());
        Assert.Equal([FirstDraftEntry + 1], _sap.DeletedDrafts);
    }

    // ---------------------------------------------------------------- saída do "sem esboço" (Task 11, fix 1)
    // O Transmitir da devolução sem esboço manda cancelar (a devolução de recusa não estorna): o Cancelar tem de passar.

    private async Task<SalesInvoice> RefusalReturnWithDraftAsync()
    {
        await SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(_s.Db, "SAPB1", erpDraft: DraftService(_s.Db))
            .ExecuteAsync(Request(10_000m), "tester");
        var returned = Assert.Single(await ReturnsAsync());
        Assert.Equal(FirstDraftEntry, returned.SapDraftEntry);
        Assert.NotNull(returned.ShipmentLoadRefusalKey);
        return returned;
    }

    private async Task CancelRefusalReturnAsync(SalesInvoice returned, Recorder recorder)
    {
        var draft = DraftService(recorder);
        await NfeLoadRefusalTestSeed.CancelService(_s.Db, NfeLoadRefusalTestSeed.Complete(_s.Db),
                NfeLoadRefusalTestSeed.Reopen(_s.Db, "SAPB1", erpDraft: draft), erpDraft: draft, transaction: recorder)
            .ExecuteAsync(returned.Key, "tester");
    }

    private async Task AssertRefusalUndoneAsync(SalesInvoice returned)
    {
        var returns = await ReturnsAsync();
        var cancelled = Assert.Single(returns);
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.InvoiceStatus);
        Assert.Null(cancelled.SapDraftEntry);
        // Refaturamento (Task 5): a recusa é cancelada e não sobra devolução viva.
        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled,
            (await _s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync(r => r.Key == returned.ShipmentLoadRefusalKey))
            .Status);
        Assert.Contains(await _s.Db.Context.ShipmentLoadMovements.AsNoTracking().ToListAsync(),
            m => m.MovementType == ShipmentLoadMovementType.RefusalCancelled);
        Assert.Empty(_sap.CreatedDrafts.Skip(1));
    }

    [Fact]
    public async Task Cancelling_a_refusal_return_whose_draft_vanished_in_sap_succeeds_and_undoes_the_refusal()
    {
        var returned = await RefusalReturnWithDraftAsync();
        // Apagado à mão no SAP: o DELETE do cliente real trata 404 como sucesso (contrato do DeleteDraftAsync).
        _sap.DraftStates[FirstDraftEntry] = SapDraftState.NotFound;
        var recorder = new Recorder(_s.Db);

        await CancelRefusalReturnAsync(returned, recorder);

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        Assert.Equal([FirstDraftEntry], _sap.DeletedDrafts);
        await AssertRefusalUndoneAsync(returned);
        var deletion = Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
    }

    [Fact]
    public async Task Cancelling_a_refusal_return_without_any_draft_succeeds_without_calling_sap()
    {
        var returned = await RefusalReturnWithDraftAsync();
        var tracked = await _s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returned.Key);
        tracked.SapDraftEntry = null;
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        var recorder = new Recorder(_s.Db);

        await CancelRefusalReturnAsync(returned, recorder);

        Assert.Equal(["Begin", "Commit"], recorder.Log);
        Assert.Empty(_sap.DeletedDrafts);
        await AssertRefusalUndoneAsync(returned);
        Assert.DoesNotContain(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
    }
}
