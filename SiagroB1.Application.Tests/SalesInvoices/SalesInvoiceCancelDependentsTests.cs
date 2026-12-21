using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.FiscalCoverage;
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
}
