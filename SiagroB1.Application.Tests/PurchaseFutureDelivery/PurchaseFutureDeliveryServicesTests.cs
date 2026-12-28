using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>As regras da entrega futura nos caminhos que gravam, confirmam, estornam e cancelam o Documento de Entrada.</summary>
public class PurchaseFutureDeliveryServicesTests
{
    private const string NotAllowed = "Este documento não pode ser NF mãe nem remessa de entrega futura.";
    private const string InvalidMother = "A NF mãe informada não é uma NF mãe confirmada deste fornecedor.";
    private const string MotherRequired = "Informe a NF mãe desta remessa antes de confirmar.";
    private const string ReverseFirst = "Estorne a confirmação para alterar a entrega futura deste documento.";
    private const string PendingOnly = "Somente documento pendente pode ser alterado. Estorne a confirmação antes.";
    private const string ReturnNotAvailable = "Devolução de NF de entrega futura ainda não está disponível.";

    private static async Task RefusesAsync(string message, Func<Task> act) =>
        Assert.Equal(message, (await Assert.ThrowsAsync<DefaultException>(act)).Message);

    private static async Task RefusesForRemittancesAsync(Func<Task> act) =>
        Assert.StartsWith("Esta NF mãe tem remessas vinculadas (nº ", (await Assert.ThrowsAsync<DefaultException>(act)).Message);

    // --- criar ---

    [Fact]
    public async Task Create_stores_the_mother_and_the_origin_line_of_the_remittance()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();

        var saved = await seed.CreateAsync(Seed.Body(Remittance, mother.Key));

        Assert.Equal((Remittance, (Guid?)mother.Key), (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
        Assert.Equal(mother.Items.Single().Key, saved.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    [Fact]
    public async Task Create_accepts_a_remittance_without_mother_and_drops_a_line_origin_sent_by_the_client()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var body = Seed.Body(Remittance);
        body.Items.Single().PurchaseInvoiceItemOriginKey = mother.Items.Single().Key;

        var saved = await seed.CreateAsync(body);

        Assert.Equal((Remittance, (Guid?)null), (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
        Assert.Null(saved.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    [Fact]
    public async Task Create_refuses_an_invalid_mother_and_a_forbidden_document()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(cardCode: Seed.OtherSupplier);
        var cte = Seed.Body(Mother);
        cte.TaxDocumentKind = TaxDocumentKind.Nfse;

        await RefusesAsync(InvalidMother, () => seed.CreateAsync(Seed.Body(Remittance, mother.Key)));
        await RefusesAsync(NotAllowed, () => seed.CreateAsync(cte));
    }

    [Theory]
    [InlineData(None)]
    [InlineData(Mother)]
    public async Task Create_clears_the_pointers_of_a_normal_document_that_is_not_a_remittance(PurchaseFutureDeliveryRole role)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var body = Seed.Body(role, mother.Key);
        body.Items.Single().PurchaseInvoiceItemOriginKey = mother.Items.Single().Key;

        var saved = await seed.CreateAsync(body);

        Assert.Null(saved.PurchaseInvoiceOriginKey);
        Assert.Null(saved.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    [Theory]
    [InlineData(Mother)]
    [InlineData(Remittance)]
    public async Task Return_of_a_mother_or_remittance_is_refused(PurchaseFutureDeliveryRole role)
    {
        var seed = await Seed.CreateAsync();
        var origin = await seed.AddAsync(role);

        await RefusesAsync(ReturnNotAvailable,
            () => seed.CreateAsync(Seed.Body(None, origin.Key, PurchaseInvoiceType.Return)));
    }

    [Fact]
    public async Task Return_of_a_common_document_keeps_its_pointers_through_create_and_update()
    {
        var seed = await Seed.CreateAsync();
        var origin = await seed.AddAsync(None);
        var body = Seed.Body(None, origin.Key, PurchaseInvoiceType.Return);
        body.Items.Single().PurchaseInvoiceItemOriginKey = origin.Items.Single().Key;

        await seed.CreateAsync(body);
        var saved = await seed.PatchAsync(body.Key, b => b.Comments = "editado");

        Assert.Equal("editado", saved.Comments);
        Assert.Equal(origin.Key, saved.PurchaseInvoiceOriginKey);
        Assert.Equal(origin.Items.Single().Key, saved.Items.Single().PurchaseInvoiceItemOriginKey);
        Assert.Empty(seed.Locks.LockedKeys);
    }

    // --- alterar ---

    [Fact]
    public async Task Update_of_a_pending_document_sets_the_role_and_the_mother_under_the_document_lock()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending);

        var saved = await seed.PatchAsync(invoice.Key, b =>
        {
            b.FutureDeliveryRole = Remittance;
            b.PurchaseInvoiceOriginKey = mother.Key;
        });

        Assert.Equal((Remittance, (Guid?)mother.Key), (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
        Assert.Equal(mother.Items.Single().Key, saved.Items.Single().PurchaseInvoiceItemOriginKey);
        Assert.Equal([invoice.Key], seed.Locks.LockedKeys);
        Assert.Equal(0, seed.Locks.LocksHeld);
    }

    [Fact]
    public async Task Update_fills_the_origin_of_a_line_added_in_the_same_body()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await seed.CreateAsync(Seed.Body(Remittance, mother.Key));

        var saved = await seed.PatchAsync(remittance.Key, b => b.Items.Add(new PurchaseInvoiceItem
            { Key = Guid.NewGuid(), ItemCode = Seed.Product, UnitOfMeasureCode = "KG", Quantity = 5m, UnitPrice = 2m }));

        Assert.Equal(2, saved.Items.Count);
        Assert.All(saved.Items, l => Assert.Equal(mother.Items.Single().Key, l.PurchaseInvoiceItemOriginKey));
    }

    [Fact]
    public async Task Update_that_leaves_remittance_or_removes_the_mother_clears_the_line_origins()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var toNone = await seed.CreateAsync(Seed.Body(Remittance, mother.Key));
        var noMother = await seed.CreateAsync(Seed.Body(Remittance, mother.Key));

        var common = await seed.PatchAsync(toNone.Key, b => b.FutureDeliveryRole = None);
        var unlinked = await seed.PatchAsync(noMother.Key, b => b.PurchaseInvoiceOriginKey = null);

        Assert.Equal((None, (Guid?)null), (common.FutureDeliveryRole, common.PurchaseInvoiceOriginKey));
        Assert.Equal((Remittance, (Guid?)null), (unlinked.FutureDeliveryRole, unlinked.PurchaseInvoiceOriginKey));
        Assert.All(common.Items.Concat(unlinked.Items), l => Assert.Null(l.PurchaseInvoiceItemOriginKey));
    }

    [Fact]
    public async Task Update_refused_while_the_document_is_locked_by_another_operation()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending);
        seed.Locks.BusyKeys.Add(invoice.Key);

        await Assert.ThrowsAsync<DefaultException>(() => seed.PatchAsync(invoice.Key, b => b.FutureDeliveryRole = Mother));
        await seed.PatchAsync(invoice.Key, b => b.Comments = "sem trava");
    }

    [Fact]
    public async Task Confirmed_document_refuses_another_role_or_mother_with_its_own_message()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var other = await seed.AddMotherAsync();
        var common = await seed.AddAsync(None);
        var remittance = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);

        await RefusesAsync(ReverseFirst, () => seed.PatchAsync(common.Key, b => b.FutureDeliveryRole = Mother));
        await RefusesAsync(ReverseFirst, () => seed.PatchAsync(mother.Key, b => b.FutureDeliveryRole = Remittance));
        await RefusesAsync(ReverseFirst, () => seed.PatchAsync(remittance.Key, b => b.PurchaseInvoiceOriginKey = other.Key));

        Assert.Equal((Remittance, (Guid?)mother.Key),
            ((await seed.LoadAsync(remittance.Key)).FutureDeliveryRole, (await seed.LoadAsync(remittance.Key)).PurchaseInvoiceOriginKey));
    }

    /// <summary>O corpo inteiro que não conhece os campos (PUT) cai na recusa geral de documento confirmado, e nada muda.</summary>
    [Fact]
    public async Task Confirmed_document_keeps_role_and_mother_when_the_body_omits_them()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);

        await RefusesAsync(PendingOnly, () => seed.PatchAsync(remittance.Key, b =>
        {
            b.FutureDeliveryRole = None;
            b.PurchaseInvoiceOriginKey = null;
        }));

        var saved = await seed.LoadAsync(remittance.Key);
        Assert.Equal((Remittance, (Guid?)mother.Key), (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
    }

    /// <summary>A mãe volta a Pendente só pelo SAP; com remessa viva ou remessas encerradas, o papel não pode sumir.</summary>
    [Fact]
    public async Task Pending_mother_does_not_leave_the_role_with_live_remittances_or_closed()
    {
        var seed = await Seed.CreateAsync();
        var withRemittance = await seed.AddMotherAsync(InvoiceStatus.Pending);
        await seed.AddRemittanceAsync(withRemittance.Key);
        var closed = await seed.AddMotherAsync(InvoiceStatus.Pending, change: i => i.FutureDeliveryClosedAt = new DateTime(2026, 12, 1));

        await RefusesForRemittancesAsync(() => seed.PatchAsync(withRemittance.Key, b => b.FutureDeliveryRole = None));
        await RefusesAsync("As remessas desta NF mãe estão encerradas. Reabra as remessas antes de alterar a entrega futura.",
            () => seed.PatchAsync(closed.Key, b => b.FutureDeliveryRole = None));

        Assert.Equal("ok", (await seed.PatchAsync(closed.Key, b => b.Comments = "ok")).Comments);
    }

    // --- papel e NF mãe com vínculo de cobertura vigente ---

    private const string ReverseLinksFirst =
        "Estorne os vínculos de cobertura deste documento antes de alterar a entrega futura.";

    private static async Task LinkAsync(Seed seed, PurchaseInvoice invoice, FiscalCoverageStatus status = FiscalCoverageStatus.Pending) =>
        await seed.Coverage.AddLinkAsync(invoice.Items.Single(), seed.Coverage.Contract1, 1_000m, 2_000m, status: status);

    [Theory]
    [InlineData(None, Mother, FiscalCoverageStatus.Pending)]
    [InlineData(None, Mother, FiscalCoverageStatus.Active)]
    [InlineData(None, Remittance, FiscalCoverageStatus.Pending)]
    [InlineData(Mother, None, FiscalCoverageStatus.Pending)]
    [InlineData(Mother, Remittance, FiscalCoverageStatus.Pending)]
    [InlineData(Remittance, None, FiscalCoverageStatus.Pending)]
    [InlineData(Remittance, Mother, FiscalCoverageStatus.Pending)]
    public async Task Role_does_not_change_with_a_live_coverage_link(PurchaseFutureDeliveryRole from, PurchaseFutureDeliveryRole to,
        FiscalCoverageStatus status)
    {
        var seed = await Seed.CreateAsync();
        var mother = (await seed.AddMotherAsync()).Key;
        Guid? OriginOf(PurchaseFutureDeliveryRole role) => role == Remittance ? mother : null;
        var invoice = await seed.AddAsync(from, InvoiceStatus.Pending, mother: OriginOf(from));
        await LinkAsync(seed, invoice, status);

        await RefusesAsync(ReverseLinksFirst, () => seed.PatchAsync(invoice.Key, b =>
        {
            b.FutureDeliveryRole = to;
            b.PurchaseInvoiceOriginKey = OriginOf(to);
        }));

        var saved = await seed.LoadAsync(invoice.Key);
        Assert.Equal((from, OriginOf(from)), (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mother_of_the_remittance_does_not_change_with_a_live_coverage_link(bool anotherMother)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        Guid? target = anotherMother ? (await seed.AddMotherAsync()).Key : null;
        var remittance = await seed.AddRemittanceAsync(mother.Key);
        await LinkAsync(seed, remittance);

        await RefusesAsync(ReverseLinksFirst, () => seed.PatchAsync(remittance.Key, b => b.PurchaseInvoiceOriginKey = target));

        Assert.Equal((Guid?)mother.Key, (await seed.LoadAsync(remittance.Key)).PurchaseInvoiceOriginKey);
    }

    /// <summary>Estornado não prende, nem o plano de cobertura (que não é vínculo).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reversed_link_or_coverage_plan_does_not_hold_the_role(bool plan)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending);
        if (plan)
            await seed.Coverage.AddPlanAsync(invoice.Items.Single(), seed.Coverage.Contract1, 1_000m, 2_000m);
        else
            await LinkAsync(seed, invoice, FiscalCoverageStatus.Reversed);

        Assert.Equal(Mother, (await seed.PatchAsync(invoice.Key, b => b.FutureDeliveryRole = Mother)).FutureDeliveryRole);
    }

    /// <summary>Sem trocar papel nem mãe, o vínculo vigente não impede gravar; o ponteiro que sobra no documento comum não conta.</summary>
    [Fact]
    public async Task Saving_without_changing_the_role_is_not_held_by_live_links()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        foreach (var invoice in new[]
                 {
                     await seed.AddAsync(None, InvoiceStatus.Pending),
                     await seed.AddAsync(None, InvoiceStatus.Pending, mother: mother.Key),
                     await seed.AddMotherAsync(InvoiceStatus.Pending),
                     await seed.AddRemittanceAsync(mother.Key),
                 })
        {
            await LinkAsync(seed, invoice);

            Assert.Equal("editado", (await seed.PatchAsync(invoice.Key, b => b.Comments = "editado")).Comments);
        }
    }

    // --- conciliação antiga ainda não convertida ---

    private static async Task<PurchaseFiscalReconciliation> ReconcileOldAsync(Seed seed, PurchaseInvoice invoice)
    {
        var tx = await seed.Coverage.AddTransactionAsync(seed.Coverage.Contract1, 1_000m);
        return await seed.Coverage.AddReconciliationAsync(invoice.Items.Single(), tx, 1_000m);
    }

    /// <summary>A linha antiga pode ter firme: como mãe somaria com o dela, como remessa ficaria vivo até a conversão.</summary>
    [Theory]
    [InlineData(Mother)]
    [InlineData(Remittance)]
    public async Task Role_does_not_change_with_an_unconverted_old_reconciliation(PurchaseFutureDeliveryRole to)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending);
        await ReconcileOldAsync(seed, invoice);

        await RefusesAsync(ReverseLinksFirst, () => seed.PatchAsync(invoice.Key, b =>
        {
            b.FutureDeliveryRole = to;
            b.PurchaseInvoiceOriginKey = to == Remittance ? mother.Key : null;
        }));

        Assert.Equal(None, (await seed.LoadAsync(invoice.Key)).FutureDeliveryRole);
        Assert.Equal("editado", (await seed.PatchAsync(invoice.Key, b => b.Comments = "editado")).Comments);
    }

    [Theory]
    [InlineData("convertida e estornada")]
    [InlineData("vínculo da linha antiga estornado, sem a marca")]
    [InlineData("removida")]
    [InlineData("de outro documento")]
    public async Task Role_changes_when_no_unconverted_reconciliation_is_left(string situation)
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending);
        var old = await ReconcileOldAsync(seed,
            situation == "de outro documento" ? await seed.AddAsync(None, InvoiceStatus.Pending) : invoice);
        var row = await seed.Db.Context.PurchaseFiscalReconciliations.SingleAsync(r => r.Key == old.Key);
        if (situation == "removida")
            seed.Db.Context.Remove(row);
        else if (situation == "convertida e estornada")
        {
            row.ConvertedAt = new DateTime(2026, 12, 2);
            await LinkAsync(seed, invoice, FiscalCoverageStatus.Reversed);
        }
        else if (situation != "de outro documento")
            seed.Db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink
            {
                Key = old.Key, Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = old.PurchaseInvoiceItemKey,
                PurchaseContractKey = seed.Coverage.Contract1.Key, StorageTransactionKey = old.StorageTransactionKey,
                Quantity = 1_000m, Amount = 2_000m, Status = FiscalCoverageStatus.Reversed, CreatedBy = "teste",
            });
        await seed.Db.SaveChangesAsync();

        Assert.Equal(Mother, (await seed.PatchAsync(invoice.Key, b => b.FutureDeliveryRole = Mother)).FutureDeliveryRole);
    }

    /// <summary>As recusas com texto próprio vêm antes: mãe com remessas encerradas.</summary>
    [Fact]
    public async Task Closed_mother_with_a_live_link_keeps_its_own_message()
    {
        var seed = await Seed.CreateAsync();
        var closed = await seed.AddMotherAsync(InvoiceStatus.Pending, change: i => i.FutureDeliveryClosedAt = new DateTime(2026, 12, 1));
        await LinkAsync(seed, closed);

        await RefusesAsync("As remessas desta NF mãe estão encerradas. Reabra as remessas antes de alterar a entrega futura.",
            () => seed.PatchAsync(closed.Key, b => b.FutureDeliveryRole = None));
    }

    // --- linhas pela grade ---

    [Fact]
    public async Task Grid_lines_of_a_remittance_get_the_origin_and_refuse_a_product_missing_in_the_mother()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await seed.CreateAsync(Seed.Body(Remittance, mother.Key));
        var apply = TaxTestServices.InactivePurchaseApply(seed.Db);
        var create = new PurchaseInvoicesItemsCreateService(seed.Db, new FakeItemService(), apply, futureDelivery: seed.Rules());
        var update = new PurchaseInvoicesItemsUpdateService(seed.Db, new FakeItemService(), apply, futureDelivery: seed.Rules());
        PurchaseInvoiceItem Line(string item) => new()
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = remittance.Key, ItemCode = item, UnitOfMeasureCode = "KG", Quantity = 1m,
            UnitPrice = 2m,
        };

        await RefusesAsync($"O produto MILHO não consta na NF mãe nº {mother.TaxDocumentNumber}.",
            () => create.ExecuteAsync(Line("MILHO"), "tester"));
        seed.Db.Context.ChangeTracker.Clear();
        await create.ExecuteAsync(Line(Seed.Product), "tester");
        var edited = (await seed.LoadAsync(remittance.Key)).Items.First();
        edited.PurchaseInvoiceItemOriginKey = null;
        edited.Quantity = 7m;
        await update.ExecuteAsync(edited.Key!.Value, edited, "tester");

        var saved = await seed.LoadAsync(remittance.Key);
        Assert.Equal(2, saved.Items.Count);
        Assert.Contains(saved.Items, l => l.Quantity == 7m);
        Assert.All(saved.Items, l => Assert.Equal(mother.Items.Single().Key, l.PurchaseInvoiceItemOriginKey));
    }

    /// <summary>Mãe com a linha do cenário (30.000 kg) e outra do mesmo produto, de 20.000 kg; devolve as duas chaves.</summary>
    private static async Task<(PurchaseInvoice Mother, Guid Larger, Guid Smaller)> TwoLineMotherAsync(PurchaseFutureDeliverySeed seed)
    {
        var mother = await seed.AddMotherAsync();
        var smaller = Guid.NewGuid();
        seed.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = smaller, PurchaseInvoiceKey = mother.Key, ItemCode = Seed.Product, UnitOfMeasureCode = "KG", Quantity = 20_000m,
            UnitPrice = 2m,
        });
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
        return (mother, mother.Items.Single().Key!.Value, smaller);
    }

    /// <summary>
    /// O ponteiro gravado não se move sozinho: nem ao salvar (com o ponteiro no corpo ou sem ele), nem ao confirmar depois de
    /// outra remessa ter mudado o saldo das linhas da mãe.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stored_origin_line_survives_saving_and_confirming(bool chosenByTheUser)
    {
        var seed = await Seed.CreateAsync();
        var (mother, larger, smaller) = await TwoLineMotherAsync(seed);
        var body = Seed.Body(Remittance, mother.Key);
        if (chosenByTheUser)
            body.Items.Single().PurchaseInvoiceItemOriginKey = smaller;
        var expected = chosenByTheUser ? smaller : larger;
        var remittance = await seed.CreateAsync(body);
        Assert.Equal(expected, remittance.Items.Single().PurchaseInvoiceItemOriginKey);

        // A outra remessa esgota a linha apontada: a preferida passa a ser a outra.
        await seed.AddAsync(Remittance, mother: mother.Key, change: i =>
        {
            i.Items.Single().Quantity = chosenByTheUser ? 20_000m : 30_000m;
            i.Items.Single().PurchaseInvoiceItemOriginKey = expected;
        });

        Assert.Equal(expected, (await seed.PatchAsync(remittance.Key, b => b.Comments = "x")).Items.Single().PurchaseInvoiceItemOriginKey);
        Assert.Equal(expected, (await seed.PatchAsync(remittance.Key, b => b.Items.Single().PurchaseInvoiceItemOriginKey = null))
            .Items.Single().PurchaseInvoiceItemOriginKey);

        seed.Db.Context.ChangeTracker.Clear();
        await seed.Confirm().ExecuteAsync(remittance.Key, "tester");
        Assert.Equal(expected, (await seed.LoadAsync(remittance.Key)).Items.Single().PurchaseInvoiceItemOriginKey);
    }

    /// <summary>Pela grade chega uma linha só: a nova desconta o que a linha já gravada da mesma remessa tomou.</summary>
    [Fact]
    public async Task Grid_line_sees_what_the_stored_lines_of_the_remittance_took()
    {
        var seed = await Seed.CreateAsync();
        var (mother, larger, smaller) = await TwoLineMotherAsync(seed);
        var body = Seed.Body(Remittance, mother.Key);
        body.Items.Single().Quantity = 25_000m;
        var remittance = await seed.CreateAsync(body);
        seed.Db.Context.ChangeTracker.Clear();
        var apply = TaxTestServices.InactivePurchaseApply(seed.Db);
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = remittance.Key, ItemCode = Seed.Product, UnitOfMeasureCode = "KG",
            Quantity = 1_000m, UnitPrice = 2m,
        };

        await new PurchaseInvoicesItemsCreateService(seed.Db, new FakeItemService(), apply, futureDelivery: seed.Rules())
            .ExecuteAsync(line, "tester");
        seed.Db.Context.ChangeTracker.Clear();
        var saved = (await seed.LoadAsync(remittance.Key)).Items.ToDictionary(l => l.Quantity);
        Assert.Equal((larger, smaller), (saved[25_000m].PurchaseInvoiceItemOriginKey, saved[1_000m].PurchaseInvoiceItemOriginKey));

        // Editar a linha pela grade, sem mandar o ponteiro, também não o move.
        var edited = saved[25_000m];
        (edited.Quantity, edited.PurchaseInvoiceItemOriginKey) = (500m, null);
        await seed.AddAsync(Remittance, mother: mother.Key, change: i => i.Items.Single().PurchaseInvoiceItemOriginKey = larger);
        await new PurchaseInvoicesItemsUpdateService(seed.Db, new FakeItemService(), apply, futureDelivery: seed.Rules())
            .ExecuteAsync(edited.Key!.Value, edited, "tester");
        Assert.Equal(larger, (await seed.LoadAsync(remittance.Key)).Items.Single(l => l.Quantity == 500m).PurchaseInvoiceItemOriginKey);
    }

    // --- confirmar ---

    [Fact]
    public async Task Confirm_needs_the_mother_of_the_remittance()
    {
        var seed = await Seed.CreateAsync();
        var orphan = await seed.AddRemittanceAsync(null);
        var linked = await seed.AddRemittanceAsync((await seed.AddMotherAsync()).Key);

        await RefusesAsync(MotherRequired, () => seed.Confirm().ExecuteAsync(orphan.Key, "tester"));
        seed.Db.Context.ChangeTracker.Clear();
        await seed.Confirm().ExecuteAsync(linked.Key, "tester");

        Assert.Equal(InvoiceStatus.Pending, (await seed.LoadAsync(orphan.Key)).InvoiceStatus);
        var saved = await seed.LoadAsync(linked.Key);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.NotNull(saved.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    [Fact]
    public async Task Confirm_checks_again_the_mother_the_role_and_the_origin_of_a_return()
    {
        var seed = await Seed.CreateAsync();
        var cancelled = await seed.AddRemittanceAsync((await seed.AddMotherAsync(InvoiceStatus.Cancelled)).Key);
        var serviceInvoice = await seed.AddAsync(Mother, InvoiceStatus.Pending, change: i => i.TaxDocumentKind = TaxDocumentKind.Nfse);
        var back = await seed.AddAsync(None, InvoiceStatus.Pending, mother: (await seed.AddMotherAsync()).Key,
            type: PurchaseInvoiceType.Return);

        await RefusesAsync(InvalidMother, () => seed.Confirm().ExecuteAsync(cancelled.Key, "tester"));
        await RefusesAsync(NotAllowed, () => seed.Confirm().ExecuteAsync(serviceInvoice.Key, "tester"));
        await RefusesAsync(ReturnNotAvailable, () => seed.Confirm().ExecuteAsync(back.Key, "tester"));
    }

    [Fact]
    public async Task Confirm_accepts_a_mother_and_a_common_document()
    {
        var seed = await Seed.CreateAsync();
        foreach (var role in new[] { Mother, None })
        {
            var invoice = await seed.AddAsync(role, InvoiceStatus.Pending);
            await seed.Confirm().ExecuteAsync(invoice.Key, "tester");
            Assert.Equal(InvoiceStatus.Confirmed, (await seed.LoadAsync(invoice.Key)).InvoiceStatus);
        }
    }

    /// <summary>A nota já está lançada no SAP: a adoção confirma a remessa sem mãe, e a mãe é informada depois.</summary>
    [Fact]
    public async Task Adoption_confirms_a_remittance_without_mother()
    {
        var seed = await Seed.CreateAsync();
        var orphan = await seed.AddRemittanceAsync(null);

        await seed.Confirm().ConfirmAdoptedAsync(orphan.Key, 700, 4001, "tester");

        var saved = await seed.LoadAsync(orphan.Key);
        Assert.Equal((InvoiceStatus.Confirmed, true, Remittance), (saved.InvoiceStatus, saved.SapAdopted, saved.FutureDeliveryRole));
    }

    // --- estornar e cancelar ---

    [Fact]
    public async Task Mother_with_live_remittances_is_not_reversed_nor_cancelled_by_the_user()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        await seed.AddRemittanceAsync(mother.Key);

        await RefusesForRemittancesAsync(() => seed.Reverse().ExecuteAsync(mother.Key, "tester"));
        await RefusesForRemittancesAsync(() => seed.Cancel().ExecuteAsync(mother.Key, "tester"));
        await RefusesForRemittancesAsync(() => seed.Cancel().EnsureCanCancelAsync(mother.Key));

        Assert.Equal(InvoiceStatus.Confirmed, (await seed.LoadAsync(mother.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Mother_without_live_remittances_is_reversed_and_cancelled()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Cancelled);

        await seed.Reverse().ExecuteAsync(mother.Key, "tester");
        Assert.Equal(InvoiceStatus.Pending, (await seed.LoadAsync(mother.Key)).InvoiceStatus);
        seed.Db.Context.ChangeTracker.Clear();
        await seed.Cancel().ExecuteAsync(mother.Key, "tester");
        Assert.Equal(InvoiceStatus.Cancelled, (await seed.LoadAsync(mother.Key)).InvoiceStatus);
    }

    /// <summary>Cancelada fora do Siagro (SAP ou SEFAZ), a mãe acompanha e as remessas ficam como estão.</summary>
    [Fact]
    public async Task Cancellation_that_already_happened_outside_is_followed_and_the_remittances_stay()
    {
        var seed = await Seed.CreateAsync();
        var inSap = await seed.AddMotherAsync();
        var inSefaz = await seed.AddMotherAsync(change: i => i.NfeStatus = NfeStatus.Cancelled);
        var remittances = new[]
        {
            await seed.AddRemittanceAsync(inSap.Key, InvoiceStatus.Confirmed),
            await seed.AddRemittanceAsync(inSefaz.Key, InvoiceStatus.Confirmed),
        };

        Assert.True(await seed.Reverse().ExecuteAsync(inSap.Key, "sync", sapAlreadyCancelled: true));
        await seed.Cancel().CancelAfterNfeAsync(inSefaz.Key, "sync");

        Assert.Equal(InvoiceStatus.Pending, (await seed.LoadAsync(inSap.Key)).InvoiceStatus);
        Assert.Equal(InvoiceStatus.Cancelled, (await seed.LoadAsync(inSefaz.Key)).InvoiceStatus);
        foreach (var remittance in remittances)
        {
            var saved = await seed.LoadAsync(remittance.Key);
            Assert.Equal((InvoiceStatus.Confirmed, remittance.PurchaseInvoiceOriginKey), (saved.InvoiceStatus, saved.PurchaseInvoiceOriginKey));
        }
    }

    private const string CancelledMother = "A NF mãe desta remessa foi cancelada.";

    private static async Task SetReasonAsync(Seed seed, Guid key, string? reason)
    {
        var stored = await seed.Db.Context.PurchaseInvoices.SingleAsync(i => i.Key == key);
        stored.SapPendingReason = reason;
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>Spec §6.2: as remessas não são canceladas; passam a mostrar o aviso, que sai quando a mãe volta a valer.</summary>
    [Fact]
    public async Task Remittances_warn_when_the_mother_is_cancelled_in_sap_and_stop_when_it_is_confirmed_again()
    {
        var seed = await Seed.CreateAsync();
        var (mother, other) = (await seed.AddMotherAsync(), await seed.AddMotherAsync());
        var confirmed = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);
        var pending = await seed.AddRemittanceAsync(mother.Key);
        var cancelled = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Cancelled);
        var occupied = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);
        var unrelated = await seed.AddRemittanceAsync(other.Key, InvoiceStatus.Confirmed);
        await SetReasonAsync(seed, occupied.Key, "Outro aviso.");
        async Task<string?[]> ReasonsAsync()
        {
            var reasons = new List<string?>();
            foreach (var r in new[] { confirmed, pending, cancelled, occupied, unrelated })
                reasons.Add((await seed.LoadAsync(r.Key)).SapPendingReason);
            return [.. reasons];
        }

        await seed.Reverse().ExecuteAsync(mother.Key, "sync", sapAlreadyCancelled: true);
        Assert.Equal([CancelledMother, CancelledMother, null, "Outro aviso.", null], await ReasonsAsync());
        Assert.NotNull((await seed.LoadAsync(confirmed.Key)).SapPendingAt);

        seed.Db.Context.ChangeTracker.Clear();
        await seed.Confirm().ExecuteAsync(mother.Key, "tester");
        Assert.Equal([null, null, null, "Outro aviso.", null], await ReasonsAsync());
        Assert.Null((await seed.LoadAsync(confirmed.Key)).SapPendingAt);
    }

    [Fact]
    public async Task Cancelled_mother_does_not_warn_with_the_coverage_off()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);
        await seed.TurnOffAsync();
        seed.Db.Context.ChangeTracker.Clear();

        await seed.Reverse().ExecuteAsync(mother.Key, "sync", sapAlreadyCancelled: true);

        Assert.Null((await seed.LoadAsync(remittance.Key)).SapPendingReason);
    }

    /// <summary>O aviso é da mãe apontada: sai quando a remessa troca de mãe ou deixa de ter uma.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_mother_warning_leaves_with_the_mother(bool anotherMother)
    {
        var seed = await Seed.CreateAsync();
        var (mother, other) = (await seed.AddMotherAsync(), await seed.AddMotherAsync());
        var remittance = await seed.AddRemittanceAsync(mother.Key);
        await seed.Reverse().ExecuteAsync(mother.Key, "sync", sapAlreadyCancelled: true);
        Assert.Equal(CancelledMother, (await seed.LoadAsync(remittance.Key)).SapPendingReason);

        var saved = await seed.PatchAsync(remittance.Key, i => i.PurchaseInvoiceOriginKey = anotherMother ? other.Key : null);

        Assert.Equal((anotherMother ? other.Key : (Guid?)null, (string?)null), (saved.PurchaseInvoiceOriginKey, saved.SapPendingReason));
    }

    // --- a caixa de NF-e recebidas acompanha ---

    private const int MotherRowId = 901;
    private const int RemittanceRowId = 902;

    private static async Task AddInboxRowAsync(PurchaseFutureDeliverySeed seed, int rowId, ReceivedDfeCoverageSituation situation)
    {
        seed.Db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = rowId.ToString().PadLeft(44, '1'), Source = ReceivedDfeSource.SapAddon,
            PurchaseInvoiceDocEntry = rowId, CoverageSituation = situation,
        });
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
    }

    private static async Task<Dictionary<string, (int? Entry, ReceivedDfeCoverageSituation Situation)>> InboxAsync(PurchaseFutureDeliverySeed seed)
    {
        await using var fresh = seed.Coverage.FreshContext();
        return await fresh.ReceivedDfes.AsNoTracking()
            .ToDictionaryAsync(x => x.AccessKey[^3..], x => (x.PurchaseInvoiceDocEntry, x.CoverageSituation));
    }

    /// <summary>Confirmar, estornar, confirmar de novo e cancelar a remessa: a linha da mãe acompanha sem esperar a sincronização.</summary>
    [Fact]
    public async Task Inbox_row_of_the_mother_follows_the_confirmation_the_reversal_and_the_cancellation_of_the_remittance()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(change: i => i.RowId = MotherRowId);
        var remittance = await seed.AddAsync(Remittance, InvoiceStatus.Pending, mother: mother.Key, change: i => i.RowId = RemittanceRowId);
        await AddInboxRowAsync(seed, MotherRowId, ReceivedDfeCoverageSituation.None);
        await AddInboxRowAsync(seed, RemittanceRowId, ReceivedDfeCoverageSituation.Partial);

        await seed.Confirm().ExecuteAsync(remittance.Key, "tester");
        var confirmed = await InboxAsync(seed);
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.Complete), confirmed["901"]);
        Assert.Equal((RemittanceRowId, ReceivedDfeCoverageSituation.None), confirmed["902"]); // sem vínculo dela

        seed.Db.Context.ChangeTracker.Clear();
        await seed.Reverse().ExecuteAsync(remittance.Key, "tester");
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.None), (await InboxAsync(seed))["901"]);

        seed.Db.Context.ChangeTracker.Clear();
        await seed.Confirm().ExecuteAsync(remittance.Key, "tester");
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.Complete), (await InboxAsync(seed))["901"]);

        seed.Db.Context.ChangeTracker.Clear();
        await seed.Cancel().ExecuteAsync(remittance.Key, "tester");
        var cancelled = await InboxAsync(seed);
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.None), cancelled["901"]);
        Assert.Equal((null, ReceivedDfeCoverageSituation.None), cancelled["902"]);
    }

    [Fact]
    public async Task Inbox_row_of_the_mother_is_recomputed_by_her_own_confirmation_and_reversal_and_freed_by_the_cancellation()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(InvoiceStatus.Pending, change: i => i.RowId = MotherRowId);
        await AddInboxRowAsync(seed, MotherRowId, ReceivedDfeCoverageSituation.Complete);

        await seed.Confirm().ExecuteAsync(mother.Key, "tester");
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.None), (await InboxAsync(seed))["901"]);

        await SetInboxAsync(seed, ReceivedDfeCoverageSituation.Partial);
        await seed.Reverse().ExecuteAsync(mother.Key, "tester");
        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.None), (await InboxAsync(seed))["901"]);

        await SetInboxAsync(seed, ReceivedDfeCoverageSituation.Partial);
        await seed.Cancel().ExecuteAsync(mother.Key, "tester");
        Assert.Equal((null, ReceivedDfeCoverageSituation.None), (await InboxAsync(seed))["901"]);
    }

    private static async Task SetInboxAsync(PurchaseFutureDeliverySeed seed, ReceivedDfeCoverageSituation situation)
    {
        seed.Db.Context.ChangeTracker.Clear();
        (await seed.Db.Context.ReceivedDfes.SingleAsync()).CoverageSituation = situation;
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>Documento comum: confirmar não mexe na caixa, como antes (a sincronização é que recalcula).</summary>
    [Fact]
    public async Task Confirming_a_common_document_leaves_the_inbox_alone()
    {
        var seed = await Seed.CreateAsync();
        var invoice = await seed.AddAsync(None, InvoiceStatus.Pending, change: i => i.RowId = MotherRowId);
        await AddInboxRowAsync(seed, MotherRowId, ReceivedDfeCoverageSituation.Partial);

        await seed.Confirm().ExecuteAsync(invoice.Key, "tester");

        Assert.Equal((MotherRowId, ReceivedDfeCoverageSituation.Partial), (await InboxAsync(seed))["901"]);
    }

    // --- desligado (STANDALONE ou chave de compra desligada) ---

    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public async Task Without_the_feature_the_role_is_never_set_and_nothing_else_changes(string erp)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var storedMother = await seed.AddMotherAsync(InvoiceStatus.Pending);
        var orphan = await seed.AddRemittanceAsync(null);
        await seed.AddRemittanceAsync(mother.Key);
        if (erp == "SAPB1")
            await seed.TurnOffAsync();
        seed.Erp = erp;

        var created = await seed.CreateAsync(Seed.Body(Mother, mother.Key));
        var updated = await seed.PatchAsync(created.Key, b => b.FutureDeliveryRole = Remittance);
        var kept = await seed.PatchAsync(storedMother.Key, b => { b.FutureDeliveryRole = None; b.Comments = "editado"; });
        var back = await seed.CreateAsync(Seed.Body(None, mother.Key, PurchaseInvoiceType.Return));
        await seed.Confirm().ExecuteAsync(orphan.Key, "tester");
        seed.Db.Context.ChangeTracker.Clear();
        await seed.Cancel().ExecuteAsync(mother.Key, "tester");

        Assert.Equal((None, None), (created.FutureDeliveryRole, updated.FutureDeliveryRole));
        // O ponteiro continua como hoje: gravado como veio.
        Assert.Equal((Guid?)mother.Key, updated.PurchaseInvoiceOriginKey);
        Assert.Equal((Mother, "editado"), (kept.FutureDeliveryRole, kept.Comments));
        Assert.Equal((Guid?)mother.Key, back.PurchaseInvoiceOriginKey);
        Assert.Equal(InvoiceStatus.Confirmed, (await seed.LoadAsync(orphan.Key)).InvoiceStatus);
        Assert.Equal(InvoiceStatus.Cancelled, (await seed.LoadAsync(mother.Key)).InvoiceStatus);
        Assert.Empty(seed.Locks.LockedKeys);
    }

    // ---------- papel na caixa de recebidas ----------

    /// <summary>Criar, trocar o papel e excluir o documento: a linha da caixa segue o papel dele e, sem ele, volta ao CFOP.</summary>
    [Fact]
    public async Task Inbox_row_follows_the_document_and_returns_to_its_cfop()
    {
        const int rowId = 77;
        var accessKey = new string('3', 44);
        var seed = await PurchaseFutureDeliverySeed.CreateAsync();
        seed.Db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = accessKey, Source = ReceivedDfeSource.SapAddon, Cfop = "5117",
            FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance,
        });
        await seed.Db.SaveChangesAsync();
        var body = PurchaseFutureDeliverySeed.Body(PurchaseFutureDeliveryRole.Mother);
        (body.RowId, body.ChaveNFe) = (rowId, accessKey);

        var saved = await seed.CreateAsync(body);
        Assert.Equal((rowId, PurchaseFutureDeliveryRole.Mother), await RowAsync());

        await seed.PatchAsync(saved.Key, i => i.FutureDeliveryRole = PurchaseFutureDeliveryRole.None);
        Assert.Equal((rowId, PurchaseFutureDeliveryRole.None), await RowAsync());

        seed.Db.Context.ChangeTracker.Clear();
        await new PurchaseInvoicesDeleteService(seed.Db).ExecuteAsync(saved.Key, "tester");
        Assert.Equal((null, PurchaseFutureDeliveryRole.Remittance), await RowAsync());

        async Task<(int?, PurchaseFutureDeliveryRole)> RowAsync()
        {
            await using var fresh = seed.Coverage.FreshContext();
            var row = await fresh.ReceivedDfes.AsNoTracking().SingleAsync();
            return (row.PurchaseInvoiceDocEntry, row.FutureDeliveryRole);
        }
    }
}
