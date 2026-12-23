using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226, conferência real de 21/12/2026 (correção 1): "Fiscal = valor das NFs". Com a nota do SAP existindo, o vínculo
/// usa o total da linha da nota do SAP (INV1/RIN1.LineTotal, a mesma base de <c>SalesInvoiceItem.Total</c>: quantidade ×
/// preço, sem imposto nem frete). O SAP grava o preço com 6 casas: 40.000 kg × 1,98333333 vira R$ 79.333,32 lá e
/// R$ 79.333,33 no Siagro.
/// </summary>
public class FiscalCoverageSapAmountTests
{
    private const decimal Price = 1.98333333m;
    private readonly SapErpDbContext _sap = new(
        new DbContextOptionsBuilder<SapErpDbContext>().UseInMemoryDatabase($"sap-{Guid.NewGuid()}").Options);

    private Task<int> AlignAsync(FiscalCoverageSeed seed, NfeNumberReservationService? reservation = null, int maxItems = 200) =>
        new FiscalCoverageSapAmountService(seed.NewDb().Context, _sap,
                reservation ?? new FakeNfeNumberReservationService { NonReentrant = true }, maxItems: maxItems)
            .ExecuteAsync(CancellationToken.None);

    private static FiscalCoverageReverseLinkService ReverseService(UnitOfWork db) =>
        new(db.Context, TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService { NonReentrant = true });

    private static FiscalCoverageCreateLinkService CreateService(UnitOfWork db) =>
        new(db.Context, TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService { NonReentrant = true });

    /// <summary>Trava do documento que roda <paramref name="onAcquire"/> antes de entregar a trava (outra operação que
    /// gravou entre a seleção da rodada e a gravação), ou que está ocupada.</summary>
    private sealed class ScriptedLock(Func<Guid, Task>? onAcquire = null, bool busy = false) : NfeNumberReservationService(null!, null!)
    {
        public int Attempts { get; private set; }

        public override async Task<IAsyncDisposable> AcquireEmissionLockAsync(Guid invoiceKey)
        {
            Attempts++;
            if (busy)
                throw new DefaultException("A emissão deste documento já está em andamento. Aguarde e consulte a situação.");
            if (onAcquire is not null)
                await onAcquire(invoiceKey);
            return new Nothing();
        }

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private void SapInvoice(int docEntry, params (string ItemCode, decimal Quantity, decimal LineTotal)[] lines)
    {
        _sap.SapInvoices.Add(new SapInvoice { DocEntry = docEntry, DocNum = docEntry, Canceled = "N" });
        for (var i = 0; i < lines.Length; i++)
            _sap.SapInvoiceLines.Add(new SapInvoiceLine
            {
                DocEntry = docEntry, LineNum = i, ItemCode = lines[i].ItemCode, Quantity = lines[i].Quantity,
                LineTotal = lines[i].LineTotal, Price = Math.Round(Price, 6),
            });
        _sap.SaveChanges();
    }

    private void SapCreditMemo(int docEntry, string itemCode, decimal quantity, decimal lineTotal)
    {
        _sap.SapCreditMemos.Add(new SapCreditMemo { DocEntry = docEntry, DocNum = docEntry, Canceled = "N" });
        _sap.SapCreditMemoLines.Add(new SapCreditMemoLine
        {
            DocEntry = docEntry, LineNum = 0, ItemCode = itemCode, Quantity = quantity, LineTotal = lineTotal,
            Price = Math.Round(Price, 6),
        });
        _sap.SaveChanges();
    }

    private static Action<SalesInvoice, SalesInvoiceItem> IssuedInSap(int docEntry) => (invoice, item) =>
    {
        invoice.SapDocEntry = docEntry;
        invoice.SapDraftEntry = 900 + docEntry;
        item.UnitPrice = Price;
    };

    /// <summary>Marca a nota do SAP no documento já gravado, como a adoção da sincronização faz (sem passar pelo vínculo).</summary>
    private static async Task AdoptAsync(FiscalCoverageSeed seed, Guid invoiceKey, int docEntry)
    {
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey);
        invoice.SapDocEntry = docEntry;
        invoice.SapDraftEntry = 900 + docEntry;
        invoice.NfeStatus = NfeStatus.Authorized;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Link_takes_the_sap_line_total_when_the_note_exists()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310038));
        SapInvoice(310038, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);

        Assert.Equal(1, await AlignAsync(seed));

        var links = await seed.LinksAsync();
        var old = Assert.Single(links, l => l.Status == FiscalCoverageStatus.Reversed);
        Assert.Equal((79_333.33m, FiscalCoverageRules.SapAmountReason), (old.Amount, old.ReversalReason));
        var live = Assert.Single(links, l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageStatus.Active, 40_000m, 79_333.32m, old.Key, FiscalCoverageOrigin.System),
            (live.Status, live.Quantity, live.Amount, live.ReplacesLinkKey, live.Origin));
        Assert.Equal(invoice.Items.Single().Key, live.SalesInvoiceItemKey);

        var item = await seed.NewDb().Context.Set<SalesInvoiceItem>().AsNoTracking().SingleAsync(i => i.Key == invoice.Items.Single().Key);
        Assert.Equal(79_333.32m, item.SapLineTotal);

        // Idempotente: a próxima rodada não lê de novo nem estorna.
        Assert.Equal(0, await AlignAsync(seed));
        Assert.Equal(2, (await seed.LinksAsync()).Count);
    }

    [Fact]
    public async Task Pending_link_is_corrected_when_the_sap_note_shows_up_later()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (_, item) => item.UnitPrice = Price);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);

        // Ainda sem nota no SAP (esboço não efetivado): fica o valor do Siagro.
        Assert.Equal(0, await AlignAsync(seed));
        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);

        SapInvoice(310038, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        await AdoptAsync(seed, invoice.Key, 310038);
        Assert.Equal(1, await AlignAsync(seed));

        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageStatus.Active, 79_333.32m), (live.Status, live.Amount));
    }

    [Fact]
    public async Task Same_value_in_sap_keeps_the_link_untouched()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310040));
        SapInvoice(310040, (FiscalCoverageSeed.Product, 40_000m, 79_333.33m));

        Assert.Equal(1, await AlignAsync(seed));

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Active, 79_333.33m), (link.Status, link.Amount));
    }

    [Fact]
    public async Task Line_split_over_two_contracts_sums_to_the_sap_line_total()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // A entrega repartida em dois contratos (25.000 no CV000045, 15.000 no CV000046): dois vínculos da mesma linha.
        var invoice = seed.NewInvoice(SalesInvoiceType.Normal, 40_000m, NfeStatus.Authorized);
        invoice.ShipmentLoadKey = seed.Load.Key;
        var line = FiscalCoverageSeed.NewLine(40_000m, Price, seed.Contract45);
        invoice.AddItem(line);
        IssuedInSap(310041)(invoice, line);
        seed.Db.Context.SalesInvoices.Add(invoice);
        seed.Db.Context.SalesContractsAllocations.AddRange(
            FiscalCoverageSeed.NewAllocation(line, seed.Contract45, 25_000m, SalesContractAllocationOrigin.Billing),
            FiscalCoverageSeed.NewAllocation(line, seed.Contract46, 15_000m, SalesContractAllocationOrigin.Billing));
        await seed.Db.SaveChangesAsync();
        var before = (await seed.LinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(2, before.Count);
        Assert.Equal(79_333.33m, before.Sum(l => l.Amount));

        SapInvoice(310041, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        await AlignAsync(seed);

        var live = (await seed.LinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(2, live.Count);
        Assert.Equal(79_333.32m, live.Sum(l => l.Amount));
        Assert.Equal(40_000m, live.Sum(l => l.Quantity));
        Assert.Equal(25_000m, live.Single(l => l.SalesContractKey == seed.Contract45.Key).Quantity);
    }

    [Fact]
    public async Task Return_credit_memo_aligns_the_negative_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310042));
        var refusal = await seed.ReturnAsync(origin, 2_000m, (invoice, _) =>
        {
            invoice.SapDocEntry = 7001;
            invoice.SapDraftEntry = 8001;
            invoice.NfeStatus = NfeStatus.Authorized;
        });
        SapInvoice(310042, (FiscalCoverageSeed.Product, 40_000m, 79_333.33m));
        SapCreditMemo(7001, FiscalCoverageSeed.Product, 2_000m, 3_966.66m);
        var before = Assert.Single(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == refusal.Items.Single().Key);
        Assert.Equal(-3_966.67m, before.Amount);

        await AlignAsync(seed);

        var live = Assert.Single(await seed.LinksAsync(),
            l => l.SalesInvoiceItemKey == refusal.Items.Single().Key && l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((-2_000m, -3_966.66m, FiscalCoverageKind.Return), (live.Quantity, live.Amount, live.Kind));
    }

    /// <summary>
    /// O1 (segunda rodada ponta a ponta): complemento ou devolução fiscal emitido SEM rateio não tinha vínculo e ficava fora
    /// da leitura do SAP; o primeiro "Ratear" usava então o total do Siagro como teto em R$. Documento só fiscal com nota
    /// no SAP é candidato mesmo sem vínculo.
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Fiscal_only_document_without_links_still_gets_the_sap_line_total(SalesInvoiceType type)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var origin = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310050));
        var adjustment = seed.NewInvoice(type, 1_000m, NfeStatus.Authorized);
        adjustment.SalesInvoiceOriginKey = origin.Key;
        adjustment.IsNfeReturn = type == SalesInvoiceType.FiscalReturn;
        var line = FiscalCoverageSeed.NewLine(1_000m, Price, seed.Contract45);
        line.SalesContractKey = null;
        line.SalesInvoiceItemOriginKey = type == SalesInvoiceType.FiscalReturn ? origin.Items.Single().Key : null;
        adjustment.AddItem(line);
        IssuedInSap(7050)(adjustment, line);
        seed.Db.Context.SalesInvoices.Add(adjustment);
        await seed.Db.SaveChangesAsync();
        Assert.DoesNotContain(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == line.Key);
        // 1.000 × 1,98333333 = 1.983,33 no Siagro; no SAP, 1.983,32 (dentro da tolerância de centavos).
        if (type == SalesInvoiceType.Complement)
            SapInvoice(7050, (FiscalCoverageSeed.Product, 1_000m, 1_983.32m));
        else
            SapCreditMemo(7050, FiscalCoverageSeed.Product, 1_000m, 1_983.32m);

        await AlignAsync(seed);

        var stored = await seed.NewDb().Context.Set<SalesInvoiceItem>().AsNoTracking().SingleAsync(i => i.Key == line.Key);
        Assert.Equal(1_983.32m, stored.SapLineTotal);
        Assert.DoesNotContain(await seed.LinksAsync(), l => l.SalesInvoiceItemKey == line.Key);
    }

    [Fact]
    public async Task Sap_line_that_does_not_match_the_item_is_not_used()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310043));
        SapInvoice(310043, (FiscalCoverageSeed.Product, 38_000m, 75_366.65m));

        Assert.Equal(0, await AlignAsync(seed));

        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);
    }

    [Fact]
    public async Task Link_created_after_the_sap_amount_is_known_uses_it()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, (invoice, item) =>
        {
            IssuedInSap(310044)(invoice, item);
            item.SapLineTotal = 79_333.32m;
        });

        Assert.Equal(79_333.32m, Assert.Single(await seed.LinksAsync()).Amount);
    }

    // ------------------------------------------------------------ rodada 2 da revisão

    /// <summary>I1: o vínculo foi estornado à mão antes de o SAP adotar a nota. A linha continua candidata, o valor do SAP é
    /// gravado e a recomposição pelo "Vincular saldo" fica no valor da nota (79.333,32).</summary>
    [Fact]
    public async Task Line_whose_link_was_reversed_by_hand_still_gets_the_sap_amount_and_the_restore_uses_it()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (_, item) => item.UnitPrice = Price);
        var item = invoice.Items.Single().Key!.Value;
        var link = Assert.Single(await seed.LinksAsync());
        await ReverseService(seed.NewDb()).ExecuteAsync(link.Key, "Refazer", "maria");

        SapInvoice(310038, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        await AdoptAsync(seed, invoice.Key, 310038);
        Assert.Equal(1, await AlignAsync(seed));

        // O saldo da linha é o da nota do SAP: um centavo a mais passa do saldo.
        await Assert.ThrowsAsync<DefaultException>(() => CreateService(seed.NewDb())
            .ExecuteAsync(item, item, seed.Contract45.Key, 40_000m, 79_333.33m, "maria"));
        await CreateService(seed.NewDb()).ExecuteAsync(item, item, seed.Contract45.Key, 40_000m, 79_333.32m, "maria");

        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageOrigin.Manual, 79_333.32m), (live.Origin, live.Amount));
    }

    /// <summary>M8: vínculo manual da linha não é realinhado (o valor foi digitado pelo usuário).</summary>
    [Fact]
    public async Task Manual_link_of_the_line_is_not_realigned()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310050));
        var item = invoice.Items.Single().Key!.Value;
        await ReverseService(seed.NewDb()).ExecuteAsync(Assert.Single(await seed.LinksAsync()).Key, "Refazer", "maria");
        await CreateService(seed.NewDb()).ExecuteAsync(item, item, seed.Contract45.Key, 40_000m, 79_333.33m, "maria");
        SapInvoice(310050, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));

        Assert.Equal(1, await AlignAsync(seed));

        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageOrigin.Manual, 79_333.33m), (live.Origin, live.Amount));
        Assert.Equal(2, (await seed.LinksAsync()).Count);
    }

    /// <summary>I3: documento ocupado por outra operação: nada é gravado, nada é lançado, fica para a próxima rodada.</summary>
    [Fact]
    public async Task Busy_document_is_left_for_the_next_round()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310051));
        SapInvoice(310051, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        var busy = new ScriptedLock(busy: true);

        Assert.Equal(0, await AlignAsync(seed, busy));

        Assert.Equal(1, busy.Attempts);
        Assert.Equal(79_333.33m, Assert.Single(await seed.LinksAsync()).Amount);
        var line = await seed.NewDb().Context.Set<SalesInvoiceItem>().AsNoTracking().SingleAsync(i => i.Key == invoice.Items.Single().Key);
        Assert.Null(line.SapLineTotal);

        Assert.Equal(1, await AlignAsync(seed));
    }

    /// <summary>I3: o usuário estorna o vínculo à mão entre a seleção da rodada e a gravação. Sob a trava, a rodada relê e não
    /// recria o vínculo estornado; o estorno do usuário fica.</summary>
    [Fact]
    public async Task Link_reversed_by_hand_between_selection_and_save_is_not_recreated()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310052));
        SapInvoice(310052, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));
        var linkKey = Assert.Single(await seed.LinksAsync()).Key;
        var racing = new ScriptedLock(onAcquire: _ => ReverseService(seed.NewDb()).ExecuteAsync(linkKey, "Estorno do usuário", "maria"));

        await AlignAsync(seed, racing);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "Estorno do usuário", true),
            (link.Status, link.ReversalReason, link.ReversedManually));
    }

    /// <summary>M5: o documento mais novo vem primeiro; a linha antiga que nunca casa não prende a fila.</summary>
    [Fact]
    public async Task Newest_document_comes_first_so_old_lines_that_never_match_do_not_block_the_queue()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, (invoice, item) =>
        {
            IssuedInSap(310053)(invoice, item);
            invoice.Key = new Guid("00000000-0000-0000-0000-000000000001");
            invoice.InvoiceDate = FiscalCoverageSeed.InvoiceDate.AddDays(-1);
        });
        var newest = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized, (invoice, item) =>
        {
            IssuedInSap(310054)(invoice, item);
            invoice.Key = new Guid("ffffffff-0000-0000-0000-000000000001");
        });
        SapInvoice(310053, (FiscalCoverageSeed.Product, 1m, 1m)); // nunca casa
        SapInvoice(310054, (FiscalCoverageSeed.Product, 40_000m, 79_333.32m));

        Assert.Equal(1, await AlignAsync(seed, maxItems: 1));

        var live = Assert.Single(await seed.LinksAsync(),
            l => l.SalesInvoiceItemKey == newest.Items.Single().Key && l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal(79_333.32m, live.Amount);
    }

    /// <summary>Rodada 3 (P1): faturado com a tolerância nova, o documento de 80.000 kg tem o vínculo realinhado ao SAP.</summary>
    [Fact]
    public async Task Large_note_billed_within_the_new_tolerance_gets_its_link_realigned_to_the_sap_value()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.InvoiceAsync(80_000m, seed.Contract45, NfeStatus.Authorized, IssuedInSap(310060));
        Assert.Equal(158_666.67m, Assert.Single(await seed.LinksAsync()).Amount);
        SapInvoice(310060, (FiscalCoverageSeed.Product, 80_000m, 158_666.64m));

        Assert.Equal(1, await AlignAsync(seed));

        var live = Assert.Single(await seed.LinksAsync(), l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal(158_666.64m, live.Amount);
    }
}
