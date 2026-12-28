using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>"Informar NF mãe" na remessa adotada do SAP (GAC-1226 parte B, spec §10.2). Os documentos têm 30.000 kg.</summary>
public class PurchaseFutureDeliverySetMotherServiceTests
{
    private const int MotherRowId = 901;
    private const int RemittanceRowId = 902;

    private static async Task SetAsync(Seed seed, Guid key, Guid? motherKey)
    {
        seed.Db.Context.ChangeTracker.Clear();
        await new PurchaseFutureDeliverySetMotherService(seed.Db, TestConfiguration.Erp(seed.Erp), seed.Locks, seed.Rules(),
            NullLogger<PurchaseFutureDeliverySetMotherService>.Instance).ExecuteAsync(key, motherKey, "ana");
    }

    private static Task<PurchaseInvoice> AdoptedAsync(Seed seed, Action<PurchaseInvoice>? change = null) =>
        seed.AddAsync(Remittance, change: i =>
        {
            i.SapAdopted = true;
            i.SapDocEntry = 77;
            change?.Invoke(i);
        });

    private static async Task<PurchaseInvoiceItem> AddLineAsync(Seed seed, Guid invoiceKey, decimal kg, Guid? origin = null)
    {
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoiceKey, ItemCode = Seed.Product, UnitOfMeasureCode = "KG", Quantity = kg,
            UnitPrice = 2m, PurchaseInvoiceItemOriginKey = origin,
        };
        seed.Db.Context.PurchaseInvoicesItems.Add(line);
        await seed.Db.SaveChangesAsync();
        return line;
    }

    private static async Task AssertRefusedAsync(Seed seed, Guid key, Guid? motherKey, string message, Guid? originAfter = null)
    {
        Assert.Equal(message, (await Assert.ThrowsAsync<DefaultException>(() => SetAsync(seed, key, motherKey))).Message);

        var saved = await seed.LoadAsync(key);
        Assert.Equal(originAfter, saved.PurchaseInvoiceOriginKey);
        Assert.All(saved.Items, l => Assert.Null(l.PurchaseInvoiceItemOriginKey));
        Assert.Equal(0, seed.Locks.LocksHeld);
    }

    [Fact]
    public async Task It_fills_only_the_pointers_and_refreshes_both_inbox_rows()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(change: i => i.RowId = MotherRowId);
        var remittance = await AdoptedAsync(seed, i => i.RowId = RemittanceRowId);
        foreach (var (rowId, situation) in new[]
                 {
                     (MotherRowId, ReceivedDfeCoverageSituation.None), (RemittanceRowId, ReceivedDfeCoverageSituation.Partial),
                 })
            seed.Db.Context.ReceivedDfes.Add(new ReceivedDfe
            {
                BranchCode = "01", AccessKey = rowId.ToString().PadLeft(44, '1'), Source = ReceivedDfeSource.SapAddon,
                PurchaseInvoiceDocEntry = rowId, CoverageSituation = situation,
            });
        await seed.Db.SaveChangesAsync();

        await SetAsync(seed, remittance.Key, mother.Key);

        var saved = await seed.LoadAsync(remittance.Key);
        Assert.Equal((mother.Key, "ana"), (saved.PurchaseInvoiceOriginKey!.Value, saved.UpdatedBy));
        Assert.Equal((await seed.LoadAsync(mother.Key)).Items.Single().Key, saved.Items.Single().PurchaseInvoiceItemOriginKey);
        Assert.Equal((Remittance, InvoiceStatus.Confirmed, true, 77),
            (saved.FutureDeliveryRole, saved.InvoiceStatus, saved.SapAdopted, saved.SapDocEntry));
        Assert.Empty(await seed.Coverage.ReadLinksAsync());

        await using var fresh = seed.Coverage.FreshContext();
        var inbox = await fresh.ReceivedDfes.ToDictionaryAsync(x => x.PurchaseInvoiceDocEntry!.Value, x => x.CoverageSituation);
        Assert.Equal((ReceivedDfeCoverageSituation.Complete, ReceivedDfeCoverageSituation.None), (inbox[MotherRowId], inbox[RemittanceRowId]));
        Assert.Empty(await fresh.FinancialDocuments.ToListAsync());
        Assert.Equal(new[] { remittance.Key, mother.Key }.Order(), seed.Locks.LockedKeys);
        Assert.Equal(0, seed.Locks.LocksHeld);
    }

    /// <summary>
    /// Mãe com linhas de 30 t (10 t já remetidas por outra) e 25 t. A remessa de 30 t e 4 t: a primeira que escolhe fica com a de 25 t,
    /// a de maior saldo, e a outra desconta o que ela tomou.
    /// </summary>
    [Fact]
    public async Task Lines_go_to_the_mother_line_with_the_largest_balance_counting_the_siblings()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var first = (await seed.LoadAsync(mother.Key)).Items.Single().Key!.Value;
        var second = (await AddLineAsync(seed, mother.Key, 25_000m)).Key!.Value;
        var other = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);
        await AddLineAsync(seed, other.Key, 10_000m, first);
        var remittance = await AdoptedAsync(seed);
        await AddLineAsync(seed, remittance.Key, 30_000m);

        await SetAsync(seed, remittance.Key, mother.Key);

        // Saldos de 20 t e 25 t: a primeira linha leva a de 25 t e a segunda, a outra.
        var origins = (await seed.LoadAsync(remittance.Key)).Items.Select(l => l.PurchaseInvoiceItemOriginKey!.Value).ToList();
        Assert.Equal(new[] { first, second }.Order(), origins.Order());
    }

    /// <summary>O aviso da adoção sem NF mãe sai com ela; outro aviso é de outro assunto e fica.</summary>
    [Theory]
    [InlineData("Remessa sem NF mãe no Siagro. Dê entrada na NF mãe e vincule.", null)]
    [InlineData("Outro aviso.", "Outro aviso.")]
    public async Task The_missing_mother_warning_leaves(string warning, string? after)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var at = new DateTime(2026, 12, 1);
        var remittance = await AdoptedAsync(seed, i => (i.SapPendingReason, i.SapPendingAt) = (warning, at));

        await SetAsync(seed, remittance.Key, mother.Key);

        var saved = await seed.LoadAsync(remittance.Key);
        Assert.Equal((after, after is null ? null : (DateTime?)at), (saved.SapPendingReason, saved.SapPendingAt));
    }

    [Fact]
    public async Task A_refused_mother_keeps_the_warning()
    {
        var seed = await Seed.CreateAsync();
        var remittance = await AdoptedAsync(seed, i => i.SapPendingReason = PurchaseFutureDeliveryRules.MissingMotherWarning);

        await AssertRefusedAsync(seed, remittance.Key, null, PurchaseFutureDeliveryRules.InvalidMotherMessage);

        Assert.Equal(PurchaseFutureDeliveryRules.MissingMotherWarning, (await seed.LoadAsync(remittance.Key)).SapPendingReason);
    }

    /// <summary>Spec §8: a mãe encerrada à mão ainda recebe remessa (o aviso é da tela).</summary>
    [Fact]
    public async Task A_mother_with_closed_remittances_is_accepted()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(change: i => i.FutureDeliveryClosedAt = new DateTime(2026, 12, 1));
        var remittance = await AdoptedAsync(seed);

        await SetAsync(seed, remittance.Key, mother.Key);

        Assert.Equal(mother.Key, (await seed.LoadAsync(remittance.Key)).PurchaseInvoiceOriginKey);
    }

    [Theory]
    [InlineData("not adopted")]
    [InlineData("pending")]
    [InlineData("common")]
    [InlineData("mother")]
    public async Task Only_a_confirmed_and_adopted_remittance_is_accepted(string reason)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var invoice = await AdoptedAsync(seed, i =>
        {
            switch (reason)
            {
                case "not adopted": i.SapAdopted = false; break;
                case "pending": i.InvoiceStatus = InvoiceStatus.Pending; break;
                case "common": i.FutureDeliveryRole = None; break;
                case "mother": i.FutureDeliveryRole = Mother; break;
            }
        });

        await AssertRefusedAsync(seed, invoice.Key, mother.Key, "Só remessa confirmada e adotada do SAP recebe a NF mãe por esta ação.");
    }

    [Fact]
    public async Task A_remittance_that_has_a_mother_keeps_it()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var other = await seed.AddMotherAsync();
        var remittance = await AdoptedAsync(seed, i => i.PurchaseInvoiceOriginKey = mother.Key);

        await AssertRefusedAsync(seed, remittance.Key, other.Key, "Esta remessa já tem NF mãe informada.", mother.Key);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("other supplier")]
    [InlineData("pending")]
    [InlineData("common")]
    public async Task An_invalid_mother_is_refused(string reason)
    {
        var seed = await Seed.CreateAsync();
        var remittance = await AdoptedAsync(seed);
        Guid? mother = reason switch
        {
            "missing" => null,
            "unknown" => Guid.NewGuid(),
            "other supplier" => (await seed.AddMotherAsync(cardCode: Seed.OtherSupplier)).Key,
            "pending" => (await seed.AddMotherAsync(InvoiceStatus.Pending)).Key,
            _ => (await seed.AddAsync(None)).Key,
        };

        await AssertRefusedAsync(seed, remittance.Key, mother, "A NF mãe informada não é uma NF mãe confirmada deste fornecedor.");
    }

    [Fact]
    public async Task A_product_missing_in_the_mother_is_refused()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddAsync(Mother, itemCode: "MILHO");
        var remittance = await AdoptedAsync(seed);

        await AssertRefusedAsync(seed, remittance.Key, mother.Key,
            $"O produto {Seed.Product} não consta na NF mãe nº {mother.TaxDocumentNumber}.");
    }

    /// <summary>Não deveria existir (sem mãe o vínculo é recusado); se existir, vale a trava de toda troca de NF mãe.</summary>
    [Fact]
    public async Task Live_coverage_links_on_the_remittance_are_refused()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await AdoptedAsync(seed);
        await seed.Coverage.AddLinkAsync((await seed.LoadAsync(remittance.Key)).Items.Single(), seed.Coverage.Contract1, 1_000m, 2_000m);

        await AssertRefusedAsync(seed, remittance.Key, mother.Key, PurchaseFutureDeliveryRules.LiveCoverageLinksMessage);
    }

    /// <summary>As duas travas: a mãe em cancelamento não recebe remessa no mesmo instante.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_busy_remittance_or_mother_refuses_and_writes_nothing(bool motherBusy)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await AdoptedAsync(seed);
        seed.Locks.BusyKeys.Add(motherBusy ? mother.Key : remittance.Key);

        await AssertRefusedAsync(seed, remittance.Key, mother.Key, FiscalCoverageManualGuard.BusyMessage);
    }

    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public async Task Without_the_feature_it_is_refused_before_the_lock(string erp)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await AdoptedAsync(seed);
        if (erp == "SAPB1")
            await seed.TurnOffAsync();
        seed.Erp = erp;

        await AssertRefusedAsync(seed, remittance.Key, mother.Key, FiscalCoverageManualGuard.DisabledMessage);
        Assert.Equal(0, seed.Locks.LockAttempts);
    }

    [Fact]
    public async Task Unknown_document_is_not_found()
    {
        var seed = await Seed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => SetAsync(seed, Guid.NewGuid(), Guid.NewGuid()));
    }
}
