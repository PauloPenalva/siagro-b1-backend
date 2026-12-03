using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// Rodada residual R2 (teste no SAP real, 01/12/2026): a devolução acompanhada nasce confirmada com o título dela
/// (natureza devolução) compensado AUTOMATICAMENTE contra o firme da linha de origem (encontro de contas, regra 9). Essa
/// compensação não impede o cancelamento da devolução: o cancelamento a estorna (par inteiro) e cancela o título da
/// devolução, devolvendo o saldo ao firme da venda. Baixa de verdade continua barrando com a mensagem de sempre.
/// </summary>
public class SalesReturnAutoNettingCancelTests
{
    private sealed record Scenario(
        SalesFirmReceivableSeed Seed, SalesInvoice Return, SalesInvoiceItem ReturnLine, FinancialDocument Firm,
        FinancialDocument Refund);

    /// <summary>Venda confirmada (firme 90.000) e devolução marcada para nota de 100 KG confirmada (título 9.000 compensado).</summary>
    private static async Task<Scenario> NettedReturnAsync()
    {
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var (origin, originLine) = await seed.ConfirmedAsync();
        var firm = Assert.Single(await seed.TitlesOfAsync(originLine));
        var (returnInvoice, returnLine) = await seed.AddInvoiceAsync(quantity: 100m, type: SalesInvoiceType.Return,
            originInvoiceKey: origin.Key, originItemKey: originLine.Key, number: "DS000002");
        var tracked = await seed.Context.SalesInvoices.SingleAsync(i => i.Key == returnInvoice.Key);
        tracked.IsNfeReturn = true;
        tracked.TaxDocumentNumber = null;
        tracked.TaxDocumentSeries = null;
        await seed.Context.SaveChangesAsync();
        await seed.Confirm().ExecuteAsync(returnInvoice.Key, "ana");
        seed.Context.ChangeTracker.Clear();

        var refund = Assert.Single(await seed.TitlesOfAsync(returnLine));
        Assert.Equal(9_000m, refund.SettledAmount);
        Assert.Equal(9_000m, (await seed.ReloadAsync(firm.Key)).SettledAmount);
        return new Scenario(seed, returnInvoice, returnLine, firm, refund);
    }

    private static async Task<List<FinancialSettlement>> SettlementsAsync(Scenario s) =>
        await s.Seed.Context.FinancialSettlements.AsNoTracking()
            .Where(x => x.FinancialDocumentKey == s.Refund.Key || x.FinancialDocumentKey == s.Firm.Key)
            .ToListAsync();

    /// <summary>Títulos coerentes: devolução cancelada, firme com o saldo de volta, nenhuma compensação viva.</summary>
    private static async Task AssertUndoneAsync(Scenario s)
    {
        s.Seed.Context.ChangeTracker.Clear();
        var saved = await s.Seed.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Return.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);

        var refund = await s.Seed.ReloadAsync(s.Refund.Key);
        Assert.Equal(FinancialDocumentStatus.Canceled, refund.Status);
        var firm = await s.Seed.ReloadAsync(s.Firm.Key);
        Assert.Equal(0m, firm.SettledAmount);
        Assert.Equal(firm.NetAmount, firm.OpenAmount);

        var settlements = await SettlementsAsync(s);
        var nettings = settlements.Where(x => x.Origin == FinancialSettlementOrigin.Netting).ToList();
        Assert.Equal(2, nettings.Count);
        Assert.All(nettings, n => Assert.Single(settlements, r => r.ReversedSettlementKey == n.Key));
        Assert.Equal(2, settlements.Count(x => x.Origin == FinancialSettlementOrigin.Reversal));
    }

    [Fact]
    public async Task Cancelling_a_return_with_the_note_pending_undoes_the_automatic_netting()
    {
        var s = await NettedReturnAsync();

        await s.Seed.Cancel().ExecuteAsync(s.Return.Key, "bia");

        await AssertUndoneAsync(s);
    }

    [Fact]
    public async Task Dry_run_before_the_sefaz_accepts_the_automatic_netting()
    {
        var s = await NettedReturnAsync();

        await s.Seed.Cancel().EnsureCanCancelAsync(s.Return.Key);

        Assert.Equal(9_000m, (await s.Seed.ReloadAsync(s.Refund.Key)).SettledAmount); // ensaio não muda nada
    }

    [Fact]
    public async Task Cancelling_after_the_own_nfe_was_cancelled_undoes_the_automatic_netting()
    {
        var s = await NettedReturnAsync();
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == s.Return.Key);
        tracked.NfeStatus = NfeStatus.Cancelled;
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();

        await s.Seed.Cancel().CancelAfterNfeAsync(s.Return.Key, "bia");

        await AssertUndoneAsync(s);
    }

    /// <summary>SAPB1: devolução cuja NF-e própria saiu no SAP (esboço e nota de crédito gravados).</summary>
    private static async Task MarkIssuedInSapAsync(Scenario s, NfeStatus nfe)
    {
        var tracked = await s.Seed.Context.SalesInvoices.SingleAsync(i => i.Key == s.Return.Key);
        tracked.SapDraftEntry = 131424;
        tracked.SapDocEntry = 18788;
        tracked.NfeStatus = nfe;
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Sapb1_dry_run_of_the_taxplus_cancellation_accepts_the_automatic_netting()
    {
        // O caso do SAP real (000002443): o ensaio de SapSalesInvoiceCancelService barrava antes do TaxPlus.
        var s = await NettedReturnAsync();
        await MarkIssuedInSapAsync(s, NfeStatus.Authorized);

        await s.Seed.Cancel().EnsureCanCancelAsync(s.Return.Key, sapIssuedCancellation: true);
    }

    [Fact]
    public async Task Sapb1_final_step_after_the_credit_memo_was_cancelled_undoes_the_automatic_netting()
    {
        // Passo final do cancelamento pelo Siagro em SAPB1 e acompanhamento da sincronização: CancelAfterNfeAsync.
        var s = await NettedReturnAsync();
        await MarkIssuedInSapAsync(s, NfeStatus.Cancelled);

        await s.Seed.Cancel().CancelAfterNfeAsync(s.Return.Key, "SAP");

        await AssertUndoneAsync(s);
    }

    [Fact]
    public async Task Sync_entry_for_a_credit_memo_cancelled_in_sap_undoes_the_automatic_netting()
    {
        var s = await NettedReturnAsync();
        await MarkIssuedInSapAsync(s, NfeStatus.None);

        await s.Seed.Cancel().CancelForSapCancelledCreditMemoAsync(s.Return.Key, 18788, "SAP");

        await AssertUndoneAsync(s);
    }

    [Fact]
    public async Task A_real_settlement_on_the_return_title_still_refuses_with_the_usual_message()
    {
        var s = await NettedReturnAsync();
        s.Seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = s.Refund.Key, SettlementDate = DateTime.Today, Amount = 10m,
            Origin = FinancialSettlementOrigin.Manual, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await s.Seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(s.Seed.Context, s.Refund.Key);
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();

        var error = await Assert.ThrowsAsync<DefaultException>(() => s.Seed.Cancel().ExecuteAsync(s.Return.Key, "bia"));

        Assert.Equal($"O documento DS000002 possui baixa financeira (título {s.Refund.Code}). Cancelamento não permitido.",
            error.Message);
        Assert.DoesNotContain(await SettlementsAsync(s), x => x.Origin == FinancialSettlementOrigin.Reversal);
    }

    [Fact]
    public async Task Netting_already_reversed_is_not_reversed_twice()
    {
        var s = await NettedReturnAsync();
        var netting = (await SettlementsAsync(s))
            .First(x => x.FinancialDocumentKey == s.Refund.Key && x.Origin == FinancialSettlementOrigin.Netting);
        await new FinancialDocumentsReverseSettlementService(s.Seed.Db).ExecuteAsync(netting.Key, "teste", "ana");
        s.Seed.Context.ChangeTracker.Clear();

        await s.Seed.Cancel().ExecuteAsync(s.Return.Key, "bia");

        await AssertUndoneAsync(s);
    }

    // ---------------------------------------------------------------- decisão do usuário 01/12 (rodada residual 2, Q1/Q2)

    private static async Task AddFirmSettlementAsync(Scenario s, decimal amount, FinancialSettlementOrigin origin,
        bool reversed = false)
    {
        var line = new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = s.Firm.Key, SettlementDate = DateTime.Today, Amount = amount,
            Origin = origin, CreatedAt = DateTime.Now, CreatedBy = "ana",
        };
        s.Seed.Context.FinancialSettlements.Add(line);
        if (reversed)
            s.Seed.Context.FinancialSettlements.Add(
                FinancialDocumentsReverseSettlementService.Mirror(line, "teste", "ana"));
        await s.Seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(s.Seed.Context, s.Firm.Key);
        await s.Seed.Context.SaveChangesAsync();
        s.Seed.Context.ChangeTracker.Clear();
    }

    private static string RealSettlementMessage(Scenario s) =>
        $"O título {s.Firm.Code} da venda possui baixa financeira: estorne a baixa antes de cancelar a devolução DS000002.";

    /// <summary>Recusa no ensaio (antes de SEFAZ/TaxPlus/SAP) e no passo final, sem estornar nada.</summary>
    private static async Task AssertRefusedEverywhereAsync(Scenario s, string message)
    {
        var dryRun = await Assert.ThrowsAsync<DefaultException>(() => s.Seed.Cancel().EnsureCanCancelAsync(s.Return.Key));
        Assert.Equal(message, dryRun.Message);
        var sapDryRun = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Seed.Cancel().EnsureCanCancelAsync(s.Return.Key, sapIssuedCancellation: true));
        Assert.Equal(message, sapDryRun.Message);
        var final = await Assert.ThrowsAsync<DefaultException>(() => s.Seed.Cancel().ExecuteAsync(s.Return.Key, "bia"));
        Assert.Equal(message, final.Message);

        s.Seed.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Confirmed,
            (await s.Seed.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == s.Return.Key)).InvoiceStatus);
        Assert.DoesNotContain(await SettlementsAsync(s),
            x => x.Origin == FinancialSettlementOrigin.Reversal && x.FinancialDocumentKey == s.Refund.Key);
        Assert.NotEqual(FinancialDocumentStatus.Canceled, (await s.Seed.ReloadAsync(s.Refund.Key)).Status);
    }

    [Fact]
    public async Task Q1_firm_composed_in_a_provisional_refuses_naming_both_titles()
    {
        var s = await NettedReturnAsync();
        await s.Seed.ComposeAsync(await s.Seed.ReloadAsync(s.Firm.Key));
        s.Seed.Context.ChangeTracker.Clear();
        var provisional = await s.Seed.ReloadAsync(s.Seed.Provisional.Key);

        await AssertRefusedEverywhereAsync(s,
            $"O título {s.Firm.Code} da venda está composto no título {provisional.Code}: desfaça a composição antes de " +
            "cancelar a devolução DS000002.");
    }

    [Fact]
    public async Task Q2_partial_receipt_on_the_firm_refuses()
    {
        var s = await NettedReturnAsync();
        await AddFirmSettlementAsync(s, 1_000m, FinancialSettlementOrigin.Manual);

        await AssertRefusedEverywhereAsync(s, RealSettlementMessage(s));
    }

    [Theory]
    [InlineData(FinancialSettlementOrigin.Dation)]
    [InlineData(FinancialSettlementOrigin.Netting)]
    public async Task Q2_dation_or_netting_with_another_title_on_the_firm_refuses(FinancialSettlementOrigin origin)
    {
        var s = await NettedReturnAsync();
        await AddFirmSettlementAsync(s, 500m, origin);

        await AssertRefusedEverywhereAsync(s, RealSettlementMessage(s));
    }

    [Fact]
    public async Task Q2_settlement_already_reversed_on_the_firm_does_not_count()
    {
        var s = await NettedReturnAsync();
        await AddFirmSettlementAsync(s, 1_000m, FinancialSettlementOrigin.Manual, reversed: true);

        await s.Seed.Cancel().ExecuteAsync(s.Return.Key, "bia");

        s.Seed.Context.ChangeTracker.Clear();
        Assert.Equal(FinancialDocumentStatus.Canceled, (await s.Seed.ReloadAsync(s.Refund.Key)).Status);
        Assert.Equal(0m, (await s.Seed.ReloadAsync(s.Firm.Key)).SettledAmount);
    }

    [Fact]
    public async Task Plain_sale_keeps_refusing_a_settled_firm()
    {
        // A exceção é só da compensação automática da devolução: a venda com firme baixado continua barrada.
        var seed = await SalesFirmReceivableSeed.CreateAsync();
        var (sale, line) = await seed.ConfirmedAsync();
        var firm = Assert.Single(await seed.TitlesOfAsync(line));
        seed.Context.FinancialSettlements.Add(new FinancialSettlement
        {
            Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, SettlementDate = DateTime.Today, Amount = 10m,
            Origin = FinancialSettlementOrigin.Netting, CreatedAt = DateTime.Now, CreatedBy = "ana",
        });
        await seed.Context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(seed.Context, firm.Key);
        await seed.Context.SaveChangesAsync();
        seed.Context.ChangeTracker.Clear();

        var error = await Assert.ThrowsAsync<DefaultException>(() => seed.Cancel().ExecuteAsync(sale.Key, "bia"));

        Assert.Contains("possui baixa financeira", error.Message);
    }
}
