using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Nfe;

/// <summary>
/// GAC-1226 fatia 3 (spec 2026-11-30 §6.3, §6.4 e §6.6): a devolução própria confirma primeiro — é a confirmação que
/// movimenta a quantidade devolvida da venda, o contrato e a carga — e a NF-e vem depois, transmitida a partir da
/// devolução já Confirmada. A autorização só grava a NF-e: nada é lançado de novo. Transmitir a devolução ainda
/// Pendente continua aceito e a autorização a confirma, como antes (documentos pendentes no deploy).
/// </summary>
public class SalesReturnIssueFromConfirmedTests
{
    /// <summary>Hoje no relógio dos testes (02/10/2026 12:00 em Brasília).</summary>
    private const string TodayDhEmi = "<dhEmi>2026-10-02T12:00:00-03:00</dhEmi>";

    private static SalesInvoicesNfeIssueService Issue(
        UnitOfWork db, FakeNfeSefazClient sefaz, SalesInvoicesConfirmService? confirm = null)
    {
        var config = NfeTestSeed.Config();
        var options = new NfeOptions(config);

        return new SalesInvoicesNfeIssueService(
            db, new TaxCalculationGate(db, config), new NfeReadinessValidator(db, options),
            new BranchNfeSettingsService(db, options, sefaz), new FakeNfeNumberReservationService(), sefaz,
            new SalesInvoiceNfeResultHandler(db, confirm ?? NfeLoadRefusalTestSeed.ConfirmService(db),
                NullLogger<SalesInvoiceNfeResultHandler>.Instance),
            options, NullLogger<SalesInvoicesNfeIssueService>.Instance, NfeTestSeed.Clock, NfeIssueInputAssembler.BrasiliaZone);
    }

    private static FakeNfeSefazClient AuthorizingSefaz()
    {
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(key => FakeNfeSefazClient.Authorized(key));
        return sefaz;
    }

    /// <summary>
    /// A venda autorizada do <see cref="NfeReturnTestSeed"/> com uma linha de faturamento no ledger de um contrato: a
    /// confirmação da devolução lança a linha negativa dela, que serve de contagem.
    /// </summary>
    private static async Task<NfeReturnScenario> SeedWithLedgerAsync()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 30000m, price: 2m, cardCode: NfeTestSeed.CardCode);
        s.Sale.Db.Context.SalesContracts.Add(contract);
        s.Sale.Db.Context.SalesContractsAllocations.Add(new SalesContractAllocation
        {
            SalesContractKey = contract.Key, SalesInvoiceItemKey = s.SaleItemKey, Volume = 30000m,
            InvoiceUnitPrice = 2m, ContractPrice = 2m, Origin = SalesContractAllocationOrigin.Billing,
            ApprovedAt = DateTime.Now, ApprovedBy = "tester",
        });
        await s.Sale.Db.SaveChangesAsync();
        return s;
    }

    private sealed record Snapshot(
        decimal ReturnedQuantity, int Allocations, decimal AllocatedVolume, DateTime? ApprovedAt, int Movements,
        int Transactions, decimal? LoadInvoiced, decimal? LoadAvailable, decimal? LoadReturnedToWarehouse);

    private static async Task<Snapshot> SnapshotAsync(UnitOfWork db, Guid returnKey, Guid saleItemKey)
    {
        var context = db.Context;
        var load = await context.ShipmentLoads.AsNoTracking().FirstOrDefaultAsync();
        var returnItemKeys = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.SalesInvoiceKey == returnKey).Select(i => i.Key!.Value).ToListAsync();
        var allocations = await context.SalesContractsAllocations.AsNoTracking()
            .Where(a => returnItemKeys.Contains(a.SalesInvoiceItemKey)).ToListAsync();

        return new Snapshot(
            (await context.SalesInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == saleItemKey)).ReturnedQuantity,
            allocations.Count,
            allocations.Sum(a => a.Volume),
            (await context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == returnKey)).ApprovedAt,
            await context.ShipmentLoadMovements.AsNoTracking().CountAsync(),
            await context.StorageTransactions.AsNoTracking().CountAsync(),
            load?.InvoicedQuantity, load?.AvailableQuantity, load?.ReturnedToWarehouseQuantity);
    }

    private static Task<SalesInvoice> ReturnAsync(UnitOfWork db, Guid key) =>
        db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);

    private static async Task<string> SignedXmlAsync(UnitOfWork db, Guid invoiceKey) =>
        (await db.Context.SalesInvoiceNfeXmls.AsNoTracking()
            .SingleAsync(x => x.SalesInvoiceKey == invoiceKey && x.Kind == NfeXmlKind.Signed)).Xml;

    [Fact]
    public async Task Confirming_a_pending_own_return_moves_the_returned_quantity_once_and_leaves_the_note_pending()
    {
        var s = await SeedWithLedgerAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);

        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");

        var after = await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey);
        Assert.Equal(10000m, after.ReturnedQuantity);
        Assert.Equal(1, after.Allocations);
        Assert.Equal(-10000m, after.AllocatedVolume);
        var saved = await ReturnAsync(s.Sale.Db, created.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.True(SalesReturnTaxDocument.IsPending(saved));
    }

    [Fact]
    public async Task Issuing_a_confirmed_own_return_records_the_nfe_without_moving_anything_again()
    {
        var s = await SeedWithLedgerAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var before = await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey);

        var outcome = await Issue(s.Sale.Db, AuthorizingSefaz()).ExecuteAsync(created.Key, "tester");

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal(before, await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey));
        var saved = await ReturnAsync(s.Sale.Db, created.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.NfeConfirmationError);
        Assert.Equal(SalesReturnTaxDocumentState.Issued, SalesReturnTaxDocument.StateOf(saved));
    }

    /// <summary>O resultado autorizado não chama a confirmação de um documento já Confirmado (NfeResultHandlerBase).</summary>
    [Fact]
    public async Task Authorization_of_a_confirmed_own_return_does_not_call_the_confirmation()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var recording = new RecordingConfirmService(s.Sale.Db);

        await Issue(s.Sale.Db, AuthorizingSefaz(), recording).ExecuteAsync(created.Key, "tester");

        Assert.Equal(0, recording.Calls);
    }

    [Fact]
    public async Task Rejection_of_a_confirmed_own_return_keeps_it_confirmed_with_the_note_pending()
    {
        var s = await SeedWithLedgerAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var before = await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey);
        var sefaz = new FakeNfeSefazClient();
        sefaz.AuthorizeResponses.Enqueue(_ => FakeNfeSefazClient.Rejected());

        var outcome = await Issue(s.Sale.Db, sefaz).ExecuteAsync(created.Key, "tester");

        Assert.Equal(NfeStatus.Rejected, outcome.NfeStatus);
        var saved = await ReturnAsync(s.Sale.Db, created.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SalesReturnTaxDocumentState.Rejected, SalesReturnTaxDocument.StateOf(saved));
        Assert.True(SalesReturnTaxDocument.IsPending(saved));
        Assert.Equal(before, await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey));
    }

    /// <summary>
    /// Spec §6.6: a data de emissão da NF-e é a da transmissão. A devolução confirmada ontem transmite hoje, o XML sai
    /// com o dhEmi de hoje e a data do documento não é reescrita.
    /// </summary>
    [Fact]
    public async Task Return_confirmed_yesterday_is_issued_today_with_todays_dhEmi_and_keeps_its_date()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        var yesterday = new DateTime(2026, 10, 1, 9, 0, 0);
        (await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key)).InvoiceDate = yesterday;
        await s.Sale.Db.SaveChangesAsync();
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");

        var outcome = await Issue(s.Sale.Db, AuthorizingSefaz()).ExecuteAsync(created.Key, "tester");

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Contains(TodayDhEmi, await SignedXmlAsync(s.Sale.Db, created.Key));
        Assert.Equal(yesterday, (await ReturnAsync(s.Sale.Db, created.Key)).InvoiceDate);
    }

    /// <summary>A Pendente segue a regra de sempre: é a autorização que a confirma, então a data tem de ser a de hoje.</summary>
    [Fact]
    public async Task Pending_return_dated_yesterday_is_still_refused()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        (await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key)).InvoiceDate = new DateTime(2026, 10, 1, 9, 0, 0);
        await s.Sale.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Issue(s.Sale.Db, new FakeNfeSefazClient()).ExecuteAsync(created.Key, "tester"));

        Assert.StartsWith("A data do documento (01/10/2026) precisa ser a de hoje", ex.Message);
    }

    [Fact]
    public async Task Issuing_a_pending_own_return_still_confirms_it_on_authorization()
    {
        var s = await SeedWithLedgerAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);

        var outcome = await Issue(s.Sale.Db, AuthorizingSefaz()).ExecuteAsync(created.Key, "tester");

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        var saved = await ReturnAsync(s.Sale.Db, created.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.NfeConfirmationError);
        var after = await SnapshotAsync(s.Sale.Db, created.Key, s.SaleItemKey);
        Assert.Equal(10000m, after.ReturnedQuantity);
        Assert.Equal(1, after.Allocations);
        Assert.Equal(-10000m, after.AllocatedVolume);
    }

    [Theory]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.Returned)]
    public async Task Own_return_neither_pending_nor_confirmed_is_not_issued(InvoiceStatus status)
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        (await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key)).InvoiceStatus = status;
        await s.Sale.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Issue(s.Sale.Db, new FakeNfeSefazClient()).ExecuteAsync(created.Key, "tester"));

        Assert.Equal("Só devolução Pendente ou Confirmada pode ter a NF-e transmitida.", ex.Message);
    }

    /// <summary>
    /// A devolução da recusa de carga (Task 2) nasce Confirmada com a nota pendente: transmitir e autorizar não mexe na
    /// carga, nos romaneios, na recusa nem na quantidade devolvida da venda.
    /// </summary>
    [Fact]
    public async Task Issuing_the_confirmed_return_of_a_load_refusal_leaves_the_load_untouched()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            new RefusalRequest(s.Load.Key, [new RefusalLine(s.SaleKeys[0], 30_000m)], RefusalDestination.Warehouse,
                NfeLoadRefusalTestSeed.DestinationWarehouse, "Recusado por umidade", null), "tester");
        var returnKey = (await s.Db.Context.SalesInvoices.AsNoTracking()
            .SingleAsync(i => i.InvoiceType == SalesInvoiceType.Return)).Key;
        var saleItemKey = (await s.Db.Context.SalesInvoicesItems.AsNoTracking()
            .SingleAsync(i => i.SalesInvoiceKey == s.SaleKeys[0])).Key!.Value;
        var before = await SnapshotAsync(s.Db, returnKey, saleItemKey);
        var refusalBefore = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();

        var outcome = await Issue(s.Db, AuthorizingSefaz(),
            NfeLoadRefusalTestSeed.ConfirmService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db))).ExecuteAsync(returnKey, "tester");

        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal(before, await SnapshotAsync(s.Db, returnKey, saleItemKey));
        Assert.Equal(30_000m, before.LoadReturnedToWarehouse);
        var refusalAfter = await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync();
        Assert.Equal(refusalBefore.Status, refusalAfter.Status);
        Assert.Equal(refusalBefore.CompletedAt, refusalAfter.CompletedAt);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReturnAsync(s.Db, returnKey)).InvoiceStatus);
    }

    /// <summary>
    /// A devolução da recusa de carga com a nota pendente continua sem estorno: a recusa já está concluída e o desfazer
    /// dela (reabertura) é outro caminho. Só a devolução do "Devolver", sem carga, estorna com a nota pendente.
    /// </summary>
    [Fact]
    public async Task Reverse_confirm_of_a_load_refusal_return_with_the_note_pending_is_refused()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            new RefusalRequest(s.Load.Key, [new RefusalLine(s.SaleKeys[0], 10_000m)], RefusalDestination.Rebilling,
                null, "Recusado por umidade", null), "tester");
        var returnKey = (await s.Db.Context.SalesInvoices.AsNoTracking()
            .SingleAsync(i => i.InvoiceType == SalesInvoiceType.Return)).Key;

        var reverse = new SalesInvoicesReverseConfirmService(s.Db,
            new Services.SalesContracts.SalesContractsAllocationDeleteForInvoiceService(s.Db),
            new Services.ShipmentReleases.ShipmentReleasesRecalculateShippedService(s.Db.Context),
            new ShipmentLoadsBalanceHookService(s.Db.Context, new ShipmentLoadsMovementLogService(s.Db.Context)),
            new ShipmentLoadsClosureHookService(s.Db.Context, new ShipmentLoadsChangeLogService(s.Db.Context)),
            new FakeStringLocalizer<Commons.Resources.Resource>());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => reverse.ExecuteAsync(returnKey, "tester"));

        Assert.Equal("A devolução da recusa de carga com a nota pendente não pode ser estornada.", ex.Message);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReturnAsync(s.Db, returnKey)).InvoiceStatus);
    }

    private const string LegacyPendingRefusalMessage =
        "Esta devolução pertence a uma recusa de carga pendente: transmita a NF-e para concluir a recusa ou cancele a recusa.";

    /// <summary>
    /// Recusa Pendente LEGADA (dois tempos) segue estritamente pelo código de hoje: conclui pela NF-e autorizada ou pelo
    /// "Cancelar recusa". Confirmar à mão uma devolução dela é recusado e nada é gravado — senão o "Cancelar recusa"
    /// desfaria pelo cancelamento genérico uma devolução confirmada sem NF-e.
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.None)]
    [InlineData(NfeStatus.Rejected)]
    public async Task Manual_confirm_of_a_return_of_a_legacy_pending_refusal_is_refused_and_writes_nothing(NfeStatus nfe)
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);
        var refusalKey = await NfeLoadRefusalTestSeed.RegisterLegacyPendingRefusalAsync(s.Db,
            new RefusalRequest(s.Load.Key, s.SaleKeys.Select(k => new RefusalLine(k, 10_000m)).ToList(),
                RefusalDestination.Rebilling, null, "Recusado por umidade", null));
        var returnA = await s.Db.Context.SalesInvoices
            .Where(i => i.ShipmentLoadRefusalKey == refusalKey).OrderBy(i => i.InvoiceNumber).FirstAsync();
        returnA.NfeStatus = nfe;
        await s.Db.SaveChangesAsync();
        var saleItemKey = (await s.Db.Context.SalesInvoicesItems.AsNoTracking()
            .SingleAsync(i => i.SalesInvoiceKey == s.SaleKeys[0])).Key!.Value;
        var before = await SnapshotAsync(s.Db, returnA.Key, saleItemKey);
        var loadBefore = await s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.ConfirmService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db)).ExecuteAsync(returnA.Key, "tester"));

        Assert.Equal(LegacyPendingRefusalMessage, ex.Message);
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Pending, (await ReturnAsync(s.Db, returnA.Key)).InvoiceStatus);
        Assert.Equal(before, await SnapshotAsync(s.Db, returnA.Key, saleItemKey));
        Assert.Equal(loadBefore.Status, (await s.Db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(ShipmentLoadRefusalStatus.Pending,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>A devolução de recusa CONCLUÍDA (a recusa nova) não é afetada: estorná-la é outro assunto, mas o portão da
    /// recusa pendente não a toca — prova: a recusa nova cria e confirma a devolução pela mesma entrada.</summary>
    [Fact]
    public async Task Return_of_a_completed_refusal_is_confirmed_by_the_refusal_itself()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();

        await NfeLoadRefusalTestSeed.RefuseService(s.Db).ExecuteAsync(
            new RefusalRequest(s.Load.Key, [new RefusalLine(s.SaleKeys[0], 10_000m)], RefusalDestination.Rebilling,
                null, "Recusado por umidade", null), "tester");

        var returned = await s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.InvoiceType == SalesInvoiceType.Return);
        Assert.Equal(InvoiceStatus.Confirmed, returned.InvoiceStatus);
        Assert.NotNull(returned.ShipmentLoadRefusalKey);
    }

    private static SalesInvoicesCancelService Cancel(UnitOfWork db) => new(db,
        new Services.SalesShipmentReleases.SalesShipmentReleasesRecalculateShippedService(db.Context),
        new Services.SalesContracts.SalesContractsAllocationDeleteForInvoiceService(db),
        new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
        NullLogger<SalesInvoicesCancelService>.Instance);

    private sealed record CancelSnapshot(
        decimal ReturnedQuantity, int Allocations, decimal AllocatedVolume, InvoiceStatus? OriginStatus,
        decimal OriginDelivered, SalesInvoiceDeliveryStatus? OriginDeliveryStatus);

    private static async Task<CancelSnapshot> CancelSnapshotAsync(NfeReturnScenario s, Guid returnKey)
    {
        var context = s.Sale.Db.Context;
        var returnItemKeys = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.SalesInvoiceKey == returnKey).Select(i => i.Key!.Value).ToListAsync();
        var allocations = await context.SalesContractsAllocations.AsNoTracking()
            .Where(a => returnItemKeys.Contains(a.SalesInvoiceItemKey)).ToListAsync();
        var saleItem = await context.SalesInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == s.SaleItemKey);
        var sale = await context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Sale.InvoiceKey);

        return new CancelSnapshot(saleItem.ReturnedQuantity, allocations.Count, allocations.Sum(a => a.Volume),
            sale.InvoiceStatus, saleItem.DeliveredQuantity, saleItem.DeliveryStatus);
    }

    /// <summary>
    /// Spec §6.5: a devolução do "Devolver" (venda sem carga) Confirmada com a nota pendente é cancelada pelas regras de
    /// hoje — o que a confirmação moveu volta exatamente uma vez: o retrato antes de confirmar é o retrato depois de
    /// cancelar (quantidade devolvida, linhas do ledger da devolução, situação e entrega da venda).
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.None, 10000)]
    [InlineData(NfeStatus.Rejected, 10000)]
    [InlineData(NfeStatus.None, 30000)]
    public async Task Cancelling_a_confirmed_devolver_return_with_the_note_pending_reverts_balances_once(
        NfeStatus nfe, int quantity)
    {
        var s = await SeedWithLedgerAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, quantity);
        var beforeConfirm = await CancelSnapshotAsync(s, created.Key);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var confirmed = await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key);
        confirmed.NfeStatus = nfe;
        await s.Sale.Db.SaveChangesAsync();
        var afterConfirm = await CancelSnapshotAsync(s, created.Key);
        Assert.Equal((decimal)quantity, afterConfirm.ReturnedQuantity);
        Assert.Equal(-(decimal)quantity, afterConfirm.AllocatedVolume);

        await Cancel(s.Sale.Db).ExecuteAsync(created.Key, "tester");

        s.Sale.Db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Cancelled, (await ReturnAsync(s.Sale.Db, created.Key)).InvoiceStatus);
        Assert.Equal(beforeConfirm, await CancelSnapshotAsync(s, created.Key));
    }

    /// <summary>GAC-1226 §6.4: com a nota do cliente informada a NF-e própria não sai; nada vai à SEFAZ.</summary>
    [Fact]
    public async Task Issuing_a_return_with_the_customer_note_informed_is_refused_before_the_sefaz()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var invoice = await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key);
        invoice.TaxDocumentIssuedByThirdParty = true;
        await s.Sale.Db.SaveChangesAsync();
        var sefaz = AuthorizingSefaz();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Issue(s.Sale.Db, sefaz).ExecuteAsync(created.Key, "tester"));

        Assert.Equal("Esta devolução já tem a nota do cliente informada.", ex.Message);
        Assert.Equal(NfeStatus.None, (await ReturnAsync(s.Sale.Db, created.Key)).NfeStatus);
        Assert.Single(sefaz.AuthorizeResponses);
    }

    /// <summary>GAC-1226 §6.4: estornar a devolução com nota informada exige remover a nota antes.</summary>
    [Fact]
    public async Task Reverse_confirm_of_a_return_with_the_customer_note_informed_is_refused()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var invoice = await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key);
        invoice.TaxDocumentIssuedByThirdParty = true;
        await s.Sale.Db.SaveChangesAsync();
        var db = s.Sale.Db;
        var reverse = new SalesInvoicesReverseConfirmService(db,
            new Services.SalesContracts.SalesContractsAllocationDeleteForInvoiceService(db),
            new Services.ShipmentReleases.ShipmentReleasesRecalculateShippedService(db.Context),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Commons.Resources.Resource>());

        var ex = await Assert.ThrowsAsync<DefaultException>(() => reverse.ExecuteAsync(created.Key, "tester"));

        Assert.Equal("Remova a nota informada antes de estornar a devolução.", ex.Message);
        Assert.Equal(InvoiceStatus.Confirmed, (await ReturnAsync(db, created.Key)).InvoiceStatus);
    }
}
