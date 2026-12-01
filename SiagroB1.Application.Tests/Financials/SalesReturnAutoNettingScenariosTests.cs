using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// Rodada residual 2, Q3 (lacunas de teste da revisão de R2): duas devoluções da mesma venda, linha rateada em mais de um
/// contrato, lançamento contábil do estorno da compensação uma vez só, nova tentativa depois de falha no meio.
/// </summary>
public class SalesReturnAutoNettingScenariosTests
{
    /// <summary>Motor contábil que registra os estornos de baixa (527) e pode recusar o primeiro deles.</summary>
    private sealed class RecordingEngine : IAccountingPostingService
    {
        public List<string> ReversedSettlements { get; } = [];
        public bool FailFirstReversal { get; set; }

        public Task<JournalEntry?> PostAsync(string code, PostingContext context, string user, CancellationToken ct = default) =>
            Task.FromResult<JournalEntry?>(null);

        public Task<JournalEntry?> PostReversalAsync(string code, PostingContext context, string originalEvent, string user,
            CancellationToken ct = default)
        {
            if (code == "527")
            {
                if (FailFirstReversal)
                {
                    FailFirstReversal = false;
                    throw new DefaultException("LP do estorno de baixa com erro.");
                }

                ReversedSettlements.Add(context.DocumentKey);
            }

            return Task.FromResult<JournalEntry?>(null);
        }
    }

    private static async Task<(SalesInvoice Return, SalesInvoiceItem Line)> ConfirmedReturnAsync(
        SalesFirmReceivableSeed seed, SalesInvoice origin, SalesInvoiceItem originLine, decimal quantity, string number)
    {
        var (returnInvoice, returnLine) = await seed.AddInvoiceAsync(quantity: quantity, type: SalesInvoiceType.Return,
            originInvoiceKey: origin.Key, originItemKey: originLine.Key, number: number);
        var tracked = await seed.Context.SalesInvoices.SingleAsync(i => i.Key == returnInvoice.Key);
        tracked.IsNfeReturn = true;
        tracked.TaxDocumentNumber = null;
        tracked.TaxDocumentSeries = null;
        await seed.Context.SaveChangesAsync();
        await seed.Confirm().ExecuteAsync(returnInvoice.Key, "ana");
        seed.Context.ChangeTracker.Clear();
        return (returnInvoice, returnLine);
    }

    private static Task<List<FinancialSettlement>> SettlementsOfAsync(SalesFirmReceivableSeed seed, Guid documentKey) =>
        seed.Context.FinancialSettlements.AsNoTracking().Where(x => x.FinancialDocumentKey == documentKey).ToListAsync();

    [Fact]
    public async Task Two_returns_of_the_same_sale_each_undo_only_their_own_netting()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var (origin, originLine) = await seed.ConfirmedAsync();
        var firm = Assert.Single(await seed.TitlesOfAsync(originLine));
        var (first, firstLine) = await ConfirmedReturnAsync(seed, origin, originLine, 100m, "DS000002");
        var (_, secondLine) = await ConfirmedReturnAsync(seed, origin, originLine, 50m, "DS000003");
        Assert.Equal(13_500m, (await seed.ReloadAsync(firm.Key)).SettledAmount);

        // A compensação da outra devolução da mesma venda não é baixa para a regra Q2: o cancelamento segue.
        await seed.Cancel().ExecuteAsync(first.Key, "bia");

        seed.Context.ChangeTracker.Clear();
        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(await seed.TitlesOfAsync(firstLine, includeCanceled: true)).Status);
        var secondRefund = Assert.Single(await seed.TitlesOfAsync(secondLine));
        Assert.Equal(4_500m, secondRefund.SettledAmount);
        Assert.Equal(4_500m, (await seed.ReloadAsync(firm.Key)).SettledAmount);
        var secondNettings = await SettlementsOfAsync(seed, secondRefund.Key);
        Assert.DoesNotContain(secondNettings, x => x.Origin == FinancialSettlementOrigin.Reversal);
    }

    [Fact]
    public async Task Netting_reversal_is_posted_once_per_entry()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var (origin, originLine) = await seed.ConfirmedAsync();
        var (returnInvoice, returnLine) = await ConfirmedReturnAsync(seed, origin, originLine, 100m, "DS000002");
        var engine = new RecordingEngine();

        await seed.Cancel(accounting: engine).ExecuteAsync(returnInvoice.Key, "bia");

        // Duas pontas (devolução e firme), um 527 para cada, nenhum repetido.
        Assert.Equal(2, engine.ReversedSettlements.Count);
        Assert.Equal(2, engine.ReversedSettlements.Distinct().Count());
        seed.Context.ChangeTracker.Clear();
        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(await seed.TitlesOfAsync(returnLine, includeCanceled: true)).Status);
    }

    [Fact]
    public async Task Retry_after_a_failure_in_the_middle_reverses_the_netting_once()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var (origin, originLine) = await seed.ConfirmedAsync();
        var firm = Assert.Single(await seed.TitlesOfAsync(originLine));
        var (returnInvoice, returnLine) = await ConfirmedReturnAsync(seed, origin, originLine, 100m, "DS000002");
        var engine = new RecordingEngine { FailFirstReversal = true };

        // Rollback de verdade (o InMemory não desfaz): a falha no meio não deixa nada do cancelamento gravado.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            seed.Cancel(accounting: engine, transaction: new SnapshotRollbackUnitOfWork(seed.Db)).ExecuteAsync(returnInvoice.Key, "bia"));
        seed.Context.ChangeTracker.Clear(); // cada clique é uma requisição nova
        Assert.Equal(InvoiceStatus.Confirmed,
            (await seed.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == returnInvoice.Key)).InvoiceStatus);
        var refund = Assert.Single(await seed.TitlesOfAsync(returnLine));
        Assert.DoesNotContain(await SettlementsOfAsync(seed, refund.Key), x => x.Origin == FinancialSettlementOrigin.Reversal);

        await seed.Cancel(accounting: engine).ExecuteAsync(returnInvoice.Key, "bia");

        seed.Context.ChangeTracker.Clear();
        var settlements = (await SettlementsOfAsync(seed, refund.Key)).Concat(await SettlementsOfAsync(seed, firm.Key)).ToList();
        Assert.Equal(2, settlements.Count(x => x.Origin == FinancialSettlementOrigin.Reversal));
        Assert.All(settlements.Where(x => x.Origin == FinancialSettlementOrigin.Netting),
            n => Assert.Single(settlements, r => r.ReversedSettlementKey == n.Key));
        Assert.Equal(0m, (await seed.ReloadAsync(firm.Key)).SettledAmount);
        Assert.Equal(2, engine.ReversedSettlements.Count);
    }

    [Fact]
    public async Task Line_split_between_two_contracts_undoes_the_netting_in_each_contract()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var second = await seed.AddContractAsync("VC000002");
        var (origin, originLine) = await seed.AddInvoiceAsync();
        await seed.AllocateAsync(originLine, seed.Contract, 600m);
        await seed.AllocateAsync(originLine, second, 400m);
        await seed.Confirm().ExecuteAsync(origin.Key, "ana");
        seed.Context.ChangeTracker.Clear();
        var firms = await seed.TitlesOfAsync(originLine);
        Assert.Equal(2, firms.Count);

        var (returnInvoice, returnLine) = await seed.AddInvoiceAsync(quantity: 100m, type: SalesInvoiceType.Return,
            originInvoiceKey: origin.Key, originItemKey: originLine.Key, number: "DS000002");
        var tracked = await seed.Context.SalesInvoices.SingleAsync(i => i.Key == returnInvoice.Key);
        tracked.IsNfeReturn = true;
        tracked.TaxDocumentNumber = null;
        await seed.Context.SaveChangesAsync();
        await seed.AllocateAsync(returnLine, seed.Contract, -60m, SalesContractAllocationOrigin.Return);
        await seed.AllocateAsync(returnLine, second, -40m, SalesContractAllocationOrigin.Return);
        await seed.Confirm().ExecuteAsync(returnInvoice.Key, "ana");
        seed.Context.ChangeTracker.Clear();
        var refunds = await seed.TitlesOfAsync(returnLine);
        Assert.Equal(2, refunds.Count);
        Assert.All(refunds, r => Assert.Equal(r.NetAmount, r.SettledAmount));

        await seed.Cancel().ExecuteAsync(returnInvoice.Key, "bia");

        seed.Context.ChangeTracker.Clear();
        Assert.All(await seed.TitlesOfAsync(returnLine, includeCanceled: true),
            r => Assert.Equal(FinancialDocumentStatus.Canceled, r.Status));
        foreach (var firm in firms)
            Assert.Equal(0m, (await seed.ReloadAsync(firm.Key)).SettledAmount);
    }
}
