using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// GAC-1226 parte A (spec 2026-12-21 §7): o título é do DOCUMENTO, nunca do rateio. A devolução fiscal própria gera
/// título de devolução repartido pelos contratos do ledger da LINHA DE ORIGEM, nas proporções do volume líquido dela, e
/// compensa sozinho o firme dessa linha; o cancelamento desfaz a compensação. SAPB1 (toda natureza conta como "gera").
/// NF de origem: 100 t a R$ 1.000,00 = R$ 100.000,00, ledger 60 t no VC-1 e 40 t no VC-2.
/// </summary>
public class FinancialDocumentsFiscalAdjustmentTests
{
    private sealed record Scenario(
        SalesFirmReceivableSeed Seed, SalesContract Second, SalesInvoice Origin, SalesInvoiceItem OriginLine);

    private static async Task<Scenario> OriginAsync(bool ledger = true, bool firm = true)
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync(erp: "SAPB1");
        var second = await seed.AddContractAsync("VC-2");
        var (origin, originLine) = await seed.AddInvoiceAsync(100m, 1_000m, status: InvoiceStatus.Confirmed);
        if (ledger)
        {
            await seed.AllocateAsync(originLine, seed.Contract, 60m);
            await seed.AllocateAsync(originLine, second, 40m);
        }

        if (firm)
            await seed.SyncAsync(originLine);
        seed.Context.ChangeTracker.Clear();
        return new Scenario(seed, second, origin, originLine);
    }

    /// <summary>Devolução fiscal Pendente de 10 t, sem contrato na linha, confirmada pelo serviço real.</summary>
    private static async Task<(SalesInvoice Invoice, SalesInvoiceItem Line)> ConfirmedFiscalReturnAsync(Scenario s,
        decimal quantity = 10m, DateTime? date = null)
    {
        var (invoice, line) = await s.Seed.AddInvoiceAsync(quantity, 1_000m, withContract: false,
            type: SalesInvoiceType.FiscalReturn, originInvoiceKey: s.Origin.Key, originItemKey: s.OriginLine.Key,
            number: "DS000002");
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
        tracked.IsNfeReturn = true;
        if (date is { } d)
            tracked.InvoiceDate = d;
        await s.Seed.Context.SaveChangesAsync();

        await s.Seed.Confirm(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "ana");
        s.Seed.Context.ChangeTracker.Clear();
        return (invoice, line);
    }

    private static FinancialDocumentsSalesNoContractService NoContract(SalesFirmReceivableSeed seed) =>
        FinancialDocumentTestServices.SalesNoContract(seed.Db, seed.Numbers, seed.Erp);

    private static async Task<List<FinancialDocument>> FirmsAsync(Scenario s) =>
        (await s.Seed.TitlesOfAsync(s.OriginLine)).OrderBy(t => t.NetAmount).ToList();

    [Fact]
    public async Task Fiscal_return_splits_by_origin_ledger_and_nets_firm()
    {
        var s = await OriginAsync();
        Assert.Equal(new[] { 40_000m, 60_000m }, (await FirmsAsync(s)).Select(t => t.NetAmount));

        var (invoice, line) = await ConfirmedFiscalReturnAsync(s);

        var refunds = (await s.Seed.TitlesOfAsync(line)).OrderBy(t => t.NetAmount).ToList();
        Assert.Equal(new[] { (s.Second.Key, 4_000m), (s.Seed.Contract.Key, 6_000m) },
            refunds.Select(t => (t.SalesContractKey!.Value, t.NetAmount)));
        Assert.All(refunds, t =>
        {
            Assert.Equal(FinancialDocumentNature.SalesReturn, t.Nature);
            Assert.Equal(FinancialDocumentStatus.Settled, t.Status);
            Assert.Equal(invoice.Key, t.SalesInvoiceKey);
        });

        var firms = await FirmsAsync(s);
        Assert.Equal(new[] { (s.Second.Key, 4_000m), (s.Seed.Contract.Key, 6_000m) },
            firms.Select(t => (t.SalesContractKey!.Value, t.SettledAmount)));

        // Só fiscal: nenhuma alocação nem título sem contrato.
        Assert.False(await s.Seed.Context.SalesContractsAllocations.AnyAsync(a => a.SalesInvoiceItemKey == line.Key));
        Assert.False(await s.Seed.Context.FinancialDocuments.AnyAsync(d =>
            d.OriginType == FinancialDocumentOrigin.SalesInvoiceNoContract && d.OriginKey == invoice.Key));
    }

    [Fact]
    public async Task Fiscal_return_cancel_undoes_netting()
    {
        var s = await OriginAsync();
        var (invoice, line) = await ConfirmedFiscalReturnAsync(s);

        await s.Seed.Cancel(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "bia");

        s.Seed.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Cancelled,
            (await s.Seed.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == invoice.Key)).InvoiceStatus);
        var refunds = await s.Seed.TitlesOfAsync(line, includeCanceled: true);
        Assert.Equal(2, refunds.Count);
        Assert.All(refunds, t => Assert.Equal(FinancialDocumentStatus.Canceled, t.Status));
        Assert.All(await FirmsAsync(s), t =>
        {
            Assert.Equal(0m, t.SettledAmount);
            Assert.Equal(t.NetAmount, t.OpenAmount);
        });

        var keys = refunds.Select(r => r.Key).ToList();
        var nettings = await s.Seed.Context.FinancialSettlements.AsNoTracking()
            .Where(x => keys.Contains(x.FinancialDocumentKey) && x.Origin == FinancialSettlementOrigin.Netting)
            .ToListAsync();
        Assert.Equal(2, nettings.Count);
        Assert.All(nettings, n => Assert.True(s.Seed.Context.FinancialSettlements.Any(r => r.ReversedSettlementKey == n.Key)));
    }

    [Fact]
    public async Task Fiscal_return_cancel_refused_when_origin_firm_has_a_real_settlement()
    {
        var s = await OriginAsync();
        var (invoice, _) = await ConfirmedFiscalReturnAsync(s);
        var firm = (await FirmsAsync(s)).Last();
        s.Seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, SettlementDate = DateTime.Today, Amount = 1_000m,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await s.Seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(s.Seed.Context, firm.Key);
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Seed.Cancel(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "bia"));

        Assert.Equal(
            $"O título {firm.Code} da venda possui baixa financeira: estorne a baixa antes de cancelar a devolução DS000002.",
            e.Message);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Fiscal_return_without_origin_ledger_or_firm_creates_no_title(bool ledger, bool firm)
    {
        var s = await OriginAsync(ledger, firm);

        var (_, line) = await ConfirmedFiscalReturnAsync(s);

        Assert.Empty(await s.Seed.TitlesOfAsync(line, includeCanceled: true));
    }

    // ---------------------------------------------------------------- T6 da revisão final: data, resíduo, ledger negativo

    /// <summary>Origem com ledger escolhido (linhas assinadas), firme sincronizado depois do ledger inteiro.</summary>
    private static async Task<Scenario> OriginWithLedgerAsync(Func<Scenario, Task> ledger)
    {
        var s = await OriginAsync(ledger: false, firm: false);
        await ledger(s);
        await s.Seed.SyncAsync(s.OriginLine);
        s.Seed.Context.ChangeTracker.Clear();
        return s;
    }

    [Fact]
    public async Task Fiscal_return_title_is_dated_and_due_on_the_return_date()
    {
        var s = await OriginAsync();

        var (_, line) = await ConfirmedFiscalReturnAsync(s, date: new DateTime(2026, 11, 3));

        Assert.All(await s.Seed.TitlesOfAsync(line), t =>
            Assert.Equal((new DateTime(2026, 11, 3), new DateTime(2026, 11, 3)), (t.DocumentDate, t.DueDate)));
    }

    /// <summary>
    /// R$ 100,00 em três terços que não fecham (33,333 / 33,333 / 33,334 t): R$ 33,33 cada e o centavo que sobra vai para
    /// a MAIOR parte (o VC-3), não para o contrato da linha (VC-1); a soma é o documento, ao centavo.
    /// </summary>
    [Fact]
    public async Task Fiscal_return_split_puts_the_rounding_cent_on_the_largest_share()
    {
        SalesContract third = null!;
        var s = await OriginWithLedgerAsync(async s =>
        {
            third = await s.Seed.AddContractAsync("VC-3");
            await s.Seed.AllocateAsync(s.OriginLine, s.Seed.Contract, 33.333m);
            await s.Seed.AllocateAsync(s.OriginLine, s.Second, 33.333m);
            await s.Seed.AllocateAsync(s.OriginLine, third, 33.334m);
        });

        var (_, line) = await ConfirmedFiscalReturnAsync(s, quantity: 0.1m);

        var stored = await s.Seed.Context.SalesInvoicesItems.AsNoTracking().SingleAsync(i => i.Key == line.Key);
        var refunds = await s.Seed.TitlesOfAsync(line);
        Assert.Equal(100m, stored.GrandTotal);
        Assert.Equal(stored.GrandTotal, refunds.Sum(t => t.NetAmount));
        Assert.Equal(
            new[] { (s.Seed.Contract.Key, 33.33m), (s.Second.Key, 33.33m), (third.Key, 33.34m) }.OrderBy(x => x.Item1),
            refunds.Select(t => (t.SalesContractKey!.Value, t.NetAmount)).OrderBy(x => x.Item1));
    }

    /// <summary>
    /// Ledger com linhas negativas (realocação): vale o líquido por contrato. VC-1 60 − 20 = 40 t, VC-2 40 + 20 = 60 t, VC-3
    /// 10 − 10 = 0 t (fora). R$ 10.000,00 → 4.000 / 6.000, nada no VC-3.
    /// </summary>
    [Fact]
    public async Task Fiscal_return_split_uses_the_net_origin_ledger_with_negative_rows()
    {
        SalesContract third = null!;
        var s = await OriginWithLedgerAsync(async s =>
        {
            third = await s.Seed.AddContractAsync("VC-3");
            await s.Seed.AllocateAsync(s.OriginLine, s.Seed.Contract, 60m);
            await s.Seed.AllocateAsync(s.OriginLine, s.Second, 40m);
            await s.Seed.AllocateAsync(s.OriginLine, third, 10m);
            await s.Seed.AllocateAsync(s.OriginLine, third, -10m, SalesContractAllocationOrigin.Reallocation);
            await s.Seed.AllocateAsync(s.OriginLine, s.Seed.Contract, -20m, SalesContractAllocationOrigin.Reallocation);
            await s.Seed.AllocateAsync(s.OriginLine, s.Second, 20m, SalesContractAllocationOrigin.Reallocation);
        });

        var (_, line) = await ConfirmedFiscalReturnAsync(s);

        var refunds = await s.Seed.TitlesOfAsync(line);
        Assert.Equal(
            new[] { (s.Seed.Contract.Key, 4_000m), (s.Second.Key, 6_000m) }.OrderBy(x => x.Item1),
            refunds.Select(t => (t.SalesContractKey!.Value, t.NetAmount)).OrderBy(x => x.Item1));
        Assert.DoesNotContain(refunds, t => t.SalesContractKey == third.Key);
    }

    // ---------------------------------------------------------------- complemento (rodada 2, decisão de 22/12)

    /// <summary>Condição de pagamento do SAP (GroupNum da OCTG): -1 = "À Vista". Nunca existe na tabela local.</summary>
    private const int SapCondition = -1;

    private static readonly DateTime InvoiceDate = new(2026, 10, 15);

    /// <summary>Complemento Pendente de uma linha sem contrato, confirmado pelo serviço real (SAPB1).</summary>
    private static async Task<(SalesInvoice Invoice, SalesInvoiceItem Line)> ConfirmedComplementAsync(Scenario s,
        decimal amount = 10_000m, bool valueOnly = true, int? condition = SapCondition)
    {
        var (invoice, line) = await s.Seed.AddInvoiceAsync(1m, amount, withContract: false,
            type: SalesInvoiceType.Complement, originInvoiceKey: s.Origin.Key, originItemKey: s.OriginLine.Key,
            number: "DS000002");
        var tracked = await s.Seed.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == invoice.Key);
        tracked.PaymentConditionCode = condition;
        tracked.Items.Single().ValueOnly = valueOnly;
        await s.Seed.Context.SaveChangesAsync();

        await s.Seed.Confirm(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "ana");
        s.Seed.Context.ChangeTracker.Clear();
        return (invoice, line);
    }

    private static Task<List<FinancialDocument>> NoContractTitlesAsync(Scenario s, SalesInvoice invoice) =>
        s.Seed.Context.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.SalesInvoiceNoContract && d.OriginKey == invoice.Key)
            .ToListAsync();

    [Fact]
    public async Task Complement_creates_no_contract_receivables()
    {
        var s = await OriginAsync();

        var (invoice, line) = await ConfirmedComplementAsync(s);

        var title = Assert.Single(await NoContractTitlesAsync(s, invoice));
        Assert.Equal((10_000m, InvoiceDate, FinancialDocumentNature.Firm, FinancialDocumentStatus.Open),
            (title.NetAmount, title.DueDate, title.Nature, title.Status));
        Assert.Null(title.SalesContractKey);
        Assert.Equal(invoice.Key, title.SalesInvoiceKey);
        Assert.Empty(await s.Seed.TitlesOfAsync(line, includeCanceled: true));
        Assert.False(await s.Seed.Context.SalesContractsAllocations.AnyAsync(a => a.SalesInvoiceItemKey == line.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complement_title_carries_the_full_amount(bool valueOnly)
    {
        var s = await OriginAsync();

        var (invoice, _) = await ConfirmedComplementAsync(s, 1_234.56m, valueOnly);

        Assert.Equal(1_234.56m, Assert.Single(await NoContractTitlesAsync(s, invoice)).NetAmount);
    }

    [Fact]
    public async Task Complement_cancel_cancels_titles()
    {
        var s = await OriginAsync();
        var (invoice, _) = await ConfirmedComplementAsync(s);

        await s.Seed.Cancel(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "bia");

        s.Seed.Context.ChangeTracker.Clear();
        var title = Assert.Single(await NoContractTitlesAsync(s, invoice));
        Assert.Equal(FinancialDocumentStatus.Canceled, title.Status);
        Assert.Equal(FinancialDocumentsSalesFirmSyncService.DocumentUndoneReason, title.CancellationReason);
    }

    [Fact]
    public async Task Complement_cancel_refused_when_settled()
    {
        var s = await OriginAsync();
        var (invoice, _) = await ConfirmedComplementAsync(s);
        var title = Assert.Single(await NoContractTitlesAsync(s, invoice));
        s.Seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = title.Key, SettlementDate = DateTime.Today, Amount = 100m,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await s.Seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(s.Seed.Context, title.Key);
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Seed.Cancel(salesNoContract: NoContract(s.Seed)).ExecuteAsync(invoice.Key, "bia"));

        Assert.Equal($"O documento DS000002 possui baixa financeira (título {title.Code}). Cancelamento não permitido.",
            e.Message);
        s.Seed.Context.ChangeTracker.Clear();
        Assert.NotEqual(FinancialDocumentStatus.Canceled, (await s.Seed.ReloadAsync(title.Key)).Status);
    }

    // ---------------------------------------------------------------- condição de pagamento por modo (rodada 2)

    [Fact]
    public async Task Sapb1_normal_without_contract_is_one_title_due_on_the_invoice_date()
    {
        // Antes: o GroupNum do SAP era procurado na tabela local e a confirmação lançava "A condição de pagamento -1 do
        // documento não existe mais". Agora (decisão de 22/12): uma parcela do valor inteiro, na data do documento.
        var f = await FinancialDocumentsSalesNoContractTests.Fixture.CreateAsync(erp: "SAPB1", cutover: null);
        var invoice = await f.NoContractInvoiceAsync(condition: SapCondition);

        await f.ConfirmAsync(invoice);

        var title = Assert.Single(await f.TitlesAsync(invoice));
        Assert.Equal((1_000m, InvoiceDate, 1), (title.NetAmount, title.DueDate, title.InstallmentNumber));
    }

    [Fact]
    public async Task Sapb1_never_matches_a_local_condition_with_the_same_code()
    {
        var f = await FinancialDocumentsSalesNoContractTests.Fixture.CreateAsync(erp: "SAPB1", cutover: null);
        var localCode = await f.AddConditionAsync("30,60");
        var invoice = await f.NoContractInvoiceAsync(condition: localCode);

        await f.ConfirmAsync(invoice);

        var title = Assert.Single(await f.TitlesAsync(invoice));
        Assert.Equal((1_000m, InvoiceDate), (title.NetAmount, title.DueDate));
    }

    [Fact]
    public async Task Standalone_keeps_installments_by_the_local_condition()
    {
        var f = await FinancialDocumentsSalesNoContractTests.Fixture.CreateAsync(erp: "STANDALONE", cutover: null);
        var invoice = await f.NoContractInvoiceAsync(condition: await f.AddConditionAsync("30,60"));

        await f.ConfirmAsync(invoice);

        var titles = await f.TitlesAsync(invoice);
        Assert.Equal(new[] { (500m, InvoiceDate.AddDays(30)), (500m, InvoiceDate.AddDays(60)) },
            titles.Select(t => (t.NetAmount, t.DueDate)));
    }

    [Fact]
    public async Task Normal_sem_carga_e_Return_inalterados()
    {
        // Venda avulsa com contrato: firme da linha; devolução física: título de devolução compensado, como antes.
        var s = await OriginAsync(ledger: true, firm: false);
        var (sale, saleLine) = await s.Seed.AddInvoiceAsync(10m, 1_000m, number: "DS000003");
        await s.Seed.Confirm(salesNoContract: NoContract(s.Seed)).ExecuteAsync(sale.Key, "ana");
        var firm = Assert.Single(await s.Seed.TitlesOfAsync(saleLine));
        Assert.Equal((FinancialDocumentNature.Firm, 10_000m), (firm.Nature, firm.NetAmount));

        var (ret, retLine) = await s.Seed.AddInvoiceAsync(1m, 1_000m, type: SalesInvoiceType.Return,
            originInvoiceKey: sale.Key, originItemKey: saleLine.Key, number: "DS000004");
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == ret.Key);
        tracked.IsNfeReturn = true;
        tracked.TaxDocumentNumber = null;
        tracked.TaxDocumentSeries = null;
        await s.Seed.Context.SaveChangesAsync();
        await s.Seed.Confirm(salesNoContract: NoContract(s.Seed)).ExecuteAsync(ret.Key, "ana");
        s.Seed.Context.ChangeTracker.Clear();

        var refund = Assert.Single(await s.Seed.TitlesOfAsync(retLine));
        Assert.Equal((FinancialDocumentNature.SalesReturn, 1_000m, 1_000m), (refund.Nature, refund.NetAmount, refund.SettledAmount));
        Assert.Equal(1_000m, (await s.Seed.ReloadAsync(firm.Key)).SettledAmount);

        await s.Seed.Cancel(salesNoContract: NoContract(s.Seed)).ExecuteAsync(ret.Key, "bia");
        s.Seed.Context.ChangeTracker.Clear();
        Assert.Equal(0m, (await s.Seed.ReloadAsync(firm.Key)).SettledAmount);
        Assert.Equal(FinancialDocumentStatus.Canceled, (await s.Seed.ReloadAsync(refund.Key)).Status);
    }

    // ---------------------------------------------------------------- realocação da entrega (I5 da revisão final)

    private static async Task ReallocateAsync(Scenario s, decimal volume)
    {
        await s.Seed.AllocateAsync(s.OriginLine, s.Seed.Contract, -volume, SalesContractAllocationOrigin.Reallocation);
        await s.Seed.AllocateAsync(s.OriginLine, s.Second, volume, SalesContractAllocationOrigin.Reallocation);
        s.Seed.Context.ChangeTracker.Clear();
    }

    private static async Task SettleManuallyAsync(Scenario s, FinancialDocument firm, decimal amount)
    {
        s.Seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, SettlementDate = DateTime.Today, Amount = amount,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await s.Seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(s.Seed.Context, firm.Key);
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();
    }

    private static Task<DefaultException> ReallocationRefusedAsync(Scenario s) =>
        Assert.ThrowsAsync<DefaultException>(() =>
            s.Seed.Sync().EnqueueSyncAsync([s.OriginLine.Key!.Value], "ana", SalesFirmSyncTrigger.Reallocation));

    /// <summary>
    /// A compensação automática da devolução fiscal prende o firme da entrega: realocar entre contratos é recusado (não
    /// muda), mas a mensagem diz o que fazer — cancelar a devolução fiscal, que desfaz a compensação. Não há "estornar".
    /// </summary>
    [Fact]
    public async Task Reallocation_blocked_by_the_fiscal_return_netting_names_the_fiscal_return()
    {
        var s = await OriginAsync();
        var (invoice, _) = await ConfirmedFiscalReturnAsync(s);
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
        tracked.TaxDocumentNumber = "7002";
        await s.Seed.Context.SaveChangesAsync();
        await ReallocateAsync(s, 10m);
        var firms = await FirmsAsync(s);

        var e = await ReallocationRefusedAsync(s);

        Assert.Contains(e.Message, firms.Select(f =>
            $"O título {f.Code} da linha realocada não pode mudar porque a entrega tem a devolução fiscal 7002 " +
            "compensada no título: cancele a devolução fiscal antes de realocar."));
    }

    /// <summary>Com outra baixa além da compensação da devolução fiscal, cancelar a devolução não basta: a mensagem de sempre.</summary>
    [Fact]
    public async Task Reallocation_blocked_by_another_settlement_besides_the_fiscal_return_keeps_the_old_message()
    {
        var s = await OriginAsync();
        await ConfirmedFiscalReturnAsync(s);
        foreach (var firm in await FirmsAsync(s))
            await SettleManuallyAsync(s, firm, 1_000m);
        await ReallocateAsync(s, 10m);
        var firms = await FirmsAsync(s);

        var e = await ReallocationRefusedAsync(s);

        Assert.Contains(e.Message, firms.Select(f =>
            $"O título {f.Code} da linha realocada já tem baixa por dação ou encontro de contas: estorne-a antes de realocar."));
    }

    [Fact]
    public async Task Reallocation_blocked_by_a_settlement_without_fiscal_return_keeps_the_old_message()
    {
        var s = await OriginAsync();
        foreach (var firm in await FirmsAsync(s))
            await SettleManuallyAsync(s, firm, 1_000m);
        await ReallocateAsync(s, 10m);
        var firms = await FirmsAsync(s);

        var e = await ReallocationRefusedAsync(s);

        Assert.Contains(e.Message, firms.Select(f =>
            $"O título {f.Code} da linha realocada já tem baixa por dação ou encontro de contas: estorne-a antes de realocar."));
    }
}
