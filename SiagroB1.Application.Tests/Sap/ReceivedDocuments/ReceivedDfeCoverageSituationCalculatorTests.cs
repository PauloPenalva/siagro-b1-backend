using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using static SiagroB1.Domain.Enums.ReceivedDfeCoverageSituation;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>GAC-1226 A2: quanto da NF-e recebida já está coberto por vínculo de compra vivo.</summary>
public class ReceivedDfeCoverageSituationCalculatorTests
{
    private const int RowId = 77;

    /// <summary>Liga a NF à linha da caixa: o RowId é Identity no banco e o InMemory não o gera.</summary>
    private static async Task<ReceivedDfe> LinkDfeAsync(PurchaseCoverageSeed seed, PurchaseInvoice invoice, int rowId = RowId,
        ReceivedDfeSource source = ReceivedDfeSource.SapAddon)
    {
        invoice.RowId = rowId;
        var dfe = new ReceivedDfe
        {
            BranchCode = "01", AccessKey = rowId.ToString().PadLeft(44, '1'), Source = source, PurchaseInvoiceDocEntry = rowId,
        };
        seed.Db.Context.ReceivedDfes.Add(dfe);
        await seed.Db.SaveChangesAsync();
        return dfe;
    }

    private static async Task<ReceivedDfeCoverageSituation> SituationAsync(PurchaseCoverageSeed seed, int rowId = RowId)
    {
        await using (var context = seed.FreshContext())
        {
            await ReceivedDfeCoverageSituationCalculator.RefreshAsync(context, [rowId], CancellationToken.None);
            await context.SaveChangesAsync();
        }

        await using var fresh = seed.FreshContext();
        return (await fresh.ReceivedDfes.AsNoTracking().SingleAsync(x => x.PurchaseInvoiceDocEntry == rowId)).CoverageSituation;
    }

    [Fact]
    public async Task None_without_live_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();
        var dfe = await LinkDfeAsync(seed, invoice);
        dfe.CoverageSituation = Complete;
        await seed.Db.SaveChangesAsync();

        Assert.Equal(None, await SituationAsync(seed));
    }

    [Fact]
    public async Task Partial_when_some_kg_uncovered()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 29_999.998m, 59_999.99m);

        Assert.Equal(Partial, await SituationAsync(seed));
    }

    [Fact]
    public async Task Partial_when_one_of_the_lines_has_no_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        seed.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoice.Key, ItemCode = PurchaseCoverageSeed.Product,
            ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 2m,
        });
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);

        Assert.Equal(Partial, await SituationAsync(seed));
    }

    [Fact]
    public async Task Complete_within_tolerance()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m);
        await seed.AddLinkAsync(line, seed.Contract2, 9_999.999m, 20_000m);

        Assert.Equal(Complete, await SituationAsync(seed));
    }

    [Fact]
    public async Task Line_kg_uses_the_commercial_factor_of_the_product()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        seed.Db.Context.ItemComplements.Add(new ItemComplement
            { ItemCode = PurchaseCoverageSeed.Product, CommercialUnitOfMeasureCode = "SC", CommercialFactor = 60m });
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(500m, "SC");
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 500m, 1_000m);

        Assert.Equal(Partial, await SituationAsync(seed));

        await seed.AddLinkAsync(line, seed.Contract1, 29_500m, 59_000m);
        Assert.Equal(Complete, await SituationAsync(seed));
    }

    [Fact]
    public async Task Line_without_a_kg_factor_never_completes_the_document()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(500m, "SC");
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 1_000m);

        Assert.Equal(Partial, await SituationAsync(seed));
    }

    [Fact]
    public async Task Producer_counts_counter_note_links_not_plans()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await LinkDfeAsync(seed, producer);
        await seed.AddPlanAsync(producerLine, seed.Contract1, 30_000m, 60_000m);

        Assert.Equal(None, await SituationAsync(seed));

        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m);

        Assert.Equal(Complete, await SituationAsync(seed));
    }

    [Fact]
    public async Task Reversed_links_do_not_count()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m, status: FiscalCoverageStatus.Reversed);

        Assert.Equal(None, await SituationAsync(seed));
    }

    [Fact]
    public async Task Each_document_is_computed_on_its_own_and_nothing_is_saved()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (first, firstLine) = await seed.AddThirdPartyInvoiceAsync();
        var (second, _) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, first, 1);
        await LinkDfeAsync(seed, second, 2);
        await seed.AddLinkAsync(firstLine, seed.Contract1, 30_000m, 60_000m);

        await using var context = seed.FreshContext();
        await ReceivedDfeCoverageSituationCalculator.RefreshAsync(context, [1, 2], CancellationToken.None);

        Assert.Equal(Complete, context.ReceivedDfes.Local.Single(x => x.PurchaseInvoiceDocEntry == 1).CoverageSituation);
        Assert.DoesNotContain(context.ReceivedDfes.Local, x => x.PurchaseInvoiceDocEntry == 2);
        await using var fresh = seed.FreshContext();
        Assert.All(await fresh.ReceivedDfes.AsNoTracking().ToListAsync(), x => Assert.Equal(None, x.CoverageSituation));
    }

    [Fact]
    public async Task Coverage_refresh_writes_only_changed_rows()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (changed, line) = await seed.AddThirdPartyInvoiceAsync();
        var (same, _) = await seed.AddThirdPartyInvoiceAsync();
        (await LinkDfeAsync(seed, changed, 1)).Xml = "<xml/>";
        await LinkDfeAsync(seed, same, 2);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);

        await using var context = seed.FreshContext();
        await ReceivedDfeCoverageSituationCalculator.RefreshAsync(context, [1, 2], CancellationToken.None);

        // A linha que não muda nem chega ao contexto; na outra só a situação é gravada.
        var entry = Assert.Single(context.ChangeTracker.Entries<ReceivedDfe>());
        Assert.Equal(1, entry.Entity.PurchaseInvoiceDocEntry);
        Assert.Equal([nameof(ReceivedDfe.CoverageSituation)], entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name));
        await context.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        var saved = await fresh.ReceivedDfes.AsNoTracking().SingleAsync(x => x.PurchaseInvoiceDocEntry == 1);
        Assert.Equal((Complete, "<xml/>"), (saved.CoverageSituation, saved.Xml));
    }

    [Fact]
    public async Task Never_touches_sefaz_rows()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, invoice, source: ReceivedDfeSource.Sefaz);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);

        Assert.Equal(None, await SituationAsync(seed));
    }

    /// <summary>
    /// GAC-1226 parte B, spec §8: na NF mãe valem as remessas, e não os vínculos dela. Só fica completa com kg e R$ fechados;
    /// a sobra (pendente de complemento) e a falta, com o contrato aberto ou encerrado, são parciais.
    /// </summary>
    [Theory]
    [InlineData(0, false, None)]
    [InlineData(0, true, None)]
    [InlineData(60_000, false, Partial)]
    [InlineData(60_000, true, Partial)]
    [InlineData(105_000, false, Partial)]
    [InlineData(100_000, false, Complete)]
    [InlineData(100_000, true, Complete)]
    public async Task Mother_row_follows_its_remittances(decimal remitted, bool contractClosed, ReceivedDfeCoverageSituation expected)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        // Uma situação velha, diferente da esperada: a linha tem de ser recalculada.
        (await LinkDfeAsync(seed, mother)).CoverageSituation = expected == Partial ? Complete : Partial;
        if (remitted > 0m)
            (await seed.AddRemittanceAsync(mother, remitted)).Line.PurchaseInvoiceItemOriginKey = motherLine.Key;
        if (contractClosed)
            seed.Contract1.Status = ContractStatus.Finished;
        await seed.Db.SaveChangesAsync();

        Assert.Equal(expected, await SituationAsync(seed));
    }

    /// <summary>Recalcular a remessa recalcula a mãe dela, mesmo sem a remessa estar na caixa; a mãe de outra não é tocada.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refreshing_a_remittance_refreshes_its_mother(bool remittanceInTheInbox)
    {
        const int motherRow = 501;
        const int otherMotherRow = 502;
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        var (other, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        await LinkDfeAsync(seed, mother, motherRow);
        (await LinkDfeAsync(seed, other, otherMotherRow)).CoverageSituation = Complete;
        var (remittance, line) = await seed.AddRemittanceAsync(mother, 100_000m);
        line.PurchaseInvoiceItemOriginKey = motherLine.Key;
        if (remittanceInTheInbox)
            await LinkDfeAsync(seed, remittance);
        else
            remittance.RowId = RowId;
        await seed.Db.SaveChangesAsync();

        await using (var context = seed.FreshContext())
        {
            await ReceivedDfeCoverageSituationCalculator.RefreshAsync(context, [RowId], CancellationToken.None);
            await context.SaveChangesAsync();
        }

        await using var fresh = seed.FreshContext();
        var rows = await fresh.ReceivedDfes.AsNoTracking().ToDictionaryAsync(x => x.PurchaseInvoiceDocEntry!.Value, x => x.CoverageSituation);
        Assert.Equal((Complete, Complete), (rows[motherRow], rows[otherMotherRow]));
        if (remittanceInTheInbox)
            Assert.Equal(None, rows[RowId]); // a régua da remessa é a dos vínculos dela
    }

    private sealed class FailingUnitOfWork(AppDbContext context) : IUnitOfWork
    {
        public AppDbContext Context => context;
        public Task BeginTransactionAsync() => Task.CompletedTask;
        public Task CommitAsync() => Task.CompletedTask;
        public Task RollbackAsync() => Task.CompletedTask;
        public Task SaveChangesAsync() => throw new InvalidOperationException("queda ao gravar");
    }

    /// <summary>
    /// A falha engolida não deixa a situação pendente no contexto, onde o próximo SaveChanges de quem chamou a gravaria. Só ela
    /// volta atrás: outra alteração, até na mesma linha, continua pendente.
    /// </summary>
    [Fact]
    public async Task Swallowed_save_failure_leaves_no_situation_pending_in_the_context()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await LinkDfeAsync(seed, invoice);
        await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);
        await using var context = seed.FreshContext();
        (await context.ReceivedDfes.SingleAsync()).IssuerName = "NOVO";
        (await context.PurchaseContracts.SingleAsync(c => c.Key == seed.Contract1.Key)).Comments = "pendente";

        await ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(new FailingUnitOfWork(context), invoice, null);
        await context.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        var row = await fresh.ReceivedDfes.AsNoTracking().SingleAsync();
        Assert.Equal((None, "NOVO"), (row.CoverageSituation, row.IssuerName));
        Assert.Equal("pendente", (await fresh.PurchaseContracts.AsNoTracking().SingleAsync(c => c.Key == seed.Contract1.Key)).Comments);
    }

    /// <summary>GAC-1226 parte B: a linha da caixa segue o papel do documento, mesmo sem a situação mudar.</summary>
    [Theory]
    [InlineData(PurchaseFutureDeliveryRole.Remittance, false)]
    [InlineData(PurchaseFutureDeliveryRole.Remittance, true)]
    [InlineData(PurchaseFutureDeliveryRole.None, false)]
    public async Task Row_follows_the_role_of_the_document(PurchaseFutureDeliveryRole role, bool saveFails)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();
        invoice.FutureDeliveryRole = role;
        (await LinkDfeAsync(seed, invoice)).FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        await seed.Db.SaveChangesAsync();
        await using var context = seed.FreshContext();

        await ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(
            saveFails ? new FailingUnitOfWork(context) : new UnitOfWork(context), invoice, null);
        await context.SaveChangesAsync();

        await using var fresh = seed.FreshContext();
        Assert.Equal((saveFails ? PurchaseFutureDeliveryRole.Mother : role, None),
            await fresh.ReceivedDfes.Select(x => ValueTuple.Create(x.FutureDeliveryRole, x.CoverageSituation)).SingleAsync());
    }

    [Fact]
    public async Task Remittance_follows_its_own_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        var (remittance, line) = await seed.AddRemittanceAsync(mother, 60_000m);
        await LinkDfeAsync(seed, remittance);

        Assert.Equal(None, await SituationAsync(seed));

        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m);
        Assert.Equal(Partial, await SituationAsync(seed));

        await seed.AddLinkAsync(line, seed.Contract1, 40_000m, 80_000m);
        Assert.Equal(Complete, await SituationAsync(seed));
    }

    /// <summary>Só <c>Kind = Invoice</c> cobre: na própria nota e na contra-nota.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Future_delivery_links_do_not_cover_other_documents(bool throughCounterNote)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddProducerInvoiceAsync();
        await LinkDfeAsync(seed, invoice);
        var linked = throughCounterNote ? (await seed.AddCounterNoteAsync(invoice, line)).Line : line;
        await seed.AddLinkAsync(linked, seed.Contract1, 30_000m, 60_000m, kind: FiscalCoverageKind.FutureDeliveryInvoice);

        Assert.Equal(None, await SituationAsync(seed));
    }
}
