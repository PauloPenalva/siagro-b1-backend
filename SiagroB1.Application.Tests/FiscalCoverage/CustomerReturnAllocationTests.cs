using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte B, tarefa 3: rateio com sinais mistos da devolução do cliente (NF emitida pelo cliente). Kg e R$ chegam
/// com o efeito no Fiscal (negativo reduz, positivo aumenta) e a soma COM SINAL dos vínculos da linha fica em
/// [−teto, 0] (kg com tolerância de 0,001). O documento é gravado à mão: o serviço que o cria é de outra tarefa.
/// </summary>
public class CustomerReturnAllocationTests
{
    private const string User = "maria";

    private static IConfiguration Erp() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = "SAPB1" }).Build();

    private static FiscalAdjustmentLinksService Service(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageReverseLinkService Reverse(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static FiscalAdjustmentAllocation Alloc(SalesInvoice delivery, SalesContract contract, decimal kg, decimal amount) =>
        new(ItemOf(delivery), contract.Key, kg, amount);

    private static Task<SalesInvoice> DeliveryAsync(FiscalCoverageSeed seed, SalesContract contract) =>
        seed.InvoiceAsync(10_000m, contract, NfeStatus.Authorized);

    /// <summary>Devolução do cliente gravada à mão: NF do cliente com número e chave, confirmada; linha de 10.000 kg e R$ 9.000,00.</summary>
    private static async Task<SalesInvoice> CustomerReturnAsync(FiscalCoverageSeed seed, SalesInvoice origin)
    {
        var invoice = seed.NewInvoice(SalesInvoiceType.FiscalReturn, 10_000m);
        invoice.SalesInvoiceOriginKey = origin.Key;
        invoice.IsNfeReturn = true;
        invoice.TaxDocumentIssuedByThirdParty = true;
        invoice.TaxDocumentNumber = "123456";
        invoice.ChangeAccessKey(new string('1', 44));
        var item = FiscalCoverageSeed.NewLine(10_000m, 0.9m, seed.Contract45);
        item.SalesContractKey = null;
        invoice.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static async Task<List<FiscalCoverageLink>> LinksOfAsync(FiscalCoverageSeed seed, SalesInvoice document) =>
        (await seed.LinksAsync()).Where(l => l.SalesInvoiceItemKey == ItemOf(document)).ToList();

    private static async Task<DefaultException> RefusedAsync(Task<List<Guid>> call) => await Assert.ThrowsAsync<DefaultException>(() => call);

    private static async Task<(FiscalCoverageSeed Seed, SalesInvoice A, SalesInvoice B, SalesInvoice Document)> ScenarioAsync()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await DeliveryAsync(seed, seed.Contract45);
        var b = await DeliveryAsync(seed, seed.Contract46);
        return (seed, a, b, await CustomerReturnAsync(seed, a));
    }

    [Fact]
    public async Task Mixed_rows_closing_with_note_are_accepted()
    {
        var (seed, a, b, document) = await ScenarioAsync();

        var keys = await Service(seed).AddAsync(document.Key,
            [Alloc(a, seed.Contract45, -15_000m, -13_500m), Alloc(b, seed.Contract46, 5_000m, 4_500m)], User);

        Assert.Equal(2, keys.Count);
        var links = await LinksOfAsync(seed, document);
        var linkA = Assert.Single(links, l => l.DeliveryItemKey == ItemOf(a));
        var linkB = Assert.Single(links, l => l.DeliveryItemKey == ItemOf(b));
        Assert.Equal((-15_000m, -13_500m), (linkA.Quantity, linkA.Amount));
        Assert.Equal((5_000m, 4_500m), (linkB.Quantity, linkB.Amount));
        Assert.All(links, l => Assert.Equal((FiscalCoverageKind.FiscalReturn, FiscalCoverageOrigin.Manual, FiscalCoverageStatus.Active),
            (l.Kind, l.Origin, l.Status)));
        Assert.Equal(-10_000m, links.Sum(l => l.Quantity));
        Assert.Equal(-9_000m, links.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Signed_sum_below_minus_line_is_refused()
    {
        var (seed, a, _, document) = await ScenarioAsync();

        var e = await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, -12_000m, 0m)], User));

        Assert.Equal("O rateio da devolução do cliente precisa somar entre \u221210.000,000 kg e zero e entre \u2212R$ 9.000,00 e zero. " +
                     "Com este rateio: -12.000,000 kg e R$ 0,00.", e.Message);
        Assert.Empty(await LinksOfAsync(seed, document));

        var amount = await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, 0m, -9_000.01m)], User));
        Assert.Contains("Com este rateio: 0,000 kg e R$ -9.000,01.", amount.Message);
    }

    [Fact]
    public async Task Positive_sum_is_refused()
    {
        var (seed, a, _, document) = await ScenarioAsync();

        var kg = await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, 1m, 0m)], User));
        Assert.Contains("Com este rateio: 1,000 kg e R$ 0,00.", kg.Message);

        var amount = await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, 0m, 0.01m)], User));
        Assert.Contains("Com este rateio: 0,000 kg e R$ 0,01.", amount.Message);
        Assert.Empty(await LinksOfAsync(seed, document));
    }

    [Fact]
    public async Task Kg_and_amount_bounds_are_independent()
    {
        var (seed, a, _, document) = await ScenarioAsync();

        // kg dentro, R$ fora.
        await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, -5_000m, -9_500m)], User));
        // R$ dentro, kg fora.
        await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, -10_500m, -4_000m)], User));
        // kg positivo (fora) com R$ negativo (dentro).
        await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, 100m, -4_000m)], User));

        Assert.Empty(await LinksOfAsync(seed, document));
    }

    [Fact]
    public async Task Zero_zero_row_is_refused()
    {
        var (seed, a, b, document) = await ScenarioAsync();

        var e = await RefusedAsync(Service(seed).AddAsync(document.Key,
            [Alloc(a, seed.Contract45, -1_000m, -900m), Alloc(b, seed.Contract46, 0m, 0m)], User));
        Assert.Equal("Informe kg ou valor diferente de zero em cada entrega.", e.Message);

        // Linhas que repetem entrega e contrato somam: +1.000 e −1.000 dão zero e zero.
        var summed = await RefusedAsync(Service(seed).AddAsync(document.Key,
            [Alloc(a, seed.Contract45, -1_000m, -900m), Alloc(a, seed.Contract45, 1_000m, 900m)], User));
        Assert.Equal("Informe kg ou valor diferente de zero em cada entrega.", summed.Message);
        Assert.Empty(await LinksOfAsync(seed, document));
    }

    [Fact]
    public async Task Second_call_sees_first()
    {
        var (seed, a, b, document) = await ScenarioAsync();
        await Service(seed).AddAsync(document.Key, [Alloc(a, seed.Contract45, -6_000m, -5_400m)], User);

        var e = await RefusedAsync(Service(seed).AddAsync(document.Key, [Alloc(b, seed.Contract46, -5_000m, -4_500m)], User));
        Assert.Contains("Com este rateio: -11.000,000 kg e R$ -9.900,00.", e.Message);

        await Service(seed).AddAsync(document.Key, [Alloc(b, seed.Contract46, -4_000m, -3_600m)], User);
        Assert.Equal(-10_000m, (await LinksOfAsync(seed, document)).Sum(l => l.Quantity));
    }

    [Fact]
    public async Task Reversing_opposite_row_out_of_range_is_refused()
    {
        var (seed, a, b, document) = await ScenarioAsync();
        var keys = await Service(seed).AddAsync(document.Key,
            [Alloc(a, seed.Contract45, -15_000m, -13_500m), Alloc(b, seed.Contract46, 5_000m, 4_500m)], User);
        var positive = (await LinksOfAsync(seed, document)).Single(l => l.Quantity > 0).Key;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Reverse(seed).ExecuteAsync(positive, "Errado", User));

        Assert.Equal("Estornar este vínculo deixaria o rateio da devolução do cliente fora da NF: estorne antes os vínculos do outro sinal.",
            e.Message);
        Assert.Equal(2, keys.Count);
        Assert.All(await LinksOfAsync(seed, document), l => Assert.NotEqual(FiscalCoverageStatus.Reversed, l.Status));
    }

    [Fact]
    public async Task Reversing_in_range_is_accepted()
    {
        var (seed, a, b, document) = await ScenarioAsync();
        await Service(seed).AddAsync(document.Key,
            [Alloc(a, seed.Contract45, -6_000m, -5_400m), Alloc(b, seed.Contract46, -4_000m, -3_600m)], User);
        var first = (await LinksOfAsync(seed, document)).Single(l => l.DeliveryItemKey == ItemOf(a)).Key;

        await Reverse(seed).ExecuteAsync(first, "Entrega errada", User);

        var links = await LinksOfAsync(seed, document);
        Assert.Equal(FiscalCoverageStatus.Reversed, links.Single(l => l.Key == first).Status);
    }

    /// <summary>
    /// A guarda só recusa o estorno que TIRA a soma da NF: com a soma já fora (o sistema estornou o vínculo do outro sinal, ex.:
    /// entrega cancelada), o estorno manual passa, senão não haveria saída sem criar vínculo novo.
    /// </summary>
    [Fact]
    public async Task Manual_reversal_is_accepted_when_sum_is_already_out_of_range_after_system_reversal()
    {
        var (seed, a, b, document) = await ScenarioAsync();
        var c = await DeliveryAsync(seed, seed.Contract45);
        var db = seed.NewDb();
        FiscalCoverageLink Link(SalesInvoice delivery, decimal kg, decimal amount) => new()
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = ItemOf(document), SalesContractKey = seed.Contract45.Key,
            DeliveryItemKey = ItemOf(delivery), ShipmentLoadKey = seed.Load.Key, Quantity = kg, Amount = amount,
            Kind = FiscalCoverageKind.FiscalReturn, Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active,
            CreatedAt = DateTime.Now, CreatedBy = User,
        };
        var linkA = Link(a, -11_000m, -9_900m);
        var linkC = Link(c, -11_000m, -9_900m);
        var linkB = Link(b, 12_000m, 10_800m);
        db.Context.FiscalCoverageLinks.AddRange(linkA, linkC, linkB);
        await db.SaveChangesAsync();

        // Soma −10.000 kg e −R$ 9.000,00: dentro. O sistema estorna o vínculo de B (entrega cancelada): −22.000 kg, fora.
        var system = seed.NewDb();
        var tracked = await system.Context.FiscalCoverageLinks.SingleAsync(l => l.Key == linkB.Key);
        tracked.Status = FiscalCoverageStatus.Reversed;
        tracked.ReversedAt = DateTime.Now;
        tracked.ReversalReason = FiscalCoverageRules.DeliveryCancelledReason;
        await system.SaveChangesAsync();

        await Reverse(seed).ExecuteAsync(linkA.Key, "Entrega errada", User);

        var links = await LinksOfAsync(seed, document);
        Assert.Equal(FiscalCoverageStatus.Reversed, links.Single(l => l.Key == linkA.Key).Status);
    }

    // ---------------------------------------------------------------- regressão da parte A (o caminho de sinal único não muda)

    [Fact]
    public async Task Own_fiscal_return_still_refuses_negative_input()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.AddBagFactorAsync();
        var delivery = await DeliveryAsync(seed, seed.Contract45);
        var own = seed.NewInvoice(SalesInvoiceType.FiscalReturn, 1_000m);
        own.SalesInvoiceOriginKey = delivery.Key;
        var item = FiscalCoverageSeed.NewLine(1_000m, 2m, seed.Contract45);
        item.SalesContractKey = null;
        own.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(own);
        await seed.Db.SaveChangesAsync();

        var e = await RefusedAsync(Service(seed).AddAsync(own.Key, [Alloc(delivery, seed.Contract45, -1_000m, -2_000m)], User));

        Assert.Equal("Informe kg e valor positivos.", e.Message);
    }

    [Fact]
    public async Task Complement_still_uses_absolute_ceiling()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed, seed.Contract45);
        var complement = seed.NewInvoice(SalesInvoiceType.Complement, 0m);
        complement.SalesInvoiceOriginKey = delivery.Key;
        var item = FiscalCoverageSeed.NewLine(1m, 1_000m, seed.Contract45);
        item.SalesContractKey = null;
        item.ValueOnly = true;
        complement.AddItem(item);
        seed.Db.Context.SalesInvoices.Add(complement);
        await seed.Db.SaveChangesAsync();

        var e = await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000.01m)], User));
        Assert.StartsWith("O rateio passa do saldo do documento.", e.Message);

        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);
        Assert.Equal(1_000m, (await LinksOfAsync(seed, complement)).Sum(l => l.Amount));
    }
}
