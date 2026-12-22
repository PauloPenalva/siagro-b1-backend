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
        decimal quantity = 10m)
    {
        var (invoice, line) = await s.Seed.AddInvoiceAsync(quantity, 1_000m, withContract: false,
            type: SalesInvoiceType.FiscalReturn, originInvoiceKey: s.Origin.Key, originItemKey: s.OriginLine.Key,
            number: "DS000002");
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
        tracked.IsNfeReturn = true;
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
}
