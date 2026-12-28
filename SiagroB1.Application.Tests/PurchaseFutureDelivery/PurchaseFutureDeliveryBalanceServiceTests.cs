using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Domain.Dtos.PurchaseFutureDeliverySituation;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>
/// GAC-1226 parte B, spec §8 e §14: faturado × remetido × a remeter de cada linha da NF mãe e a situação dela. A mãe
/// padrão tem 100.000 kg a R$ 2,00, vinculada inteira ao contrato PC-1.
/// </summary>
public class PurchaseFutureDeliveryBalanceServiceTests
{
    // ---------- montagem ----------

    private static PurchaseFutureDeliveryBalanceService Service(PurchaseCoverageSeed seed, string erp = "SAPB1") =>
        new(seed.FreshContext(), TestConfiguration.Erp(erp));

    private static PurchaseCoverageSummaryService Summary(PurchaseCoverageSeed seed, string erp = "SAPB1") =>
        new(seed.FreshContext(), TestConfiguration.Erp(erp), new PurchaseCoverageCarrierResolver(seed.Db));

    private static async Task<(PurchaseCoverageSeed Seed, PurchaseInvoice Mother, PurchaseInvoiceItem Line)> ScenarioAsync(
        decimal kg = 100_000m)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line, _) = await seed.AddLinkedMotherAsync(seed.Contract1, kg);
        return (seed, mother, line);
    }

    /// <summary>Remessa com a linha apontando a linha da mãe, como as regras gravam.</summary>
    private static async Task<PurchaseInvoice> RemitAsync(PurchaseCoverageSeed seed, PurchaseInvoice mother, PurchaseInvoiceItem? origin,
        decimal kg, InvoiceStatus status = InvoiceStatus.Confirmed, Action<PurchaseInvoice, PurchaseInvoiceItem>? change = null)
    {
        var (invoice, line) = await seed.AddRemittanceAsync(mother, kg);
        invoice.InvoiceStatus = status;
        line.PurchaseInvoiceItemOriginKey = origin?.Key;
        change?.Invoke(invoice, line);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static async Task<PurchaseInvoiceItem> AddLineAsync(PurchaseCoverageSeed seed, PurchaseInvoice invoice, decimal kg,
        string itemCode = "MILHO", Guid? origin = null)
    {
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoice.Key, ItemCode = itemCode, ItemName = itemCode, UnitOfMeasureCode = "KG",
            Quantity = kg, UnitPrice = 2m, PurchaseInvoiceItemOriginKey = origin,
        };
        seed.Db.Context.PurchaseInvoicesItems.Add(line);
        await seed.Db.SaveChangesAsync();
        return line;
    }

    private static async Task SetStatusAsync(PurchaseCoverageSeed seed, PurchaseContract contract, ContractStatus status)
    {
        contract.Status = status;
        await seed.Db.SaveChangesAsync();
    }

    private static async Task<PurchaseFutureDeliveryBalance> BalanceAsync(PurchaseCoverageSeed seed, PurchaseInvoice mother) =>
        (await Service(seed).ForMotherAsync(mother.Key))!;

    private static async Task<PurchaseFutureDeliverySituation> SituationAsync(PurchaseCoverageSeed seed, PurchaseInvoice mother) =>
        (await BalanceAsync(seed, mother)).Situation;

    // ---------- critérios de aceite ----------

    [Fact]
    public async Task Sixty_of_a_hundred_tons_with_the_contract_open_is_in_progress()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((mother.Key, mother.TaxDocumentNumber, InProgress, false),
            (balance.MotherKey, balance.MotherNumber, balance.Situation, balance.ClosedManually));
        Assert.Equal(new PurchaseFutureDeliveryLineBalance(line.Key!.Value, PurchaseCoverageSeed.Product,
            100_000m, 200_000m, 60_000m, 120_000m, 40_000m, 80_000m), Assert.Single(balance.Lines));
    }

    [Fact]
    public async Task Closing_the_contract_turns_the_shortage_into_a_pending_return_and_reopening_undoes_it()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);

        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);
        var closed = await BalanceAsync(seed, mother);
        Assert.Equal((PendingReturn, 40_000m, 80_000m),
            (closed.Situation, closed.Lines.Single().BalanceKg, closed.Lines.Single().BalanceAmount));

        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Approved);
        Assert.Equal(InProgress, await SituationAsync(seed, mother));
    }

    [Fact]
    public async Task Five_tons_above_the_mother_is_a_pending_complement()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);
        await RemitAsync(seed, mother, line, 45_000m);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((PendingComplement, -5_000m, -10_000m),
            (balance.Situation, balance.Lines.Single().BalanceKg, balance.Lines.Single().BalanceAmount));
        // A sobra vale na hora: o contrato encerrado não a transforma em devolução.
        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);
        Assert.Equal(PendingComplement, await SituationAsync(seed, mother));
    }

    [Theory]
    [InlineData(2.1, false, PendingComplement, -10_000)]
    [InlineData(1.9, false, InProgress, 10_000)]
    [InlineData(1.9, true, PendingReturn, 10_000)]
    [InlineData(2.0, true, Complete, 0)]
    public async Task Closed_kg_with_another_price_is_still_pending_in_money(decimal price, bool contractClosed,
        PurchaseFutureDeliverySituation expected, decimal balanceAmount)
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 100_000m, change: (_, l) => l.UnitPrice = price);
        if (contractClosed)
            await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((expected, 0m, balanceAmount),
            (balance.Situation, balance.Lines.Single().BalanceKg, balance.Lines.Single().BalanceAmount));
    }

    /// <summary>A tolerância é 0,001 kg e R$ 0,01, inclusive, para os dois lados; as duas têm de valer.</summary>
    [Theory]
    [InlineData(99_999.999, 0, Complete)]
    [InlineData(100_000.001, 0, Complete)]
    [InlineData(99_999.998, 0, InProgress)]
    [InlineData(100_000.002, 0, PendingComplement)]
    [InlineData(100_000, 0.01, Complete)]
    [InlineData(100_000, -0.01, Complete)]
    [InlineData(100_000, 0.02, PendingComplement)]
    [InlineData(100_000, -0.02, InProgress)]
    public async Task Tolerances_are_inclusive(decimal kg, decimal extraAmount, PurchaseFutureDeliverySituation expected)
    {
        var (seed, mother, line) = await ScenarioAsync();
        // R$ exatos: o total da linha é o do kg cheio mais a diferença do caso.
        await RemitAsync(seed, mother, line, kg, change: (_, l) =>
        {
            l.UnitPrice = 0m;
            l.ComplementAmount = 200_000m + extraAmount;
        });

        Assert.Equal(expected, await SituationAsync(seed, mother));
    }

    // ---------- o que conta como remetido ----------

    [Fact]
    public async Task Pending_and_cancelled_remittances_are_listed_but_do_not_count()
    {
        var (seed, mother, line) = await ScenarioAsync();
        var pending = await RemitAsync(seed, mother, line, 10_000m, InvoiceStatus.Pending);
        var cancelled = await RemitAsync(seed, mother, line, 20_000m, InvoiceStatus.Cancelled);
        var deadNfe = await RemitAsync(seed, mother, line, 30_000m, change: (i, _) => i.NfeStatus = NfeStatus.Cancelled);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((NoRemittance, 0m, 100_000m), (balance.Situation, balance.Lines.Single().RemittedKg, balance.Lines.Single().BalanceKg));
        Assert.Equal(
            [
                (pending.Key, pending.TaxDocumentNumber, pending.IssueDate, InvoiceStatus.Pending, 10_000m, 20_000m),
                (cancelled.Key, cancelled.TaxDocumentNumber, cancelled.IssueDate, InvoiceStatus.Cancelled, 20_000m, 40_000m),
                (deadNfe.Key, deadNfe.TaxDocumentNumber, deadNfe.IssueDate, InvoiceStatus.Confirmed, 30_000m, 60_000m),
            ],
            balance.Remittances.Select(r => (r.Key, r.Number, r.IssueDate, r.Status, r.Kg, r.Amount)));
    }

    /// <summary>Só remessa consome a mãe: a devolução usa os mesmos ponteiros.</summary>
    [Fact]
    public async Task Another_document_pointing_at_the_mother_is_not_a_remittance()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 10_000m, change: (i, _) =>
        {
            i.FutureDeliveryRole = PurchaseFutureDeliveryRole.None;
            i.InvoiceType = PurchaseInvoiceType.Return;
        });

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal(NoRemittance, balance.Situation);
        Assert.Empty(balance.Remittances);
    }

    [Fact]
    public async Task Line_pointing_at_a_line_of_another_mother_does_not_count_for_this_one()
    {
        var (seed, mother, line) = await ScenarioAsync();
        var (_, otherLine, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 50_000m);
        await RemitAsync(seed, mother, line, 60_000m);
        await RemitAsync(seed, mother, otherLine, 40_000m);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((InProgress, 60_000m), (balance.Situation, balance.Lines.Single().RemittedKg));
        Assert.Equal([60_000m, 0m], balance.Remittances.Select(r => r.Kg));
    }

    [Fact]
    public async Task Kg_uses_the_commercial_factor_of_the_coverage_on_both_sides()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        seed.Db.Context.ItemComplements.Add(new ItemComplement
            { ItemCode = PurchaseCoverageSeed.Product, CommercialUnitOfMeasureCode = "SC", CommercialFactor = 60m });
        var (mother, line, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 1_000m);
        (line.UnitOfMeasureCode, line.UnitPrice) = ("SC", 120m);
        await RemitAsync(seed, mother, line, 30_000m);
        await RemitAsync(seed, mother, line, 500m, change: (_, l) => (l.UnitOfMeasureCode, l.UnitPrice) = ("SC", 120m));

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((Complete, 60_000m, 60_000m, 120_000m),
            (balance.Situation, balance.Lines.Single().InvoicedKg, balance.Lines.Single().RemittedKg, balance.Lines.Single().RemittedAmount));
    }

    /// <summary>Sem fator não se sabe o kg: a linha nunca conclui nem acusa sobra em kg; o R$ continua valendo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unit_without_a_kg_factor_never_completes_the_mother(bool onTheMother)
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 100_000m, change: (_, l) => (onTheMother ? line : l).UnitOfMeasureCode = "SC");

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((InProgress, 0m, 0m), (balance.Situation, balance.Lines.Single().BalanceKg, balance.Lines.Single().BalanceAmount));
    }

    // ---------- a pior linha ----------

    [Fact]
    public async Task The_worst_line_decides()
    {
        var (seed, mother, soy) = await ScenarioAsync();
        var corn = await AddLineAsync(seed, mother, 50_000m);
        var remittance = await RemitAsync(seed, mother, soy, 100_000m);
        Assert.Equal(InProgress, await SituationAsync(seed, mother));

        var remittedCorn = await AddLineAsync(seed, remittance, 50_000m, origin: corn.Key);
        Assert.Equal(Complete, await SituationAsync(seed, mother));

        remittedCorn.Quantity = 51_000m;
        await seed.Db.SaveChangesAsync();
        var balance = await BalanceAsync(seed, mother);
        Assert.Equal(PendingComplement, balance.Situation);
        Assert.Equal([("MILHO", -1_000m), ("SOJA", 0m)], balance.Lines.Select(l => (l.ItemCode, l.BalanceKg)));
        Assert.Equal(151_000m, Assert.Single(balance.Remittances).Kg);
    }

    /// <summary>Uma linha a maior e outra a menor, com o contrato encerrado: a sobra vem primeiro.</summary>
    [Fact]
    public async Task Over_remitted_line_wins_over_a_line_short_of_a_closed_contract()
    {
        var (seed, mother, soy) = await ScenarioAsync();
        await AddLineAsync(seed, mother, 50_000m);
        await RemitAsync(seed, mother, soy, 101_000m);
        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);

        Assert.Equal(PendingComplement, await SituationAsync(seed, mother));
    }

    // ---------- encerramento ----------

    [Fact]
    public async Task Two_contracts_need_both_closed()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await seed.AddLinkAsync(line, seed.Contract2, 1m, 2m, kind: FiscalCoverageKind.FutureDeliveryInvoice,
            status: FiscalCoverageStatus.Pending);
        await RemitAsync(seed, mother, line, 60_000m);

        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);
        Assert.Equal(InProgress, await SituationAsync(seed, mother));

        await SetStatusAsync(seed, seed.Contract2, ContractStatus.Finished);
        var closed = await BalanceAsync(seed, mother);
        // Dois vínculos não dobram a conta da mãe.
        Assert.Equal((PendingReturn, 40_000m, 80_000m),
            (closed.Situation, closed.Lines.Single().BalanceKg, closed.Lines.Single().BalanceAmount));
    }

    /// <summary>O cancelamento do contrato não estorna o vínculo da mãe: cancelado conta como encerrado.</summary>
    [Theory]
    [InlineData(ContractStatus.Canceled, null, 60_000, PendingReturn)]
    [InlineData(ContractStatus.Canceled, null, 0, PendingReturn)]
    [InlineData(ContractStatus.Finished, ContractStatus.Canceled, 60_000, PendingReturn)]
    [InlineData(ContractStatus.Canceled, ContractStatus.Approved, 60_000, InProgress)]
    [InlineData(ContractStatus.Canceled, ContractStatus.Approved, 0, NoRemittance)]
    public async Task Cancelled_contract_counts_as_closed(ContractStatus first, ContractStatus? second, decimal remitted,
        PurchaseFutureDeliverySituation expected)
    {
        var (seed, mother, line) = await ScenarioAsync();
        if (remitted > 0m)
            await RemitAsync(seed, mother, line, remitted);
        await SetStatusAsync(seed, seed.Contract1, first);
        if (second is { } status)
        {
            await seed.AddLinkAsync(line, seed.Contract2, 1m, 2m, kind: FiscalCoverageKind.FutureDeliveryInvoice);
            await SetStatusAsync(seed, seed.Contract2, status);
        }

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((expected, 100_000m - remitted), (balance.Situation, balance.Lines.Single().BalanceKg));
    }

    /// <summary>Nada remetido: aberta, é "Sem remessa"; encerrada, por contrato ou à mão, falta devolver tudo.</summary>
    [Theory]
    [InlineData(false, false, NoRemittance)]
    [InlineData(true, false, PendingReturn)]
    [InlineData(false, true, PendingReturn)]
    public async Task Mother_with_nothing_remitted_is_a_full_return_once_closed(bool contractClosed, bool closedByHand,
        PurchaseFutureDeliverySituation expected)
    {
        var (seed, mother, _) = await ScenarioAsync();
        mother.FutureDeliveryClosedAt = closedByHand ? DateTime.Now : null;
        await SetStatusAsync(seed, seed.Contract1, contractClosed ? ContractStatus.Finished : ContractStatus.Approved);

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((expected, 100_000m, 200_000m),
            (balance.Situation, balance.Lines.Single().BalanceKg, balance.Lines.Single().BalanceAmount));
    }

    [Fact]
    public async Task Reversed_links_do_not_keep_the_mother_open_nor_close_it()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract2, 1m, 2m, kind: FiscalCoverageKind.FutureDeliveryInvoice,
            status: FiscalCoverageStatus.Reversed);
        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);
        Assert.Equal(PendingReturn, await SituationAsync(seed, mother));

        // Só o vínculo do contrato aberto estornado e o do encerrado também: sem contrato coberto, segue em andamento.
        (await seed.Db.Context.FiscalCoverageLinks.SingleAsync(l => l.Key != link.Key)).Status = FiscalCoverageStatus.Reversed;
        await seed.Db.SaveChangesAsync();
        Assert.Equal(InProgress, await SituationAsync(seed, mother));
    }

    [Fact]
    public async Task Remittances_closed_by_hand_turn_the_shortage_into_a_pending_return_with_the_contract_open()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);
        var closedAt = new DateTime(2026, 12, 20, 10, 0, 0);
        (mother.FutureDeliveryClosedAt, mother.FutureDeliveryClosedBy, mother.FutureDeliveryClosedReason) = (closedAt, "ana", "acordo");
        await seed.Db.SaveChangesAsync();

        var balance = await BalanceAsync(seed, mother);

        Assert.Equal((PendingReturn, true, closedAt, "ana", "acordo"),
            (balance.Situation, balance.ClosedManually, balance.ClosedAt, balance.ClosedBy, balance.ClosedReason));
        Assert.Equal((40_000m, 80_000m), (balance.Lines.Single().BalanceKg, balance.Lines.Single().BalanceAmount));
    }

    /// <summary>Encerrar não cria pendência onde não falta nada.</summary>
    [Theory]
    [InlineData(100_000, Complete)]
    [InlineData(101_000, PendingComplement)]
    public async Task Closing_only_changes_a_shortage(decimal remitted, PurchaseFutureDeliverySituation expected)
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, remitted);
        mother.FutureDeliveryClosedAt = DateTime.Now;
        await SetStatusAsync(seed, seed.Contract1, ContractStatus.Finished);

        Assert.Equal(expected, await SituationAsync(seed, mother));
    }

    // ---------- contrato e lote ----------

    [Fact]
    public async Task Contract_lists_only_the_mothers_with_a_live_link_there()
    {
        var (seed, first, firstLine) = await ScenarioAsync();
        await RemitAsync(seed, first, firstLine, 100_000m);
        var (second, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 10_000m, FiscalCoverageStatus.Pending);
        await seed.AddLinkedMotherAsync(seed.Contract1, 20_000m, FiscalCoverageStatus.Reversed);
        await seed.AddLinkedMotherAsync(seed.Contract2, 30_000m);
        var (_, common) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(common, seed.Contract1, 30_000m, 60_000m);

        var balances = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal([(first.Key, Complete), (second.Key, NoRemittance)], balances.Select(b => (b.MotherKey, b.Situation)));
        Assert.Single(balances[0].Remittances);
        Assert.Empty(balances[1].Remittances);
    }

    [Fact]
    public async Task Lines_come_keyed_by_the_mother_line()
    {
        var (seed, first, firstLine) = await ScenarioAsync();
        var (second, secondLine, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 10_000m);
        await RemitAsync(seed, second, secondLine, 4_000m);

        var lines = await Service(seed).LinesAsync([first.Key, second.Key]);

        Assert.Equal(2, lines.Count);
        Assert.Equal(100_000m, lines[firstLine.Key!.Value].BalanceKg);
        Assert.Equal(6_000m, lines[secondLine.Key!.Value].BalanceKg);
        Assert.Empty(await Service(seed).LinesAsync([]));
    }

    // ---------- chave e recusas ----------

    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public async Task Without_the_feature_there_is_no_balance(string erp)
    {
        var (seed, mother, _) = await ScenarioAsync();
        if (erp == "SAPB1")
        {
            (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
            await seed.Db.SaveChangesAsync();
        }

        Assert.Null(await Service(seed, erp).ForMotherAsync(mother.Key));
        Assert.Null(await Service(seed, erp).ForMotherAsync(Guid.NewGuid()));
        Assert.Empty(await Service(seed, erp).ForContractAsync(seed.Contract1.Key));
        Assert.Null((await Summary(seed, erp).ForInvoiceAsync(mother.Key)).FutureDelivery);
        Assert.Empty((await Summary(seed, erp).ForContractAsync(seed.Contract1.Key)).FutureDelivery);
    }

    [Fact]
    public async Task Only_a_mother_has_a_balance()
    {
        var (seed, mother, line) = await ScenarioAsync();
        var remittance = await RemitAsync(seed, mother, line, 1_000m);

        var refusal = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).ForMotherAsync(remittance.Key));
        Assert.Equal("Este documento não é uma NF mãe de entrega futura.", refusal.Message);
        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).ForMotherAsync(Guid.NewGuid()));
    }

    // ---------- blocos da cobertura ----------

    [Fact]
    public async Task Document_section_shows_the_balance_of_the_mother_and_of_the_mother_of_a_remittance()
    {
        var (seed, mother, line) = await ScenarioAsync();
        var remittance = await RemitAsync(seed, mother, line, 60_000m);
        var orphan = await RemitAsync(seed, mother, null, 1m, change: (i, _) => i.PurchaseInvoiceOriginKey = null);
        var (common, _) = await seed.AddThirdPartyInvoiceAsync();

        foreach (var key in new[] { mother.Key, remittance.Key })
        {
            var shown = (await Summary(seed).ForInvoiceAsync(key)).FutureDelivery;
            Assert.Equal((mother.Key, InProgress, 40_000m), (shown!.MotherKey, shown.Situation, shown.Lines.Single().BalanceKg));
        }

        Assert.Null((await Summary(seed).ForInvoiceAsync(orphan.Key)).FutureDelivery);
        Assert.Null((await Summary(seed).ForInvoiceAsync(common.Key)).FutureDelivery);
    }

    /// <summary>A mãe cancelada não carrega cobertura (Carrier = None), mas a remessa dela ainda mostra de quem é o saldo.</summary>
    [Fact]
    public async Task Cancelled_mother_still_shows_its_balance()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);
        mother.InvoiceStatus = InvoiceStatus.Cancelled;
        await seed.Db.SaveChangesAsync();

        var summary = await Summary(seed).ForInvoiceAsync(mother.Key);

        Assert.Equal("None", summary.Carrier);
        Assert.Equal(mother.Key, summary.FutureDelivery!.MotherKey);
    }

    [Fact]
    public async Task Contract_section_lists_the_mothers()
    {
        var (seed, mother, line) = await ScenarioAsync();
        await RemitAsync(seed, mother, line, 60_000m);

        var summary = await Summary(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((mother.Key, InProgress), (Assert.Single(summary.FutureDelivery).MotherKey, summary.FutureDelivery[0].Situation));
        Assert.Empty((await Summary(seed).ForContractAsync(seed.Contract2.Key)).FutureDelivery);
    }
}
