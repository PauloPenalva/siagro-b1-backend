using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 fatia 2 (spec 2026-11-30 §6.5): a devolução de uma recusa CONCLUÍDA, Confirmada e com a nota pendente (sem
/// nota, NF-e rejeitada ou denegada) não tem NF-e a cancelar. O "Cancelar" dela segue a MESMA reabertura do
/// cancelamento da NF-e (<see cref="ShipmentLoadRefusalReopenService"/>): desfaz o destino e a recusa enquanto o físico
/// está onde a recusa o deixou; com o físico já andado, mantém os efeitos e cria a devolução substituta — Confirmada, com
/// a nota pendente, porque ela representa efeitos que continuam aplicados.
/// <para>
/// Cada teste conta: retrato antes da recusa, depois da recusa e depois do cancelamento (saldo e situação da carga,
/// quantidade devolvida e situação da venda, romaneios por tipo e situação, situação da recusa, devoluções vivas).
/// </para>
/// </summary>
public class RefusalReturnWithoutTaxDocumentCancelTests
{
    private sealed record Balances(
        ShipmentLoadStatus LoadStatus, decimal LoadInvoiced, decimal LoadAvailable, decimal LoadReturnedToWarehouse,
        decimal LoadTransitLoss, decimal OriginReturned, InvoiceStatus? OriginStatus, string Entries);

    private sealed record Snapshot(Balances Balances, ShipmentLoadRefusalStatus? Refusal, int LiveReturns, decimal LiveReturnedQuantity);

    private static async Task<Snapshot> SnapshotAsync(NfeLoadRefusalScenario s)
    {
        var context = s.Db.Context;
        var load = await context.ShipmentLoads.AsNoTracking().SingleAsync();
        var origin = await context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.SaleKeys[0]);
        var originReturned = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => s.SaleKeys.Contains(i.SalesInvoiceKey!.Value)).SumAsync(i => i.ReturnedQuantity);
        var entries = (await context.StorageTransactions.AsNoTracking().ToListAsync())
            .Select(t => $"{t.TransactionType}/{t.TransactionStatus}/{t.NetWeight:0.###}")
            .Order()
            .ToList();
        var refusal = await context.ShipmentLoadRefusals.AsNoTracking().SingleOrDefaultAsync();
        var live = await context.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .ToListAsync();

        return new Snapshot(
            new Balances(load.Status, load.InvoicedQuantity, load.AvailableQuantity, load.ReturnedToWarehouseQuantity,
                load.TransitLossQuantity, originReturned, origin.InvoiceStatus, string.Join(" | ", entries)),
            refusal?.Status, live.Count, live.SelectMany(i => i.Items).Sum(i => i.Quantity));
    }

    private static RefusalRequest Request(NfeLoadRefusalScenario s, decimal quantity, RefusalDestination destination,
        string? warehouse = null) =>
        new(s.Load.Key, s.SaleKeys.Select(k => new RefusalLine(k, quantity)).ToList(), destination, warehouse,
            "Recusado por umidade");

    /// <summary>A recusa nova (conclui na hora): devoluções Confirmadas com a nota pendente.</summary>
    private static async Task<List<Guid>> RefuseAsync(
        NfeLoadRefusalScenario s, decimal quantity, RefusalDestination destination, string? warehouse = null,
        string erp = "STANDALONE")
    {
        await NfeLoadRefusalTestSeed.RefuseService(s.Db, erp).ExecuteAsync(Request(s, quantity, destination, warehouse), "tester");
        s.Db.Context.ChangeTracker.Clear();

        var returns = await s.Db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.InvoiceType == SalesInvoiceType.Return)
            .OrderBy(i => i.InvoiceNumber)
            .ToListAsync();
        Assert.All(returns, r => Assert.True(SalesReturnTaxDocument.IsPending(r)));
        Assert.Equal(ShipmentLoadRefusalStatus.Completed,
            (await s.Db.Context.ShipmentLoadRefusals.AsNoTracking().SingleAsync()).Status);
        return returns.Select(r => r.Key).ToList();
    }

    private static SalesInvoicesCancelService CancelService(NfeLoadRefusalScenario s, string erp = "STANDALONE") =>
        NfeLoadRefusalTestSeed.CancelService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db), NfeLoadRefusalTestSeed.Reopen(s.Db, erp));

    /// <summary>O "Cancelar" da tela: o cancelamento simples do documento, sem NF-e envolvida.</summary>
    private static async Task CancelAsync(NfeLoadRefusalScenario s, Guid returnKey, string erp = "STANDALONE")
    {
        await CancelService(s, erp).ExecuteAsync(returnKey, "tester");
        s.Db.Context.ChangeTracker.Clear();
    }

    private static async Task SetAsync(NfeLoadRefusalScenario s, Guid key, Action<SalesInvoice> change)
    {
        change(await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == key));
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    private static Task<SalesInvoice> InvoiceAsync(NfeLoadRefusalScenario s, Guid key) =>
        s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == key);

    private static Task<List<StorageTransaction>> EntriesAsync(NfeLoadRefusalScenario s, StorageTransactionType type) =>
        s.Db.Context.StorageTransactions.AsNoTracking().Where(t => t.TransactionType == type).ToListAsync();

    /// <summary>
    /// O grão devolvido ao armazém já foi reembarcado (caso CG000096): a liberação da devolução, que a venda do seed não
    /// gera (sem contrato de compra), entra à mão, e um embarque a consome.
    /// </summary>
    private static async Task ReshipAsync(NfeLoadRefusalScenario s)
    {
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        var release = new ShipmentRelease
        {
            Key = Guid.NewGuid(), PurchaseContractKey = Guid.NewGuid(), DeliveryLocationCode = "01",
            ReleasedQuantity = entry.NetWeight, Status = ReleaseStatus.Actived, Origin = ReleaseOrigin.SalesReturn,
            GeneratedByStorageTransactionKey = entry.Key,
        };
        s.Db.Context.ShipmentReleases.Add(release);
        s.Db.Context.StorageTransactions.Add(new StorageTransaction
        {
            Key = Guid.NewGuid(), Code = "R9", CardCode = NfeTestSeed.CardCode, ItemCode = "SOJA", UnitOfMeasureCode = "KG",
            WarehouseCode = NfeLoadRefusalTestSeed.DestinationWarehouse, BranchCode = "01", TruckCode = "ABC-1D23",
            GrossWeight = entry.NetWeight, NetWeight = entry.NetWeight, TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Confirmed, ShipmentReleaseKey = release.Key,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>A única devolução viva, diferente da cancelada: a substituta, Confirmada e com a nota pendente.</summary>
    private static async Task<SalesInvoice> AssertConfirmedReplacementAsync(
        NfeLoadRefusalScenario s, Guid cancelledKey, Guid? expectedEntryKey)
    {
        var cancelled = await InvoiceAsync(s, cancelledKey);
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.InvoiceStatus);

        var replacement = Assert.Single(await s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .ToListAsync());
        Assert.NotEqual(cancelledKey, replacement.Key);
        Assert.Equal(InvoiceStatus.Confirmed, replacement.InvoiceStatus);
        Assert.Equal(NfeStatus.None, replacement.NfeStatus);
        Assert.True(replacement.IsNfeReturn);
        Assert.True(SalesReturnTaxDocument.IsPending(replacement));
        Assert.Equal(cancelled.SalesInvoiceOriginKey, replacement.SalesInvoiceOriginKey);
        Assert.Equal(cancelled.ShipmentLoadRefusalKey, replacement.ShipmentLoadRefusalKey);
        Assert.Equal(expectedEntryKey, replacement.RefusalStorageTransactionKey);
        Assert.Equal(cancelled.Items.Sum(i => i.Quantity), replacement.Items.Sum(i => i.Quantity));
        return replacement;
    }

    [Fact]
    public async Task Rebilling_refusal_is_undone_and_the_load_goes_back_to_before_the_refusal()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var beforeRefusal = await SnapshotAsync(s);
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        var afterRefusal = await SnapshotAsync(s);
        Assert.Equal(20_000m, afterRefusal.Balances.LoadInvoiced);
        Assert.Equal(10_000m, afterRefusal.Balances.OriginReturned);
        Assert.Equal(1, afterRefusal.LiveReturns);

        await CancelAsync(s, returns[0]);

        var afterCancel = await SnapshotAsync(s);
        Assert.Equal(beforeRefusal.Balances, afterCancel.Balances);
        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled, afterCancel.Refusal);
        Assert.Equal(0, afterCancel.LiveReturns);
        Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(s, returns[0])).InvoiceStatus);
        Assert.Contains(await s.Db.Context.ShipmentLoadMovements.AsNoTracking().ToListAsync(),
            m => m.MovementType == ShipmentLoadMovementType.RefusalCancelled);
    }

    /// <summary>
    /// Teste no navegador N1: cancelar a única devolução (sem nota) de uma recusa gravava DUAS linhas "Recusa Cancelada" — a
    /// da reabertura e a da reavaliação, esta com o texto do fluxo antigo ("NF-e canceladas na SEFAZ"). Uma linha só, a da
    /// reabertura, que diz o que houve.
    /// </summary>
    [Fact]
    public async Task Cancelling_the_only_return_without_a_note_logs_a_single_refusal_cancelled_movement()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);

        await CancelAsync(s, returns[0]);

        var cancelled = (await s.Db.Context.ShipmentLoadMovements.AsNoTracking().ToListAsync())
            .Where(m => m.MovementType == ShipmentLoadMovementType.RefusalCancelled).ToList();
        var single = Assert.Single(cancelled);
        Assert.DoesNotContain("NF-e", single.Description);
        Assert.Contains("desfeita pelo cancelamento", single.Description);
    }

    /// <summary>NF-e rejeitada ou denegada também é nota pendente: o "Cancelar" segue a mesma reabertura.</summary>
    [Theory]
    [InlineData(NfeStatus.Rejected)]
    [InlineData(NfeStatus.Denied)]
    public async Task Return_with_rejected_or_denied_nfe_takes_the_same_reopen_route(NfeStatus nfe)
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var beforeRefusal = await SnapshotAsync(s);
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        await SetAsync(s, returns[0], i => i.NfeStatus = nfe);

        await CancelAsync(s, returns[0]);

        var afterCancel = await SnapshotAsync(s);
        Assert.Equal(beforeRefusal.Balances, afterCancel.Balances);
        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled, afterCancel.Refusal);
        Assert.Equal(0, afterCancel.LiveReturns);
    }

    [Fact]
    public async Task Warehouse_refusal_without_later_movement_cancels_the_return_entry()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var beforeRefusal = await SnapshotAsync(s);
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        var afterRefusal = await SnapshotAsync(s);
        Assert.Equal(10_000m, afterRefusal.Balances.LoadReturnedToWarehouse);
        Assert.Contains("SalesShipmentReturn/Confirmed/10000", afterRefusal.Balances.Entries);

        await CancelAsync(s, returns[0]);

        var afterCancel = await SnapshotAsync(s);
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        Assert.Equal(StorageTransactionsStatus.Cancelled, entry.TransactionStatus);
        // Fora o romaneio 12 (que fica, cancelado), tudo volta ao retrato de antes da recusa.
        Assert.Equal(beforeRefusal.Balances with { Entries = afterCancel.Balances.Entries }, afterCancel.Balances);
        Assert.Equal(
            string.Join(" | ", beforeRefusal.Balances.Entries.Split(" | ").Append("SalesShipmentReturn/Cancelled/10000").Order()),
            afterCancel.Balances.Entries);
        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled, afterCancel.Refusal);
        Assert.Equal(0, afterCancel.LiveReturns);
    }

    /// <summary>Dois documentos: cancelar um reconclui a recusa só com a devolução que sobrou (romaneio novo do restante).</summary>
    [Fact]
    public async Task Warehouse_refusal_of_two_documents_is_completed_again_with_the_remaining_return()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync(documents: 2);
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        var afterRefusal = await SnapshotAsync(s);
        Assert.Equal(20_000m, afterRefusal.Balances.LoadReturnedToWarehouse);
        Assert.Equal(2, afterRefusal.LiveReturns);

        await CancelAsync(s, returns[0]);

        var afterCancel = await SnapshotAsync(s);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, afterCancel.Refusal);
        Assert.Equal(1, afterCancel.LiveReturns);
        Assert.Equal(10_000m, afterCancel.LiveReturnedQuantity);
        Assert.Equal(10_000m, afterCancel.Balances.OriginReturned);
        Assert.Equal(10_000m, afterCancel.Balances.LoadReturnedToWarehouse);
        Assert.Equal(50_000m, afterCancel.Balances.LoadInvoiced);
        var entries = await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn);
        Assert.Equal(20_000m, Assert.Single(entries, e => e.TransactionStatus == StorageTransactionsStatus.Cancelled).NetWeight);
        var live = Assert.Single(entries, e => e.TransactionStatus != StorageTransactionsStatus.Cancelled);
        Assert.Equal(10_000m, live.NetWeight);
        Assert.Equal(live.Key, (await InvoiceAsync(s, returns[1])).RefusalStorageTransactionKey);
    }

    /// <summary>
    /// O grão devolvido já foi reembarcado: os efeitos ficam de pé e a devolução é substituída por outra CONFIRMADA com a
    /// nota pendente. O saldo depois do cancelamento é o de antes dele: a cancelada solta a quantidade devolvida da venda
    /// e a substituta a toma de volta (líquido zero), sem segundo romaneio.
    /// </summary>
    [Fact]
    public async Task Warehouse_refusal_already_reshipped_keeps_the_effects_and_replaces_with_a_confirmed_return()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        await ReshipAsync(s);
        var beforeCancel = await SnapshotAsync(s);
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));

        await CancelAsync(s, returns[0]);

        var afterCancel = await SnapshotAsync(s);
        Assert.Equal(beforeCancel, afterCancel);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, afterCancel.Refusal);
        Assert.Equal(1, afterCancel.LiveReturns);
        Assert.NotEqual(ReleaseStatus.Cancelled,
            (await s.Db.Context.ShipmentReleases.AsNoTracking().SingleAsync()).Status);

        var replacement = await AssertConfirmedReplacementAsync(s, returns[0], entry.Key);
        Assert.Contains(await s.Db.Context.ShipmentLoadMovements.AsNoTracking().ToListAsync(),
            m => m.MovementType == ShipmentLoadMovementType.Refused &&
                 m.Description.Contains("já foi embarcada de novo") && m.Description.Contains(replacement.InvoiceNumber!));
    }

    /// <summary>
    /// A substituta Confirmada é uma devolução da recusa como as outras: o "Cancelar" dela passa pela reabertura. Com o
    /// físico ainda andado, nasce outra substituta (o caminho para refazer o documento com o cadastro corrigido) e o
    /// saldo não muda.
    /// </summary>
    [Fact]
    public async Task Cancelling_the_confirmed_replacement_while_the_grain_is_still_reshipped_replaces_it_again()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        await ReshipAsync(s);
        var beforeCancel = await SnapshotAsync(s);
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));
        await CancelAsync(s, returns[0]);
        var first = await AssertConfirmedReplacementAsync(s, returns[0], entry.Key);

        await CancelAsync(s, first.Key);

        Assert.Equal(beforeCancel, await SnapshotAsync(s));
        await AssertConfirmedReplacementAsync(s, first.Key, entry.Key);
    }

    /// <summary>
    /// O cancelamento da NF-e própria autorizada (caminho antigo, ainda vale) e o "Cancelar" da nota pendente produzem a
    /// mesma substituta: Confirmada, com a nota pendente, e o saldo de antes do cancelamento.
    /// </summary>
    [Fact]
    public async Task Cancelling_an_authorized_nfe_with_the_grain_reshipped_also_replaces_with_a_confirmed_return()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        await ReshipAsync(s);
        await SetAsync(s, returns[0], i => i.NfeStatus = NfeStatus.Authorized);
        var beforeCancel = await SnapshotAsync(s);
        var entry = Assert.Single(await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn));

        await CancelService(s).EnsureCanCancelAsync(returns[0]);
        s.Db.Context.ChangeTracker.Clear();
        await SetAsync(s, returns[0], i => i.NfeStatus = NfeStatus.Cancelled);
        await CancelService(s).CancelAfterNfeAsync(returns[0], "tester");
        s.Db.Context.ChangeTracker.Clear();

        Assert.Equal(beforeCancel, await SnapshotAsync(s));
        await AssertConfirmedReplacementAsync(s, returns[0], entry.Key);
    }

    // ---- contabilização na substituição (GAC-1226; decisão do cliente em 30/11/2026: 610/620 só com a nota) ----

    private static SalesInvoicesCancelService AccountingCancelService(NfeLoadRefusalScenario s)
    {
        var accounting = Accounting.Postings.AccountingPostingServiceTests.Service(s.Db);
        return NfeLoadRefusalTestSeed.CancelService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db),
            NfeLoadRefusalTestSeed.Reopen(s.Db, accounting: accounting), accounting);
    }

    private static Task<List<JournalEntry>> JournalAsync(NfeLoadRefusalScenario s) =>
        s.Db.Context.JournalEntries.AsNoTracking().OrderBy(e => e.DocEntry).ToListAsync();

    [Fact]
    public async Task Replacing_a_return_that_never_had_a_note_posts_nothing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        await ReshipAsync(s);
        await Accounting.Postings.SalesReturnPostingTests.SeedAccountingAsync(s.Db);

        await AccountingCancelService(s).ExecuteAsync(returns[0], "tester");
        s.Db.Context.ChangeTracker.Clear();

        await AssertConfirmedReplacementAsync(s, returns[0], (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Single().Key);
        Assert.Empty(await JournalAsync(s));
    }

    [Fact]
    public async Task Replacing_a_return_whose_nfe_was_posted_reverses_it_and_the_replacement_posts_nothing()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Warehouse, NfeLoadRefusalTestSeed.DestinationWarehouse);
        await ReshipAsync(s);
        await Accounting.Postings.SalesReturnPostingTests.SeedAccountingAsync(s.Db);
        await SetAsync(s, returns[0], i => { i.NfeStatus = NfeStatus.Authorized; i.NfeAuthorizedAt = new DateTime(2026, 10, 2, 10, 0, 0); });
        var issued = await s.Db.Context.SalesInvoices.SingleAsync(i => i.Key == returns[0]);
        await SalesInvoiceAccountingPosting.PostAsync(s.Db, Accounting.Postings.AccountingPostingServiceTests.Service(s.Db), issued,
            await s.Db.Context.SalesInvoicesItems.Where(l => l.SalesInvoiceKey == issued.Key).ToListAsync(), "tester");
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await SetAsync(s, returns[0], i => i.NfeStatus = NfeStatus.Cancelled);

        await AccountingCancelService(s).CancelAfterNfeAsync(returns[0], "tester");
        s.Db.Context.ChangeTracker.Clear();

        var replacement = await AssertConfirmedReplacementAsync(s, returns[0],
            (await EntriesAsync(s, StorageTransactionType.SalesShipmentReturn)).Single().Key);
        var journal = await JournalAsync(s);
        Assert.Equal(["610", "620", "630", "620"], journal.Select(e => e.StandardPostingCode));
        Assert.All(journal, e => Assert.Equal(returns[0].ToString(), e.SourceDocumentKey));
        Assert.DoesNotContain(journal, e => e.SourceDocumentKey == replacement.Key.ToString());
    }

    /// <summary>Refaturamento com o volume já faturado de novo: mesma substituição, saldo de antes do cancelamento.</summary>
    [Fact]
    public async Task Rebilled_load_keeps_the_refusal_and_replaces_with_a_confirmed_return()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        await RebillAsync(s);
        var beforeCancel = await SnapshotAsync(s);
        Assert.Equal(decimal.Zero, beforeCancel.Balances.LoadAvailable);

        await CancelAsync(s, returns[0]);

        Assert.Equal(beforeCancel, await SnapshotAsync(s));
        await AssertConfirmedReplacementAsync(s, returns[0], expectedEntryKey: null);
    }

    /// <summary>
    /// SAPB1: a substituta segue a regra da Task 2 — a natureza vem do SAP e a devolução mantém a da venda. Sem natureza
    /// de devolução cadastrada, a montagem do STANDALONE recusaria.
    /// </summary>
    [Fact]
    public async Task Sapb1_replacement_keeps_the_sale_usage()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0]);
        (await s.Db.Context.Usages.SingleAsync(u => u.Name == "Venda de grãos")).ReturnUsageCode = null;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        var saleUsage = (await s.Db.Context.SalesInvoicesItems.AsNoTracking()
            .SingleAsync(i => i.SalesInvoiceKey == s.SaleKeys[0])).UsageCode;

        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling, erp: "SAPB1");
        await RebillAsync(s);
        var beforeCancel = await SnapshotAsync(s);

        await CancelAsync(s, returns[0], erp: "SAPB1");

        Assert.Equal(beforeCancel, await SnapshotAsync(s));
        var replacement = await AssertConfirmedReplacementAsync(s, returns[0], expectedEntryKey: null);
        Assert.Equal(saleUsage, replacement.Items.Single().UsageCode);
    }

    [Fact]
    public async Task Return_with_the_customer_note_informed_is_refused_without_changing_anything()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        await SetAsync(s, returns[0], i => i.TaxDocumentIssuedByThirdParty = true);
        var before = await SnapshotAsync(s);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelService(s).ExecuteAsync(returns[0], "tester"));

        Assert.Equal("Remova a nota informada antes de cancelar a devolução.", ex.Message);
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(before, await SnapshotAsync(s));
        Assert.Equal(InvoiceStatus.Confirmed, (await InvoiceAsync(s, returns[0])).InvoiceStatus);
    }

    /// <summary>NF-e autorizada ou em processamento: as travas de hoje, sem tocar em nada.</summary>
    [Theory]
    [InlineData(NfeStatus.Authorized, NfeLockRules.AuthorizedCancelMessage)]
    [InlineData(NfeStatus.Processing, NfeLockRules.ProcessingMessage)]
    public async Task Return_with_authorized_or_processing_nfe_keeps_today_rule(NfeStatus nfe, string message)
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        await SetAsync(s, returns[0], i => i.NfeStatus = nfe);
        var before = await SnapshotAsync(s);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelService(s).ExecuteAsync(returns[0], "tester"));

        Assert.Equal(message, ex.Message);
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(before, await SnapshotAsync(s));
    }

    /// <summary>
    /// Substituta Pendente gravada antes do deploy (o cancelamento da NF-e a criava assim): ela ainda não movimentou
    /// saldo e continua sem sair por cancelamento — a trava de hoje.
    /// </summary>
    [Fact]
    public async Task Legacy_pending_replacement_still_cannot_be_cancelled()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var returns = await RefuseAsync(s, 10_000m, RefusalDestination.Rebilling);
        await SetAsync(s, returns[0], i => i.InvoiceStatus = InvoiceStatus.Pending);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelService(s).ExecuteAsync(returns[0], "tester"));

        Assert.StartsWith("Esta devolução substitui a NF-e cancelada da recusa da carga CG000001", ex.Message);
    }

    /// <summary>Spec §6.5 vale para toda devolução marcada para nota: a do "Devolver" com nota informada também é recusada.</summary>
    [Fact]
    public async Task Devolver_return_with_the_customer_note_informed_is_refused()
    {
        var s = await NfeReturnTestSeed.SeedAsync();
        var created = await NfeReturnTestSeed.CreateReturnAsync(s, 10_000m);
        await NfeLoadRefusalTestSeed.ConfirmService(s.Sale.Db).ExecuteAsync(created.Key, "tester");
        var invoice = await s.Sale.Db.Context.SalesInvoices.SingleAsync(i => i.Key == created.Key);
        invoice.TaxDocumentIssuedByThirdParty = true;
        await s.Sale.Db.SaveChangesAsync();
        s.Sale.Db.Context.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.CancelService(s.Sale.Db).ExecuteAsync(created.Key, "tester"));

        Assert.Equal("Remova a nota informada antes de cancelar a devolução.", ex.Message);
        Assert.Equal(InvoiceStatus.Confirmed,
            (await s.Sale.Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == created.Key)).InvoiceStatus);
    }

    /// <summary>O volume liberado pela devolução já foi faturado de novo em outro documento da carga.</summary>
    private static async Task RebillAsync(NfeLoadRefusalScenario s)
    {
        var rebill = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = NfeTestSeed.CardCode, CardName = "CLIENTE BA LTDA",
            InvoiceType = SalesInvoiceType.Normal, InvoiceStatus = InvoiceStatus.Pending, InvoiceNumber = "000009999",
            ShipmentLoadKey = s.Load.Key,
        };
        rebill.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG",
            Quantity = 10_000m, UnitPrice = 2m,
        });
        s.Db.Context.SalesInvoices.Add(rebill);
        await s.Db.SaveChangesAsync();
        await ShipmentLoadsRecalculateInvoicedService.RecalculateAsync(s.Db.Context, s.Load.Key, excludedInvoiceKeys: null);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    // ---------------------------------------------------------------- financeiro da devolução de recusa (rodada residual 2, Q3)

    /// <summary>
    /// A venda com contrato e o firme dela (natureza que gera financeiro: o firme é sincronizado como em SAPB1, onde toda
    /// natureza conta). Devolve o firme e o serviço de sincronização para os serviços da recusa e do cancelamento.
    /// </summary>
    private static async Task<(FinancialDocument Firm, SiagroB1.Application.Services.Financials.FinancialDocumentsSalesFirmSyncService Sync)>
        WithSaleFirmAsync(NfeLoadRefusalScenario s)
    {
        var contract = SiagroB1.Application.Tests.SalesContracts.SalesContractsAllocationTestSupport.NewContract(
            1_000_000m, cardCode: NfeTestSeed.CardCode);
        s.Db.Context.SalesContracts.Add(contract);
        var line = await s.Db.Context.SalesInvoicesItems.SingleAsync(i => i.SalesInvoiceKey == s.SaleKeys[0]);
        line.SalesContractKey = contract.Key;
        await s.Db.SaveChangesAsync();

        var sync = FinancialDocumentTestServices.SalesFirmSync(s.Db, erp: "SAPB1");
        await sync.EnqueueSyncAsync([line.Key!.Value], "ana");
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        var firm = await s.Db.Context.FinancialDocuments.AsNoTracking()
            .SingleAsync(d => d.OriginKey == line.Key && d.Nature == FinancialDocumentNature.Firm);
        return (firm, sync);
    }

    private static async Task<List<Guid>> RefuseWithFirmAsync(NfeLoadRefusalScenario s,
        SiagroB1.Application.Services.Financials.FinancialDocumentsSalesFirmSyncService sync, decimal quantity,
        RefusalDestination destination, string? warehouse = null)
    {
        await NfeLoadRefusalTestSeed.RefuseService(s.Db, salesFirmSync: sync)
            .ExecuteAsync(Request(s, quantity, destination, warehouse), "tester");
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus == InvoiceStatus.Confirmed)
            .OrderBy(i => i.InvoiceNumber).Select(i => i.Key).ToListAsync();
    }

    private static async Task CancelWithFirmAsync(NfeLoadRefusalScenario s,
        SiagroB1.Application.Services.Financials.FinancialDocumentsSalesFirmSyncService sync, Guid returnKey)
    {
        await NfeLoadRefusalTestSeed.CancelService(s.Db, NfeLoadRefusalTestSeed.Complete(s.Db),
                NfeLoadRefusalTestSeed.Reopen(s.Db, salesFirmSync: sync), salesFirmSync: sync)
            .ExecuteAsync(returnKey, "tester");
        s.Db.Context.ChangeTracker.Clear();
    }

    private static Task<List<FinancialDocument>> ReturnTitlesAsync(NfeLoadRefusalScenario s, Guid returnKey) =>
        s.Db.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.SalesInvoiceKey == returnKey && d.Nature == FinancialDocumentNature.SalesReturn).ToListAsync();

    private static async Task<decimal> FirmSettledAsync(NfeLoadRefusalScenario s, Guid firmKey) =>
        (await s.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.Key == firmKey)).SettledAmount;

    [Fact]
    public async Task Cancelling_a_refusal_return_with_the_automatic_netting_undoes_the_refusal_and_the_netting()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var (firm, sync) = await WithSaleFirmAsync(s);
        var returns = await RefuseWithFirmAsync(s, sync, 10_000m, RefusalDestination.Rebilling);
        var refund = Assert.Single(await ReturnTitlesAsync(s, returns[0]));
        Assert.Equal(refund.NetAmount, refund.SettledAmount);
        Assert.Equal(refund.NetAmount, await FirmSettledAsync(s, firm.Key));

        await CancelWithFirmAsync(s, sync, returns[0]);

        var after = await SnapshotAsync(s);
        Assert.Equal(ShipmentLoadRefusalStatus.Cancelled, after.Refusal);
        Assert.Equal(0, after.LiveReturns);
        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(await ReturnTitlesAsync(s, returns[0])).Status);
        Assert.Equal(0m, await FirmSettledAsync(s, firm.Key));
    }

    [Fact]
    public async Task Replacement_of_a_reshipped_refusal_return_nets_the_reopened_firm_again()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var (firm, sync) = await WithSaleFirmAsync(s);
        var returns = await RefuseWithFirmAsync(s, sync, 10_000m, RefusalDestination.Warehouse,
            NfeLoadRefusalTestSeed.DestinationWarehouse);
        var refund = Assert.Single(await ReturnTitlesAsync(s, returns[0]));
        await ReshipAsync(s);

        await CancelWithFirmAsync(s, sync, returns[0]);

        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(await ReturnTitlesAsync(s, returns[0])).Status);
        var replacement = Assert.Single(await s.Db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus == InvoiceStatus.Confirmed).ToListAsync());
        var newRefund = Assert.Single(await ReturnTitlesAsync(s, replacement.Key));
        Assert.Equal(newRefund.NetAmount, newRefund.SettledAmount);
        // O firme reaberto pela anulação da compensação antiga é compensado de novo pela substituta: o mesmo valor.
        Assert.Equal(refund.NetAmount, await FirmSettledAsync(s, firm.Key));
        var nettings = await s.Db.Context.FinancialSettlements.AsNoTracking()
            .Where(x => x.FinancialDocumentKey == firm.Key && x.Origin == FinancialSettlementOrigin.Netting).ToListAsync();
        Assert.Equal(2, nettings.Count);
        Assert.Single(nettings, n => !s.Db.Context.FinancialSettlements.Any(r => r.ReversedSettlementKey == n.Key));
    }

    [Fact]
    public async Task Refusal_return_with_a_partial_receipt_on_the_sale_firm_is_refused()
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        var (firm, sync) = await WithSaleFirmAsync(s);
        var returns = await RefuseWithFirmAsync(s, sync, 10_000m, RefusalDestination.Rebilling);
        s.Db.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, SettlementDate = DateTime.Today, Amount = 1_000m,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        var number = (await InvoiceAsync(s, returns[0])).InvoiceNumber;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => CancelWithFirmAsync(s, sync, returns[0]));

        Assert.Equal($"O título {firm.Code} da venda possui baixa financeira: estorne a baixa antes de cancelar a devolução {number}.",
            ex.Message);
        Assert.Equal(ShipmentLoadRefusalStatus.Completed, (await SnapshotAsync(s)).Refusal);
    }
}
