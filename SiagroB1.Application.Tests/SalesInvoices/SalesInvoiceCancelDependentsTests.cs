using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226 §8 (RG9): a NF com devolução viva não se cancela, e a recusa lista número e situação de cada devolução. Vale
/// para todos (cobertura ligada ou não): é o texto da recusa de antes, "Documento de saída possui retorno.", mais claro,
/// na mesma condição — devolução cancelada não trava.
/// </summary>
public class SalesInvoiceCancelDependentsTests
{
    private const string Expected =
        "A NF 198300 tem documentos dependentes. Cancele antes: devolução 000123 (Confirmada), devolução 000124 (Pendente).";

    private static async Task<(FiscalCoverageSeed Seed, Guid SaleKey)> SaleWithReturnsAsync(bool coverageEnabled,
        InvoiceStatus secondReturnStatus = InvoiceStatus.Pending, string? taxDocumentNumber = "198300")
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var sale = await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.TaxDocumentNumber = taxDocumentNumber);
        // Fora de ordem de propósito: a lista sai pelo número.
        await seed.ReturnAsync(sale, 50m, (i, _) => { i.InvoiceNumber = "000124"; i.InvoiceStatus = secondReturnStatus; });
        await seed.ReturnAsync(sale, 100m, (i, _) => i.InvoiceNumber = "000123");
        return (seed, sale.Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Live_return_blocks_and_is_listed(bool coverageEnabled)
    {
        var (seed, saleKey) = await SaleWithReturnsAsync(coverageEnabled);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => seed.CancelAsync(saleKey, "tester"));
        Assert.Equal(Expected, ex.Message);

        // O ensaio (antes da SEFAZ / do TaxPlus) recusa com o mesmo texto.
        var dryRun = await Assert.ThrowsAsync<DefaultException>(() =>
            SalesInvoicesCancelServiceTests.Service(seed.NewDb()).EnsureCanCancelAsync(saleKey));
        Assert.Equal(Expected, dryRun.Message);

        var saved = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == saleKey);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Without_the_nf_number_the_document_number_names_it()
    {
        var (seed, saleKey) = await SaleWithReturnsAsync(coverageEnabled: true, taxDocumentNumber: null);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => seed.CancelAsync(saleKey, "tester"));

        Assert.StartsWith("A NF 000000001 tem documentos dependentes.", ex.Message);
    }

    [Fact]
    public async Task Cancelled_return_does_not_block()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.TaxDocumentNumber = "198300");
        await seed.ReturnAsync(sale, 100m, (i, _) => { i.InvoiceNumber = "000123"; i.InvoiceStatus = InvoiceStatus.Cancelled; });

        await seed.CancelAsync(sale.Key, "tester");

        var saved = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == sale.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
    }

    [Fact]
    public async Task Only_the_live_returns_are_listed()
    {
        var (seed, saleKey) = await SaleWithReturnsAsync(coverageEnabled: true, secondReturnStatus: InvoiceStatus.Cancelled);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => seed.CancelAsync(saleKey, "tester"));

        Assert.Equal("A NF 198300 tem documentos dependentes. Cancele antes: devolução 000123 (Confirmada).", ex.Message);
    }

    // ---------------------------------------------------------------- GAC-1226 parte A, Tarefa 10 (RG9, RG10)

    private static async Task<SalesInvoice> AdjustmentAsync(FiscalCoverageSeed seed, SalesInvoiceType type, SalesInvoice origin,
        string number, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var fiscalReturn = type == SalesInvoiceType.FiscalReturn;
        var doc = seed.NewInvoice(type, fiscalReturn ? 1_000m : 0m);
        doc.InvoiceNumber = number;
        doc.InvoiceStatus = status;
        doc.SalesInvoiceOriginKey = origin.Key;
        doc.IsNfeReturn = fiscalReturn;
        var line = FiscalCoverageSeed.NewLine(fiscalReturn ? 1_000m : 1m, fiscalReturn ? 2m : 500m, seed.Contract45);
        line.SalesContractKey = null;
        line.ValueOnly = !fiscalReturn;
        if (fiscalReturn)
            line.SalesInvoiceItemOriginKey = origin.Items.Single().Key;
        doc.AddItem(line);
        seed.Db.Context.SalesInvoices.Add(doc);
        await seed.Db.SaveChangesAsync();
        return doc;
    }

    private static async Task<SalesInvoice> SaleAsync(FiscalCoverageSeed seed) =>
        await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.TaxDocumentNumber = "198300");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Live_complement_and_fiscal_return_block_and_are_listed(bool coverageEnabled)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var sale = await SaleAsync(seed);
        await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, sale, "000000007", InvoiceStatus.Pending);
        await AdjustmentAsync(seed, SalesInvoiceType.Complement, sale, "000000005");

        var ex = await Assert.ThrowsAsync<DefaultException>(() => seed.CancelAsync(sale.Key, "tester"));
        Assert.Equal("A NF 198300 tem documentos dependentes. Cancele antes: complemento 000000005 (Confirmada), " +
                     "devolução fiscal 000000007 (Pendente).", ex.Message);

        // O ensaio do cancelamento pelo SAP (sem a trava da nota emitida pelo Siagro) recusa com o mesmo texto.
        var dryRun = await Assert.ThrowsAsync<DefaultException>(() =>
            SalesInvoicesCancelServiceTests.Service(seed.NewDb()).EnsureCanCancelAsync(sale.Key, sapIssuedCancellation: true));
        Assert.Equal(ex.Message, dryRun.Message);

        // O acompanhamento do cancelamento da nota no SAP passa pela mesma regra (vira pendência com o texto).
        var follow = await Assert.ThrowsAsync<DefaultException>(async () =>
        {
            var db = seed.NewDb();
            var invoice = await db.Context.SalesInvoices.SingleAsync(i => i.Key == sale.Key);
            invoice.NfeStatus = NfeStatus.Cancelled;
            await SalesInvoicesCancelServiceTests.Service(db).CancelAfterSapNoteCancelledAsync(sale.Key, "sync");
        });
        Assert.Equal(ex.Message, follow.Message);
    }

    [Fact]
    public async Task Cancelled_adjustments_do_not_block_the_invoice()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await SaleAsync(seed);
        await AdjustmentAsync(seed, SalesInvoiceType.Complement, sale, "000000005", InvoiceStatus.Cancelled);
        await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, sale, "000000007", InvoiceStatus.Cancelled);

        await seed.CancelAsync(sale.Key, "tester");

        var saved = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == sale.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task The_adjustment_itself_can_be_cancelled_even_with_a_cancelled_sibling(SalesInvoiceType type)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await SaleAsync(seed);
        await AdjustmentAsync(seed, type, sale, "000000005", InvoiceStatus.Cancelled);
        var live = await AdjustmentAsync(seed, type, sale, "000000006");

        await seed.CancelAsync(live.Key, "tester");

        var saved = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == live.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
    }

    /// <summary>
    /// Ajustes que citam OUTRA NF, rateados nas entregas desta: sem dependente vivo, o cancelamento passa e estorna os
    /// rateios — o aviso os lista.
    /// </summary>
    [Fact]
    public async Task Warning_lists_the_adjustment_links_that_will_be_reversed()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await SaleAsync(seed);
        var cited = await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (i, _) => i.TaxDocumentNumber = "198301");

        var warning = await WarningWithLinksAsync(seed, sale, cited);

        Assert.Empty(warning.Dependents);
        Assert.Equal(
            [("complemento 000000005", 0m, 500m), ("devolução fiscal 000000007", -1_000m, -2_000m)],
            warning.ReversedAdjustmentLinks.Select(l => (l.Document, l.Quantity, l.Amount)).ToArray());
    }

    /// <summary>
    /// E2E F4: a NF citada por ajuste vivo E com rateios de ajuste nas entregas dela. O cancelamento será recusado pelos
    /// dependentes, então nenhum rateio será estornado: o aviso não os anuncia (lista vazia) e mantém os dependentes.
    /// </summary>
    [Fact]
    public async Task Warning_announces_no_reversal_when_live_dependents_refuse_the_cancellation()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var sale = await SaleAsync(seed);

        var warning = await WarningWithLinksAsync(seed, sale, sale);

        Assert.Equal(["complemento 000000005 (Confirmada)", "complemento 000000008 (Confirmada)",
            "devolução fiscal 000000007 (Confirmada)"], warning.Dependents);
        Assert.Empty(warning.ReversedAdjustmentLinks);
    }

    /// <summary>Complemento e devolução fiscal que citam <paramref name="cited"/>, rateados nas entregas de <paramref name="sale"/>.</summary>
    private static async Task<Domain.Dtos.NfeCancellationWarningDto> WarningWithLinksAsync(FiscalCoverageSeed seed,
        SalesInvoice sale, SalesInvoice cited)
    {
        var complement = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, "000000005");
        var fiscalReturn = await AdjustmentAsync(seed, SalesInvoiceType.FiscalReturn, cited, "000000007");
        var reversed = await AdjustmentAsync(seed, SalesInvoiceType.Complement, cited, "000000008");
        var saleItem = sale.Items.Single().Key!.Value;
        FiscalCoverageLink Link(SalesInvoice doc, FiscalCoverageKind kind, decimal kg, decimal amount, FiscalCoverageStatus status) => new()
        {
            Key = Guid.NewGuid(), SalesInvoiceItemKey = doc.Items.Single().Key, SalesContractKey = seed.Contract45.Key,
            DeliveryItemKey = saleItem, ShipmentLoadKey = seed.Load.Key, Quantity = kg, Amount = amount, Kind = kind,
            Origin = FiscalCoverageOrigin.Manual, Status = status, CreatedAt = DateTime.Now, CreatedBy = "tester",
        };
        seed.Db.Context.FiscalCoverageLinks.AddRange(
            Link(complement, FiscalCoverageKind.Complement, 0m, 500m, FiscalCoverageStatus.Active),
            Link(fiscalReturn, FiscalCoverageKind.FiscalReturn, -1_000m, -2_000m, FiscalCoverageStatus.Active),
            Link(reversed, FiscalCoverageKind.Complement, 0m, 100m, FiscalCoverageStatus.Reversed));
        await seed.Db.SaveChangesAsync();

        return await new NfeCancellationWarningService(seed.NewDb().Context, TestConfiguration.Erp("SAPB1"),
            new ManualTimeProvider(DateTimeOffset.Now)).GetAsync(sale.Key);
    }
}
