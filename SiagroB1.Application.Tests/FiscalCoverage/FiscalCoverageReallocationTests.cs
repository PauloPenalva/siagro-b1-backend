using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 cobertura fiscal §5.3, última linha: entrega movida de contrato (realocação) ou a movimentação estornada
/// estorna os vínculos vigentes da entrega e os recria nas novas proporções. Pelos serviços reais da realocação.
/// </summary>
public class FiscalCoverageReallocationTests
{
    private const string User = "maria";

    private static Task MoveAsync(FiscalCoverageSeed seed, SalesInvoice invoice, SalesContract from, SalesContract to, decimal volume)
    {
        var db = seed.NewDb();
        return new SalesContractsReallocationCreateService(db, new SalesShipmentReleaseMovementGuardService(db.Context))
            .ExecuteWithTransactionAsync(invoice.Items.Single().Key!.Value, from.Key, to.Key, null, volume, User);
    }

    /// <summary>Estorna a última movimentação gravada.</summary>
    private static async Task UndoLastMoveAsync(FiscalCoverageSeed seed)
    {
        var db = seed.NewDb();
        var last = await db.Context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.ReallocationGroupKey != null)
            .OrderByDescending(a => a.ApprovedAt)
            .FirstAsync();
        await new SalesContractsReallocationDeleteService(db, NullLogger<SalesContractsReallocationDeleteService>.Instance)
            .ExecuteWithTransactionAsync(last.Key, User);
    }

    private static List<FiscalCoverageLink> Live(IEnumerable<FiscalCoverageLink> links) =>
        links.Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();

    private static decimal LiveSum(IEnumerable<FiscalCoverageLink> links, SalesContract contract) =>
        Live(links).Where(l => l.SalesContractKey == contract.Key).Sum(l => l.Quantity);

    [Fact]
    public async Task Moving_the_whole_delivery_moves_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var original = Assert.Single(await seed.LinksAsync());

        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 40_000m);

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        var reversed = Assert.Single(links, l => l.Key == original.Key);
        Assert.Equal(FiscalCoverageStatus.Reversed, reversed.Status);
        Assert.Equal("Entrega movida do contrato CV000045 para o CV000046", reversed.ReversalReason);
        Assert.Equal(User, reversed.ReversedBy);
        Assert.False(reversed.ReversedManually);

        var moved = Assert.Single(Live(links));
        Assert.Equal((seed.Contract46.Key, 40_000m, 80_000.00m), (moved.SalesContractKey, moved.Quantity, moved.Amount));
        Assert.Equal((FiscalCoverageStatus.Active, FiscalCoverageOrigin.System, FiscalCoverageKind.Invoice),
            (moved.Status, moved.Origin, moved.Kind));
        Assert.Equal((original.SalesInvoiceItemKey, original.DeliveryItemKey, original.ShipmentLoadKey),
            (moved.SalesInvoiceItemKey, moved.DeliveryItemKey, moved.ShipmentLoadKey));
        Assert.Equal(original.Key, moved.ReplacesLinkKey);
        Assert.Equal(User, moved.CreatedBy);
    }

    [Fact]
    public async Task Moving_part_splits_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var original = Assert.Single(await seed.LinksAsync());

        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);

        var links = await seed.LinksAsync();
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(links, l => l.Key == original.Key).Status);
        var live = Live(links);
        Assert.Equal(2, live.Count);
        var on45 = Assert.Single(live, l => l.SalesContractKey == seed.Contract45.Key);
        var on46 = Assert.Single(live, l => l.SalesContractKey == seed.Contract46.Key);
        Assert.Equal((30_000m, 60_000.00m), (on45.Quantity, on45.Amount));
        Assert.Equal((10_000m, 20_000.00m), (on46.Quantity, on46.Amount));
        // A NF ainda não autorizada: as partes continuam pendentes.
        Assert.All(live, l => Assert.Equal(FiscalCoverageStatus.Pending, l.Status));
        Assert.All(live, l => Assert.Equal(original.Key, l.ReplacesLinkKey));
    }

    [Fact]
    public async Task Undoing_the_move_restores_the_distribution()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);

        await UndoLastMoveAsync(seed);

        var links = await seed.LinksAsync();
        var back = Assert.Single(Live(links));
        Assert.Equal((seed.Contract45.Key, 40_000m, 80_000.00m, FiscalCoverageStatus.Active),
            (back.SalesContractKey, back.Quantity, back.Amount, back.Status));
        // Histórico: o original e as duas partes da movimentação, estornados.
        var reversed = links.Where(l => l.Status == FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(3, reversed.Count);
        Assert.Equal(2, reversed.Count(l => l.ReversalReason == "Entrega movida do contrato CV000046 para o CV000045"));
        Assert.Contains(reversed, l => l.Key == back.ReplacesLinkKey && l.Quantity == 30_000m);
    }

    [Fact]
    public async Task Moving_splits_manual_links_in_the_same_proportion()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var itemKey = invoice.Items.Single().Key!.Value;
        Guid larger;

        // O que "Estornar vínculo" e duas vezes "Vincular saldo" (tarefa 5) gravam.
        {
            var db = seed.NewDb();
            var system = await db.Context.FiscalCoverageLinks.SingleAsync();
            system.Status = FiscalCoverageStatus.Reversed;
            system.ReversedManually = true;
            system.ReversalReason = "Refeito à mão";
            var a = ManualLink(seed, itemKey, 25_000m, 50_000.00m);
            var b = ManualLink(seed, itemKey, 15_000m, 30_000.00m);
            larger = a.Key;
            db.Context.FiscalCoverageLinks.AddRange(a, b);
            await db.SaveChangesAsync();
        }

        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);

        var live = Live(await seed.LinksAsync());
        Assert.Equal(2, live.Count);
        Assert.All(live, l => Assert.Equal(FiscalCoverageOrigin.Manual, l.Origin));
        Assert.All(live, l => Assert.Equal(larger, l.ReplacesLinkKey));
        var on45 = Assert.Single(live, l => l.SalesContractKey == seed.Contract45.Key);
        var on46 = Assert.Single(live, l => l.SalesContractKey == seed.Contract46.Key);
        Assert.Equal((30_000m, 60_000.00m), (on45.Quantity, on45.Amount));
        Assert.Equal((10_000m, 20_000.00m), (on46.Quantity, on46.Amount));
    }

    [Fact]
    public async Task Moving_after_a_partial_return_keeps_contract_totals()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        await seed.ReturnAsync(sale, 12_000m);
        var returnLink = Assert.Single(await seed.LinksAsync(), l => l.Kind == FiscalCoverageKind.Return);

        await MoveAsync(seed, sale, seed.Contract45, seed.Contract46, 28_000m);

        var links = await seed.LinksAsync();
        Assert.Equal(0m, LiveSum(links, seed.Contract45));
        Assert.Equal(28_000m, LiveSum(links, seed.Contract46));
        Assert.Equal(0m, Live(links).Where(l => l.SalesContractKey == seed.Contract45.Key).Sum(l => l.Amount));
        // A devolução não se move: segue a alocação do próprio item.
        var stillThere = Assert.Single(links, l => l.Key == returnLink.Key);
        Assert.NotEqual(FiscalCoverageStatus.Reversed, stillThere.Status);
        var invoiceOn45 = Assert.Single(Live(links), l => l.Kind == FiscalCoverageKind.Invoice && l.SalesContractKey == seed.Contract45.Key);
        Assert.Equal((12_000m, 24_000.00m), (invoiceOn45.Quantity, invoiceOn45.Amount));
    }

    [Fact]
    public async Task Two_moves_to_the_same_contract_keep_one_system_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);

        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);
        await MoveAsync(seed, invoice, seed.Contract45, seed.Contract46, 10_000m);

        var links = await seed.LinksAsync();
        var live = Live(links);
        Assert.Equal(2, live.Count);
        var on46 = Assert.Single(live, l => l.SalesContractKey == seed.Contract46.Key);
        var on45 = Assert.Single(live, l => l.SalesContractKey == seed.Contract45.Key);
        Assert.Equal((20_000m, 40_000.00m), (on46.Quantity, on46.Amount));
        Assert.Equal((20_000m, 40_000.00m), (on45.Quantity, on45.Amount));
        // Original, as duas partes da primeira movimentação: estornados. Nada some, nada sobra.
        Assert.Equal(3, links.Count(l => l.Status == FiscalCoverageStatus.Reversed));
        Assert.Equal(30_000m, links.Single(l => l.Key == on46.ReplacesLinkKey).Quantity);
    }

    /// <summary>
    /// §5.4: a NF de outro documento cobre, por vínculo manual, uma entrega cujo documento não gera vínculo ("Sem NF" ou
    /// anterior ao início). A entrega movida leva o vínculo da outra NF, e o total da linha dela não muda.
    /// </summary>
    [Theory]
    [InlineData("sem NF", 40_000, 0, 0, 40_000, 80_000)]
    [InlineData("sem NF", 10_000, 30_000, 60_000, 10_000, 20_000)]
    [InlineData("antes do início", 40_000, 0, 0, 40_000, 80_000)]
    [InlineData("antes do início", 10_000, 30_000, 60_000, 10_000, 20_000)]
    public async Task Moving_a_delivery_without_own_coverage_moves_the_link_of_another_note(string kind, int moved,
        int kg45, int amount45, int kg46, int amount46)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var delivery = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (i, _) =>
        {
            if (kind == "sem NF") i.WithoutTaxDocument = true;
            else i.InvoiceDate = FiscalCoverageSeed.StartDate.AddDays(-1);
        });
        Assert.Empty(await seed.LinksAsync());
        var deliveryKey = delivery.Items.Single().Key!.Value;

        // A outra NF: linha de 40.000 kg sem alocação própria, ligada à entrega pelo "Vincular saldo".
        var note = seed.NewInvoice(SalesInvoiceType.Normal, 40_000m, NfeStatus.Authorized);
        var noteLine = FiscalCoverageSeed.NewLine(40_000m, seed.Contract45.Price, seed.Contract45);
        note.AddItem(noteLine);
        seed.Db.Context.SalesInvoices.Add(note);
        await seed.Db.SaveChangesAsync();
        var manual = ManualLink(seed, noteLine.Key!.Value, 40_000m, 80_000.00m);
        manual.DeliveryItemKey = deliveryKey;
        manual.ShipmentLoadKey = seed.Load.Key;
        seed.Db.Context.FiscalCoverageLinks.Add(manual);
        await seed.Db.SaveChangesAsync();

        await MoveAsync(seed, delivery, seed.Contract45, seed.Contract46, moved);

        var links = await seed.LinksAsync();
        Assert.Equal(FiscalCoverageStatus.Reversed, links.Single(l => l.Key == manual.Key).Status);
        var live = Live(links);
        Assert.All(live, l => Assert.Equal((noteLine.Key!.Value, deliveryKey, FiscalCoverageOrigin.Manual, manual.Key),
            (l.SalesInvoiceItemKey, l.DeliveryItemKey, l.Origin, l.ReplacesLinkKey!.Value)));
        Assert.Equal((kg45, amount45), ((int)LiveSum(links, seed.Contract45),
            (int)live.Where(l => l.SalesContractKey == seed.Contract45.Key).Sum(l => l.Amount)));
        Assert.Equal((kg46, amount46), ((int)LiveSum(links, seed.Contract46),
            (int)live.Where(l => l.SalesContractKey == seed.Contract46.Key).Sum(l => l.Amount)));
        Assert.Equal((40_000m, 80_000.00m), (live.Sum(l => l.Quantity), live.Sum(l => l.Amount)));
    }

    /// <summary>Um contrato perde e dois ganham, com arredondamento: chamada direta da sincronização, sem o interceptor.</summary>
    [Fact]
    public async Task One_loser_and_two_gaining_contracts_keep_kg_and_amount()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var original = Assert.Single(await seed.LinksAsync());
        var itemKey = invoice.Items.Single().Key!.Value;
        var contract47 = new SalesContract
        {
            Key = Guid.NewGuid(), Code = "CV000047", BranchCode = "01", CardCode = FiscalCoverageSeed.Customer,
            ItemCode = FiscalCoverageSeed.Product, UnitOfMeasureCode = "KG", HarvestSeasonCode = "26/27", Volume = 500_000m,
            TotalVolume = 500_000m, Price = 2.20m, Type = ContractType.Fixed, Status = ContractStatus.Approved,
        };
        seed.Db.Context.SalesContracts.Add(contract47);
        await seed.Db.SaveChangesAsync();

        var db = TestDb.CreateUnitOfWork(seed.DatabaseName);
        var group = Guid.NewGuid();
        db.Context.SalesContractsAllocations.AddRange(
            new SalesContractAllocation { SalesContractKey = seed.Contract45.Key, SalesInvoiceItemKey = itemKey, Volume = -10_000m, ReallocationGroupKey = group, Origin = SalesContractAllocationOrigin.Reallocation },
            new SalesContractAllocation { SalesContractKey = seed.Contract46.Key, SalesInvoiceItemKey = itemKey, Volume = 3_333.333m, ReallocationGroupKey = group, Origin = SalesContractAllocationOrigin.Reallocation },
            new SalesContractAllocation { SalesContractKey = contract47.Key, SalesInvoiceItemKey = itemKey, Volume = 6_666.667m, ReallocationGroupKey = group, Origin = SalesContractAllocationOrigin.Reallocation });
        SiagroB1.Infra.FiscalCoverage.FiscalCoverageLinkSync.Apply(db.Context, [invoice.Key], FiscalCoverageSeed.StartDate, User);
        await db.SaveChangesAsync();

        var links = await seed.LinksAsync();
        var reversed = links.Single(l => l.Key == original.Key);
        Assert.Equal("Entrega movida do contrato CV000045 para o CV000046, CV000047", reversed.ReversalReason);
        var live = Live(links);
        Assert.Equal(3, live.Count);
        Assert.Equal((40_000m, 80_000.00m), (live.Sum(l => l.Quantity), live.Sum(l => l.Amount)));
        Assert.Equal(30_000m, LiveSum(links, seed.Contract45));
        Assert.Equal(3_333.333m, LiveSum(links, seed.Contract46));
        Assert.Equal(6_666.667m, LiveSum(links, contract47));
        Assert.All(live, l => Assert.Equal((FiscalCoverageStatus.Active, original.Key), (l.Status, l.ReplacesLinkKey!.Value)));
    }

    private static FiscalCoverageLink ManualLink(FiscalCoverageSeed seed, Guid itemKey, decimal kg, decimal amount) => new()
    {
        Key = Guid.NewGuid(), SalesInvoiceItemKey = itemKey, DeliveryItemKey = itemKey, SalesContractKey = seed.Contract45.Key,
        ShipmentLoadKey = seed.Load.Key, Quantity = kg, Amount = amount, Kind = FiscalCoverageKind.Invoice,
        Origin = FiscalCoverageOrigin.Manual, Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = "joao",
    };
}
