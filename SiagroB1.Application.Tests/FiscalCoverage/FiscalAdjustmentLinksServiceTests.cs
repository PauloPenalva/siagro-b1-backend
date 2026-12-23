using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.2: rateio do complemento e da devolução fiscal sobre entregas por vínculos manuais. Kg e R$ independentes,
/// teto na linha do documento, sinal (complemento +, devolução fiscal −), Pendente até autorizar. Cenário da
/// <see cref="FiscalCoverageSeed"/>; "Ajustes fiscais" fica desligado (padrão): a chave só barra criar documento.
/// </summary>
public class FiscalAdjustmentLinksServiceTests
{
    private const string User = "maria";

    private static IConfiguration Erp(string erp = "SAPB1") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp }).Build();

    private static FiscalAdjustmentLinksService Service(FiscalCoverageSeed seed, string erp = "SAPB1") =>
        new(seed.NewDb().Context, Erp(erp), new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageReverseLinkService Reverse(FiscalCoverageSeed seed) =>
        new(seed.NewDb().Context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageSummaryService Summary(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        return new FiscalCoverageSummaryService(db.Context, new SalesContractsFixedVolumeService(db.Context), Erp(), new FakeUserPermissions());
    }

    private static Guid ItemOf(SalesInvoice invoice) => invoice.Items.Single().Key!.Value;

    private static FiscalAdjustmentAllocation Alloc(SalesInvoice delivery, SalesContract contract, decimal kg, decimal amount) =>
        new(ItemOf(delivery), contract.Key, kg, amount);

    /// <summary>Entrega da NF autorizada, no contrato, a R$ 2,00/kg ou ao preço dado.</summary>
    private static Task<SalesInvoice> DeliveryAsync(FiscalCoverageSeed seed, SalesContract? contract = null, decimal kg = 10_000m,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null) =>
        seed.InvoiceAsync(kg, contract ?? seed.Contract45, NfeStatus.Authorized, configure);

    /// <summary>Documento só fiscal confirmado, citando a NF de origem, de uma linha sem contrato.</summary>
    private static async Task<SalesInvoice> AdjustmentAsync(FiscalCoverageSeed seed, SalesInvoiceType type, SalesInvoice origin,
        decimal amount, decimal kg = 0m, bool valueOnly = true, NfeStatus nfeStatus = NfeStatus.None,
        Action<SalesInvoice, SalesInvoiceItem>? configure = null)
    {
        var invoice = seed.NewInvoice(type, kg, nfeStatus);
        invoice.SalesInvoiceOriginKey = origin.Key;
        var item = FiscalCoverageSeed.NewLine(valueOnly ? 1m : kg, valueOnly ? amount : amount / kg, seed.Contract45);
        item.SalesContractKey = null;
        item.ValueOnly = valueOnly;
        invoice.AddItem(item);
        configure?.Invoke(invoice, item);
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        return invoice;
    }

    private static Task<SalesInvoice> ComplementAsync(FiscalCoverageSeed seed, SalesInvoice origin, decimal amount,
        NfeStatus nfeStatus = NfeStatus.None, Action<SalesInvoice, SalesInvoiceItem>? configure = null) =>
        AdjustmentAsync(seed, SalesInvoiceType.Complement, origin, amount, nfeStatus: nfeStatus, configure: configure);

    /// <summary>Devolução fiscal de 1.000 kg a R$ 2,00 (teto 1.000 kg e R$ 2.000,00).</summary>
    private static Task<SalesInvoice> FiscalReturnAsync(FiscalCoverageSeed seed, SalesInvoice origin,
        NfeStatus nfeStatus = NfeStatus.None) =>
        AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, origin, 2_000m, kg: 1_000m, valueOnly: false, nfeStatus: nfeStatus);

    private static async Task AuthorizeAsync(FiscalCoverageSeed seed, SalesInvoice invoice)
    {
        var db = seed.NewDb();
        (await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key)).NfeStatus = NfeStatus.Authorized;
        await db.SaveChangesAsync();
    }

    private static async Task CloseAsync(FiscalCoverageSeed seed, SalesInvoice invoice, decimal delivered)
    {
        var db = seed.NewDb();
        var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == ItemOf(invoice));
        item.DeliveredQuantity = delivered;
        item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
        await db.SaveChangesAsync();
    }

    private static async Task<List<FiscalCoverageLink>> AdjustmentLinksAsync(FiscalCoverageSeed seed, SalesInvoice invoice) =>
        (await seed.LinksAsync()).Where(l => l.SalesInvoiceItemKey == ItemOf(invoice)).ToList();

    private static async Task<DefaultException> RefusedAsync(Task<List<Guid>> call) => await Assert.ThrowsAsync<DefaultException>(() => call);

    // ---------------------------------------------------------------- RS7

    [Fact]
    public async Task Complement_10k_zeroes_two_contracts_of_5k()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // Real 20.000 e 21.000; as NFs foram a R$ 1,50 e 1,60/kg: faltam R$ 5.000 em cada entrega.
        var a = await DeliveryAsync(seed, seed.Contract45, configure: (_, i) => i.UnitPrice = 1.50m);
        var b = await DeliveryAsync(seed, seed.Contract46, configure: (_, i) => i.UnitPrice = 1.60m);
        await CloseAsync(seed, a, 10_000m);
        await CloseAsync(seed, b, 10_000m);
        var before45 = Assert.Single((await Summary(seed).ForContractAsync(seed.Contract45.Key)).Deliveries);
        Assert.Equal(5_000.00m, before45.BalanceAmount);

        var complement = await ComplementAsync(seed, a, 10_000m);
        var keys = await Service(seed).AddAsync(complement.Key,
            [Alloc(a, seed.Contract45, 0m, 5_000m), Alloc(b, seed.Contract46, 0m, 5_000m)], User);
        Assert.Equal(2, keys.Count);
        await AuthorizeAsync(seed, complement);

        Assert.Equal(0m, Assert.Single((await Summary(seed).ForContractAsync(seed.Contract45.Key)).Deliveries).BalanceAmount);
        Assert.Equal(0m, Assert.Single((await Summary(seed).ForContractAsync(seed.Contract46.Key)).Deliveries).BalanceAmount);
        var links = await AdjustmentLinksAsync(seed, complement);
        Assert.All(links, l => Assert.Equal((FiscalCoverageKind.Complement, FiscalCoverageOrigin.Manual, FiscalCoverageStatus.Active),
            (l.Kind, l.Origin, l.Status)));
        Assert.All(links, l => Assert.Equal(seed.Load.Key, l.ShipmentLoadKey));
        Assert.Equal(10_000m, links.Sum(l => l.Amount));
    }

    // ---------------------------------------------------------------- valores

    // ---------------------------------------------------------------- D-B: dois "Ratear" ao mesmo tempo

    /// <summary>
    /// Dois "Ratear" no mesmo documento: a trava de emissão do documento é tomada antes de ler o que resta e só é solta
    /// depois da gravação; ocupada, recusa sem gravar nada (a segunda requisição não lê um saldo velho).
    /// </summary>
    [Fact]
    public async Task Allocation_on_a_document_in_another_operation_is_refused_and_writes_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        var busy = new FakeNfeNumberReservationService { EmissionBusy = true };

        var e = await RefusedAsync(new FiscalAdjustmentLinksService(seed.NewDb().Context, Erp(), busy)
            .AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, e.Message);
        Assert.Empty(await AdjustmentLinksAsync(seed, complement));
    }

    private sealed class FailOnSave(Exception failure) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw failure;
    }

    public static TheoryData<string> Conflicts => new() { "concurrency", "deadlock" };

    /// <summary>
    /// Defensivo: a gravação do Ratear (modo Auto) só INSERE vínculos, então conflito otimista ali não é esperado; o impasse
    /// (1205) é possível. Os dois viram recusa de negócio, não 500; um SaveChanges só, nada fica.
    /// </summary>
    [Theory]
    [MemberData(nameof(Conflicts))]
    public async Task Concurrency_conflict_on_save_becomes_a_business_refusal(string conflict)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        Exception failure = conflict == "deadlock"
            ? new DbUpdateException("save", SiagroB1.Application.Tests.FiscalStock.FiscalStockPeriodsServiceTests.FakeSqlException(1205))
            : new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0 row(s)");
        var context = TestDb.CreateUnitOfWork(seed.DatabaseName, new FailOnSave(failure)).Context;

        var e = await RefusedAsync(new FiscalAdjustmentLinksService(context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true })
            .AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User));

        Assert.Equal("Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.", e.Message);
        Assert.Empty(await AdjustmentLinksAsync(seed, complement));
    }

    [Fact]
    public async Task Other_sql_error_on_save_is_not_translated()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        var failure = new DbUpdateException("save", SiagroB1.Application.Tests.FiscalStock.FiscalStockPeriodsServiceTests.FakeSqlException(547));
        var context = TestDb.CreateUnitOfWork(seed.DatabaseName, new FailOnSave(failure)).Context;

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            new FiscalAdjustmentLinksService(context, Erp(), new FakeNfeNumberReservationService { NonReentrant = true })
                .AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User));
    }

    [Fact]
    public async Task Kg_and_amount_are_independent()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.AddBagFactorAsync();
        var delivery = await DeliveryAsync(seed);
        var doc = await FiscalReturnAsync(seed, delivery);

        await Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 400m, 0m)], User);
        await Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 0m, 500m)], User);

        var links = await AdjustmentLinksAsync(seed, doc);
        Assert.Equal([(-400m, 0m), (0m, -500m)], links.Select(l => (l.Quantity, l.Amount)).OrderBy(x => x.Item1).ToList());

        var complement = await ComplementAsync(seed, delivery, 100m);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 100m)], User);
        var link = Assert.Single(await AdjustmentLinksAsync(seed, complement));
        Assert.Equal((0m, 100m), (link.Quantity, link.Amount));
    }

    [Fact]
    public async Task Value_only_refuses_kg()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);

        var e = await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 1m, 100m)], User));

        Assert.Contains("kg", e.Message);
        Assert.Empty(await AdjustmentLinksAsync(seed, complement));
    }

    [Fact]
    public async Task Invalid_amounts_are_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);

        await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 0m)], User));
        await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, -10m)], User));
        await RefusedAsync(Service(seed).AddAsync(complement.Key, [], User));
        Assert.Empty(await AdjustmentLinksAsync(seed, complement));
    }

    [Fact]
    public async Task Same_delivery_and_contract_twice_in_one_request_is_summed()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);

        var keys = await Service(seed).AddAsync(complement.Key,
            [Alloc(delivery, seed.Contract45, 0m, 300m), Alloc(delivery, seed.Contract45, 0m, 200m)], User);

        Assert.Single(keys);
        Assert.Equal(500m, Assert.Single(await AdjustmentLinksAsync(seed, complement)).Amount);
    }

    [Fact]
    public async Task Allocation_above_the_delivery_shortfall_is_accepted()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);   // já coberta pela própria NF: sem falta
        var complement = await ComplementAsync(seed, delivery, 1_000m);

        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);

        Assert.Single(await AdjustmentLinksAsync(seed, complement));
    }

    // ---------------------------------------------------------------- teto

    [Fact]
    public async Task Over_ceiling_is_refused_in_kg_and_in_amount()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.AddBagFactorAsync();
        var delivery = await DeliveryAsync(seed);
        var doc = await FiscalReturnAsync(seed, delivery);                 // 1.000 kg e R$ 2.000,00
        var complement = await ComplementAsync(seed, delivery, 10_000m);   // R$ 10.000,00

        var kg = await RefusedAsync(Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 1_000.002m, 0m)], User));
        var amount = await RefusedAsync(Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 0m, 2_000.01m)], User));
        var value = await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 10_000.01m)], User));

        Assert.StartsWith("O rateio passa do saldo do documento. Disponível: 1.000,000 kg e R$ 2.000,00", kg.Message);
        Assert.StartsWith("O rateio passa do saldo do documento.", amount.Message);
        Assert.StartsWith("O rateio passa do saldo do documento. Disponível: 0,000 kg e R$ 10.000,00", value.Message);
        Assert.Empty(await AdjustmentLinksAsync(seed, doc));

        // O que já foi rateado entra na conta, e o limite exato passa.
        await Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 600m, 1_500m)], User);
        await RefusedAsync(Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 400.002m, 0m)], User));
        await RefusedAsync(Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 0m, 500.01m)], User));
        await Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 400m, 500m)], User);
    }

    [Fact]
    public async Task Ceiling_counts_the_whole_request_not_each_line()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var a = await DeliveryAsync(seed);
        var b = await DeliveryAsync(seed, seed.Contract46);
        var complement = await ComplementAsync(seed, a, 1_000m);

        await RefusedAsync(Service(seed).AddAsync(complement.Key,
            [Alloc(a, seed.Contract45, 0m, 600m), Alloc(b, seed.Contract46, 0m, 600m)], User));

        Assert.Empty(await AdjustmentLinksAsync(seed, complement));
    }

    [Fact]
    public async Task Reversed_link_frees_ceiling()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        var key = Assert.Single(await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User));
        await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 0.01m)], User));

        await Reverse(seed).ExecuteAsync(key, "Entrega errada", User);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);

        Assert.Equal(2, (await AdjustmentLinksAsync(seed, complement)).Count);
    }

    // ---------------------------------------------------------------- sinal e situação

    [Fact]
    public async Task Fiscal_return_links_are_negative()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.AddBagFactorAsync();
        var delivery = await DeliveryAsync(seed);
        var doc = await FiscalReturnAsync(seed, delivery);

        await Service(seed).AddAsync(doc.Key, [Alloc(delivery, seed.Contract45, 1_000m, 2_000m)], User);

        var link = Assert.Single(await AdjustmentLinksAsync(seed, doc));
        Assert.Equal((FiscalCoverageKind.FiscalReturn, -1_000m, -2_000m), (link.Kind, link.Quantity, link.Amount));
    }

    [Fact]
    public async Task Pending_until_authorized_then_active()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 400m)], User);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await AdjustmentLinksAsync(seed, complement)).Status);

        await AuthorizeAsync(seed, complement);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await AdjustmentLinksAsync(seed, complement)).Status);

        // Documento já autorizado: o vínculo nasce Ativo.
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 100m)], User);
        Assert.All(await AdjustmentLinksAsync(seed, complement), l => Assert.Equal(FiscalCoverageStatus.Active, l.Status));
    }

    [Fact]
    public async Task Dead_document_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var cancelled = await ComplementAsync(seed, delivery, 1_000m, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Cancelled);
        var denied = await ComplementAsync(seed, delivery, 1_000m, configure: (i, _) => i.NfeStatus = NfeStatus.Cancelled);

        var e1 = await RefusedAsync(Service(seed).AddAsync(cancelled.Key, [Alloc(delivery, seed.Contract45, 0m, 10m)], User));
        var e2 = await RefusedAsync(Service(seed).AddAsync(denied.Key, [Alloc(delivery, seed.Contract45, 0m, 10m)], User));

        Assert.Equal($"O documento {cancelled.InvoiceNumber} está cancelado.", e1.Message);
        Assert.Equal($"O documento {denied.InvoiceNumber} está cancelado.", e2.Message);
    }

    [Fact]
    public async Task Only_complement_or_fiscal_return_documents_are_allocated()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);

        await RefusedAsync(Service(seed).AddAsync(delivery.Key, [Alloc(delivery, seed.Contract45, 0m, 10m)], User));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(seed).AddAsync(Guid.NewGuid(), [Alloc(delivery, seed.Contract45, 0m, 10m)], User));
    }

    [Fact]
    public async Task Coverage_off_or_standalone_refuses()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m);

        var e = await RefusedAsync(Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 10m)], User));
        Assert.Equal("A cobertura fiscal não está ligada.", e.Message);
        await RefusedAsync(Service(seed, "STANDALONE").AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 10m)], User));
    }

    // ---------------------------------------------------------------- entregas

    [Fact]
    public async Task Each_delivery_refusal()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var good = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, good, 10_000m);
        var other = await ComplementAsync(seed, good, 10m);                      // documento só fiscal não é entrega
        var pending = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Pending);
        var older = await DeliveryAsync(seed, configure: (i, _) => i.InvoiceDate = new DateTime(2026, 11, 15));
        var otherCustomer = await DeliveryAsync(seed, configure: (i, _) => i.CardCode = "C0002");
        var otherProduct = await DeliveryAsync(seed, configure: (_, l) => l.ItemCode = "999999");
        var noVolume = await DeliveryAsync(seed, seed.Contract45);
        var adjustmentLine = await DeliveryAsync(seed);
        var raw = seed.NewDb();
        (await raw.Context.SalesContractsAllocations.SingleAsync(a => a.SalesInvoiceItemKey == ItemOf(adjustmentLine)))
            .Origin = SalesContractAllocationOrigin.FiscalAdjustment;
        await raw.SaveChangesAsync();

        async Task<string> RefusalAsync(FiscalAdjustmentAllocation allocation) =>
            (await RefusedAsync(Service(seed).AddAsync(complement.Key, [allocation], User))).Message;

        Assert.Contains("não é de entrega", await RefusalAsync(new(ItemOf(other), seed.Contract45.Key, 0m, 10m)));
        Assert.Contains("não está confirmado", await RefusalAsync(Alloc(pending, seed.Contract45, 0m, 10m)));
        Assert.Contains("anterior ao início da cobertura fiscal", await RefusalAsync(Alloc(older, seed.Contract45, 0m, 10m)));
        Assert.Contains("cliente C0001 e a entrega é do C0002", await RefusalAsync(Alloc(otherCustomer, seed.Contract45, 0m, 10m)));
        Assert.Contains("nota avulsa de ajuste", await RefusalAsync(Alloc(adjustmentLine, seed.Contract45, 0m, 10m)));
        Assert.Contains("não tem volume no contrato CV000046", await RefusalAsync(Alloc(noVolume, seed.Contract46, 0m, 10m)));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Service(seed).AddAsync(complement.Key, [new(Guid.NewGuid(), seed.Contract45.Key, 0m, 10m)], User));

        // Mesmo produto: a configuração liga por padrão; desligada, a entrega de outro produto passa.
        Assert.Contains("produto 100001 e a entrega é do 999999", await RefusalAsync(Alloc(otherProduct, seed.Contract45, 0m, 10m)));
        var settings = seed.NewDb();
        (await settings.Context.SapIntegrationSettings.SingleAsync()).CoverageRequireSameItem = false;
        await settings.SaveChangesAsync();
        await Service(seed).AddAsync(complement.Key, [Alloc(otherProduct, seed.Contract45, 0m, 10m)], User);
    }

    // ---------------------------------------------------------------- estorno

    [Fact]
    public async Task Reverse_and_redo_keeps_history_and_does_not_touch_invoice()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await DeliveryAsync(seed);
        var complement = await ComplementAsync(seed, delivery, 1_000m, NfeStatus.Authorized);
        var allocationsBefore = await seed.NewDb().Context.SalesContractsAllocations.CountAsync();

        var first = Assert.Single(await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User));
        await Reverse(seed).ExecuteAsync(first, "Contrato errado", User);
        await Service(seed).AddAsync(complement.Key, [Alloc(delivery, seed.Contract45, 0m, 1_000m)], User);

        var links = (await AdjustmentLinksAsync(seed, complement)).OrderBy(l => l.CreatedAt).ToList();
        Assert.Equal(2, links.Count);
        var reversed = Assert.Single(links, l => l.Status == FiscalCoverageStatus.Reversed);
        Assert.Equal((first, "Contrato errado"), (reversed.Key, reversed.ReversalReason));
        Assert.Single(links, l => l.Status == FiscalCoverageStatus.Active);

        var db = seed.NewDb();
        var stored = await db.Context.SalesInvoices.Include(i => i.Items).SingleAsync(i => i.Key == complement.Key);
        Assert.Equal((InvoiceStatus.Confirmed, NfeStatus.Authorized, 1m, 1_000m),
            (stored.InvoiceStatus, stored.NfeStatus, stored.Items.Single().Quantity, stored.Items.Single().UnitPrice));
        Assert.Equal(allocationsBefore, await db.Context.SalesContractsAllocations.CountAsync());
    }
}
