using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 cobertura fiscal §5.3: os vínculos automáticos acompanham o documento de saída na mesma gravação de quem
/// muda o fato. As mutações são feitas em contexto novo (só chaves escalares, sem fixup de navegação) e conferidas
/// em outro contexto novo.
/// </summary>
public class FiscalCoverageSyncInterceptorTests
{
    private static async Task MutateAsync(FiscalCoverageSeed seed, Guid invoiceKey, Action<SalesInvoice> change)
    {
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey);
        change(invoice);
        await db.SaveChangesAsync();
    }

    /// <summary>Como o cancelamento e o estorno da confirmação: status e alocações apagadas na mesma gravação.</summary>
    private static async Task UndoAsync(FiscalCoverageSeed seed, Guid invoiceKey, Action<SalesInvoice> change)
    {
        var db = seed.NewDb();
        var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoiceKey);
        change(invoice);
        db.Context.SalesContractsAllocations.RemoveRange(await db.Context.SalesContractsAllocations
            .Where(a => a.SalesInvoiceItem!.SalesInvoiceKey == invoiceKey).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Confirmed_invoice_creates_a_pending_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        var link = Assert.Single(await seed.LinksAsync());
        var item = invoice.Items.Single();
        Assert.Equal(item.Key, link.SalesInvoiceItemKey);
        Assert.Equal(item.Key, link.DeliveryItemKey);
        Assert.Equal(seed.Contract45.Key, link.SalesContractKey);
        Assert.Equal(seed.Load.Key, link.ShipmentLoadKey);
        Assert.Equal(40_000m, link.Quantity);
        Assert.Equal(80_000.00m, link.Amount);
        Assert.Equal(FiscalCoverageKind.Invoice, link.Kind);
        Assert.Equal(FiscalCoverageOrigin.System, link.Origin);
        Assert.Equal(FiscalCoverageStatus.Pending, link.Status);
        Assert.Equal("Sistema", link.CreatedBy);
        Assert.Null(link.ReversedAt);
    }

    [Fact]
    public async Task Authorized_invoice_activates_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var before = Assert.Single(await seed.LinksAsync());

        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(before.Key, link.Key);
        Assert.Equal(FiscalCoverageStatus.Active, link.Status);
    }

    [Fact]
    public async Task Rejected_invoice_keeps_the_link_pending()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Rejected);

        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public async Task Authorized_link_never_goes_back_to_pending()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);

        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Processing);

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public async Task Cancelled_invoice_reverses_with_reason()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);

        await UndoAsync(seed, invoice.Key, i =>
        {
            i.InvoiceStatus = InvoiceStatus.Cancelled;
            i.CanceledAt = DateTime.Now;
            i.CanceledBy = "maria";
        });

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal(FiscalCoverageRules.CancelledReason, link.ReversalReason);
        Assert.Equal("NF cancelada", link.ReversalReason);
        Assert.Equal("maria", link.ReversedBy);
        Assert.NotNull(link.ReversedAt);
        Assert.False(link.ReversedManually);
        Assert.Equal(40_000m, link.Quantity);
    }

    [Fact]
    public async Task Reversed_confirmation_reverses_with_reason()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        await UndoAsync(seed, invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Pending);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal("Confirmação estornada", link.ReversalReason);
        Assert.Equal("Sistema", link.ReversedBy);
    }

    [Fact]
    public async Task Confirming_again_after_the_reversal_creates_a_new_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        await UndoAsync(seed, invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Pending);

        
        {
            var db = seed.NewDb();
            var doc = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
            doc.InvoiceStatus = InvoiceStatus.Confirmed;
            db.Context.SalesContractsAllocations.Add(new SalesContractAllocation
            {
                SalesContractKey = seed.Contract45.Key, SalesInvoiceItemKey = invoice.Items.Single().Key!.Value,
                Volume = 40_000m, Origin = SalesContractAllocationOrigin.Billing,
            });
            await db.SaveChangesAsync();
        }

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        Assert.Single(links, l => l.Status == FiscalCoverageStatus.Reversed);
        Assert.Single(links, l => l.Status == FiscalCoverageStatus.Pending && l.Quantity == 40_000m);
    }

    [Fact]
    public async Task Sap_note_cancelled_reverses_even_with_the_document_still_confirmed()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        await MutateAsync(seed, invoice.Key, i => i.FiscalKeyVerifiedAt = DateTime.Now);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);

        await MutateAsync(seed, invoice.Key, i => i.SapNoteCancelledAt = DateTime.Now);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, link.Status);
        Assert.Equal("NF cancelada", link.ReversalReason);
        var check = seed.NewDb();
        Assert.Equal(InvoiceStatus.Confirmed, (await check.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == invoice.Key)).InvoiceStatus);
    }

    [Fact]
    public async Task Refusal_creates_a_negative_return_link_pending_until_its_note_exists()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var saleItem = sale.Items.Single();

        var refusal = await seed.ReturnAsync(sale, 12_000m);

        var link = Assert.Single(await seed.LinksAsync(), l => l.Kind == FiscalCoverageKind.Return);
        Assert.Equal(refusal.Items.Single().Key, link.SalesInvoiceItemKey);
        Assert.Equal(saleItem.Key, link.DeliveryItemKey);
        Assert.Equal(seed.Contract45.Key, link.SalesContractKey);
        Assert.Equal(seed.Load.Key, link.ShipmentLoadKey);
        Assert.Equal(-12_000m, link.Quantity);
        Assert.Equal(-24_000.00m, link.Amount);
        Assert.Equal(FiscalCoverageStatus.Pending, link.Status);

        await MutateAsync(seed, refusal.Key, i =>
        {
            i.TaxDocumentIssuedByThirdParty = true;
            i.TaxDocumentNumber = "000123";
        });

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync(), l => l.Kind == FiscalCoverageKind.Return).Status);
        var original = Assert.Single(await seed.LinksAsync(), l => l.Kind == FiscalCoverageKind.Invoice);
        Assert.Equal(FiscalCoverageStatus.Active, original.Status);
        Assert.Equal(40_000m, original.Quantity);
    }

    [Fact]
    public async Task Cancelled_return_reverses_only_its_own_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var refusal = await seed.ReturnAsync(sale, 12_000m);

        await UndoAsync(seed, refusal.Key, i => i.InvoiceStatus = InvoiceStatus.Cancelled);

        var links = await seed.LinksAsync();
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(links, l => l.Kind == FiscalCoverageKind.Return).Status);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(links, l => l.Kind == FiscalCoverageKind.Invoice).Status);
    }

    [Fact]
    public async Task Document_without_tax_document_creates_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (i, _) =>
        {
            i.TaxDocumentKind = TaxDocumentKind.Other;
            i.WithoutTaxDocument = true;
        });

        Assert.Empty(await seed.LinksAsync());
    }

    [Fact]
    public async Task Invoice_before_the_start_date_creates_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45,
            configure: (i, _) => i.InvoiceDate = FiscalCoverageSeed.StartDate.AddDays(-1));
        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);

        Assert.Empty(await seed.LinksAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Coverage_off_or_standalone_creates_nothing(bool coverageEnabled, bool isStandalone)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled, isStandalone);

        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);

        Assert.Empty(await seed.LinksAsync());
    }

    [Fact]
    public async Task Saving_again_changes_nothing()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, NfeStatus.Authorized);
        var before = await seed.LinksAsync();

        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);
        await MutateAsync(seed, invoice.Key, i => i.TaxDocumentNumber = "000000099");
        invoice.Comments = "outra gravação no mesmo contexto";
        await seed.Db.SaveChangesAsync();
        // Gravação que toca a alocação do item (ex.: dono da diferença de entrega): sincroniza e não muda nada.
        
        {
            var db = seed.NewDb();
            var allocation = await db.Context.SalesContractsAllocations.SingleAsync(a => a.SalesInvoiceItemKey == invoice.Items.Single().Key);
            allocation.Volume = 40_000m;
            allocation.OwnsDeliveryDifference = false;
            db.Context.Entry(allocation).Property(a => a.Volume).IsModified = true;
            await db.SaveChangesAsync();
        }

        var after = await seed.LinksAsync();
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Select(l => (l.Key, l.Status)), after.Select(l => (l.Key, l.Status)));
    }

    [Fact]
    public async Task Manually_reversed_link_is_not_recreated_by_later_saves()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var itemKey = invoice.Items.Single().Key!.Value;

        // O que "Estornar vínculo" (tarefa 5) grava.
        
        {
            var db = seed.NewDb();
            var link = await db.Context.FiscalCoverageLinks.SingleAsync();
            link.Status = FiscalCoverageStatus.Reversed;
            link.ReversedManually = true;
            link.ReversedAt = DateTime.Now;
            link.ReversedBy = "joao";
            link.ReversalReason = "Contrato errado";
            await db.SaveChangesAsync();
        }

        // Conferência da entrega e, depois, NF-e autorizada.
        
        {
            var db = seed.NewDb();
            var item = await db.Context.SalesInvoicesItems.SingleAsync(i => i.Key == itemKey);
            item.DeliveredQuantity = 39_900m;
            item.QuantityLoss = 100m;
            item.DeliveryStatus = SalesInvoiceDeliveryStatus.Closed;
            await db.SaveChangesAsync();
        }
        await MutateAsync(seed, invoice.Key, i => i.NfeStatus = NfeStatus.Authorized);

        var only = Assert.Single(await seed.LinksAsync());
        Assert.Equal(FiscalCoverageStatus.Reversed, only.Status);
        Assert.True(only.ReversedManually);
        Assert.Equal("Contrato errado", only.ReversalReason);
    }

    [Fact]
    public async Task Manually_reversed_link_stays_out_after_the_confirmation_is_reversed_and_redone()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        
        {
            var db = seed.NewDb();
            var link = await db.Context.FiscalCoverageLinks.SingleAsync();
            link.Status = FiscalCoverageStatus.Reversed;
            link.ReversedManually = true;
            await db.SaveChangesAsync();
        }
        await UndoAsync(seed, invoice.Key, i => i.InvoiceStatus = InvoiceStatus.Pending);

        
        {
            var db = seed.NewDb();
            var doc = await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key);
            doc.InvoiceStatus = InvoiceStatus.Confirmed;
            db.Context.SalesContractsAllocations.Add(new SalesContractAllocation
            {
                SalesContractKey = seed.Contract45.Key, SalesInvoiceItemKey = invoice.Items.Single().Key!.Value,
                Volume = 40_000m, Origin = SalesContractAllocationOrigin.Billing,
            });
            await db.SaveChangesAsync();
        }

        Assert.True(Assert.Single(await seed.LinksAsync()).ReversedManually);
    }

    [Fact]
    public async Task Line_in_a_unit_without_kg_factor_refuses_the_confirmation()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        var error = await Assert.ThrowsAsync<DefaultException>(() => seed.InvoiceAsync(1_000m, seed.Contract45,
            configure: (_, item) => item.UnitOfMeasureCode = FiscalCoverageSeed.BagUnit));

        Assert.Equal("O produto 100001 não tem conversão de SC60 para kg. Cadastre o fator no complemento do produto.", error.Message);
        var check = seed.NewDb();
        Assert.Empty(check.Context.SalesInvoices.AsNoTracking());
    }

    [Fact]
    public async Task Line_without_kg_factor_is_accepted_when_the_document_generates_no_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled: false);

        await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (_, item) => item.UnitOfMeasureCode = FiscalCoverageSeed.BagUnit);

        Assert.Empty(await seed.LinksAsync());
    }

    [Fact]
    public async Task Line_in_bags_is_converted_to_kg()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await seed.AddBagFactorAsync();

        await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (_, item) =>
        {
            item.UnitOfMeasureCode = FiscalCoverageSeed.BagUnit;
            item.UnitPrice = 120m;
        });

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(60_000m, link.Quantity);
        Assert.Equal(120_000.00m, link.Amount);
    }

    [Fact]
    public async Task Link_is_split_by_the_net_allocation_per_contract()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45, configure: (i, _) => i.InvoiceStatus = InvoiceStatus.Pending);
        var itemKey = invoice.Items.Single().Key!.Value;
        Assert.Empty(await seed.LinksAsync());

        
        {
            var db = seed.NewDb();
            var group = Guid.NewGuid();
            db.Context.SalesContractsAllocations.AddRange(
                new SalesContractAllocation { SalesContractKey = seed.Contract45.Key, SalesInvoiceItemKey = itemKey, Volume = -10_000m, ReallocationGroupKey = group, Origin = SalesContractAllocationOrigin.Reallocation },
                new SalesContractAllocation { SalesContractKey = seed.Contract46.Key, SalesInvoiceItemKey = itemKey, Volume = 10_000m, ReallocationGroupKey = group, Origin = SalesContractAllocationOrigin.Reallocation });
            (await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key)).InvoiceStatus = InvoiceStatus.Confirmed;
            await db.SaveChangesAsync();
        }

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        var on45 = Assert.Single(links, l => l.SalesContractKey == seed.Contract45.Key);
        var on46 = Assert.Single(links, l => l.SalesContractKey == seed.Contract46.Key);
        Assert.Equal((30_000m, 60_000.00m), (on45.Quantity, on45.Amount));
        Assert.Equal((10_000m, 20_000.00m), (on46.Quantity, on46.Amount));
    }

    // ---- "Sem NF" depois de confirmado (SalesInvoicesSetDocumentNumberService) ----

    private static Task SetDocumentNumberAsync(FiscalCoverageSeed seed, Guid invoiceKey, string? number, bool withoutTaxDocument)
    {
        var db = seed.NewDb();
        return new Services.SalesInvoices.SalesInvoicesSetDocumentNumberService(db, new Services.SalesInvoices.SalesInvoicesChangeLogService(db.Context))
            .ExecuteAsync(invoiceKey, number, number is null ? null : "1", null, "maria", withoutTaxDocument);
    }

    [Fact]
    public async Task Switching_to_without_tax_document_reverses_and_switching_back_recreates()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);
        var original = Assert.Single(await seed.LinksAsync());

        await SetDocumentNumberAsync(seed, invoice.Key, null, withoutTaxDocument: true);

        var reversed = Assert.Single(await seed.LinksAsync());
        Assert.Equal(original.Key, reversed.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, "Documento sem NF", "maria"),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy));
        Assert.False(reversed.ReversedManually);

        await SetDocumentNumberAsync(seed, invoice.Key, "000555", withoutTaxDocument: false);

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        var fresh = Assert.Single(links, l => l.Status != FiscalCoverageStatus.Reversed);
        Assert.Equal((FiscalCoverageStatus.Pending, 40_000m, 80_000.00m), (fresh.Status, fresh.Quantity, fresh.Amount));
    }

    [Fact]
    public async Task Changing_the_tax_document_kind_to_other_reverses_the_live_links()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        await MutateAsync(seed, invoice.Key, i => i.TaxDocumentKind = TaxDocumentKind.Other);

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "Documento sem NF"), (link.Status, link.ReversalReason));
    }

    [Fact]
    public async Task Without_tax_document_before_the_start_date_keeps_todays_behavior()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45,
            configure: (i, _) => i.InvoiceDate = FiscalCoverageSeed.StartDate.AddDays(-1));

        await SetDocumentNumberAsync(seed, invoice.Key, null, withoutTaxDocument: true);
        await SetDocumentNumberAsync(seed, invoice.Key, "000555", withoutTaxDocument: false);

        Assert.Empty(await seed.LinksAsync());
    }

    /// <summary>
    /// Faturamento pela carga (ShipmentBillingCreateSalesInvoiceService): grava o documento Confirmado e, em outra
    /// gravação da mesma transação, a alocação. O vínculo nasce com a alocação.
    /// </summary>
    [Fact]
    public async Task Billing_in_two_saves_creates_the_link_with_the_allocation()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = seed.NewInvoice(SalesInvoiceType.Normal, 40_000m);
        invoice.ShipmentLoadKey = seed.Load.Key;
        seed.Db.Context.SalesInvoices.Add(invoice);
        await seed.Db.SaveChangesAsync();
        Assert.Empty(await seed.LinksAsync());

        var item = FiscalCoverageSeed.NewLine(40_000m, 2m, seed.Contract45);
        var itemKey = item.Key!.Value;
        
        {
            var db = seed.NewDb();
            item.SalesInvoiceKey = invoice.Key;
            db.Context.SalesInvoicesItems.Add(item);
            await db.SaveChangesAsync();
            Assert.Empty(await seed.LinksAsync());

            db.Context.SalesContractsAllocations.Add(
                FiscalCoverageSeed.NewAllocation(item, seed.Contract45, 40_000m, SalesContractAllocationOrigin.Billing));
            await db.SaveChangesAsync();
        }

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal(itemKey, link.SalesInvoiceItemKey);
        Assert.Equal(40_000m, link.Quantity);
    }
    [Fact]
    public async Task Synchronous_save_also_syncs()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        var db = seed.NewDb();
        (await db.Context.SalesInvoices.SingleAsync(i => i.Key == invoice.Key)).NfeStatus = NfeStatus.Authorized;
        db.Context.SaveChanges();

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }

    // ---- Caminhos reais: os serviços de hoje passam pelo interceptor sem saber dele. ----

    [Fact]
    public async Task Real_cancellation_reverses_the_link_and_keeps_it()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        await seed.CancelAsync(invoice.Key, "maria");

        var link = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada", "maria"), (link.Status, link.ReversalReason, link.ReversedBy));
        var check = seed.NewDb();
        Assert.Empty(check.Context.SalesContractsAllocations.AsNoTracking());
    }

    [Fact]
    public async Task Real_reversal_and_confirmation_reverse_and_recreate_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(40_000m, seed.Contract45);

        await seed.ReverseConfirmationAsync(invoice.Key, "joao");

        var reversed = Assert.Single(await seed.LinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "Confirmação estornada"), (reversed.Status, reversed.ReversalReason));

        await seed.ConfirmAsync(invoice.Key, "joao");

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        var fresh = Assert.Single(links, l => l.Status == FiscalCoverageStatus.Pending);
        Assert.Equal((40_000m, 80_000.00m, seed.Contract45.Key), (fresh.Quantity, fresh.Amount, fresh.SalesContractKey));
        // Quem confirmou (ApprovedBy carimbado na gravação); o estorno não carimba ninguém no documento.
        Assert.Equal("joao", fresh.CreatedBy);
        Assert.Equal("Sistema", reversed.ReversedBy);
    }
}
