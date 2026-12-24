using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §8 (RG10): o aviso antes de confirmar o cancelamento — há quanto tempo a NF foi autorizada, se passou do prazo
/// (o da filial; sem ele, o da empresa), se a carga já saiu ou foi descarregada, o texto configurado e os dependentes.
/// Avisa, nunca bloqueia. Só com a cobertura ligada em SAPB1; fora disso, aviso vazio.
/// </summary>
public class NfeCancellationWarningServiceTests
{
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero));

    private DateTime Now => _clock.GetLocalNow().DateTime;

    private NfeCancellationWarningService Service(FiscalCoverageSeed seed, string erp = "SAPB1") =>
        new(seed.NewDb().Context, TestConfiguration.Erp(erp), _clock);

    private async Task<SalesInvoice> AuthorizedAsync(FiscalCoverageSeed seed, double hoursAgo) =>
        await seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized, (i, _) =>
        {
            i.TaxDocumentNumber = "198300";
            i.NfeAuthorizedAt = Now.AddHours(-hoursAgo);
        });

    private static async Task ChangeAsync(FiscalCoverageSeed seed, Action<Microsoft.EntityFrameworkCore.DbContext> change)
    {
        var db = seed.NewDb();
        change(db.Context);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Warning_uses_the_branch_deadline_then_the_company()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await AuthorizedAsync(seed, hoursAgo: 3);
        await ChangeAsync(seed, c =>
        {
            c.Set<Branch>().Add(new Branch { Code = "01", BranchName = "MATRIZ", NfeCancellationDeadlineHours = 2 });
            c.Set<SapIntegrationSettings>().Single().NfeCancellationDeadlineHours = 24;
        });

        var byBranch = await Service(seed).GetAsync(invoice.Key);
        Assert.Equal(2, byBranch.DeadlineHours);
        Assert.True(byBranch.PastDeadline);

        await ChangeAsync(seed, c => c.Set<Branch>().Single().NfeCancellationDeadlineHours = null);

        var byCompany = await Service(seed).GetAsync(invoice.Key);
        Assert.Equal(24, byCompany.DeadlineHours);
        Assert.False(byCompany.PastDeadline);
        Assert.Equal(3, byCompany.HoursSinceAuthorization);
    }

    [Fact]
    public async Task Warning_past_deadline_and_load_shipped()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await AuthorizedAsync(seed, hoursAgo: 30);

        var warning = await Service(seed).GetAsync(invoice.Key);

        Assert.Equal(Now.AddHours(-30), warning.AuthorizedAt);
        Assert.Equal(30, warning.HoursSinceAuthorization);
        Assert.Equal(SapIntegrationSettings.DefaultNfeCancellationDeadlineHours, warning.DeadlineHours);
        Assert.True(warning.PastDeadline);
        // A carga do cenário tem romaneio (Aberta, 100.000 kg): a mercadoria já saiu.
        Assert.True(warning.LoadShipped);
        Assert.False(warning.LoadDischarged);
        Assert.Equal(SapIntegrationSettings.DefaultCancellationWarningText, warning.Text);
        Assert.Empty(warning.Dependents);
    }

    [Fact]
    public async Task Configured_text_discharged_load_and_dependents()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await AuthorizedAsync(seed, hoursAgo: 1);
        await seed.ReturnAsync(invoice, 100m, (i, _) => i.InvoiceNumber = "000123");
        await ChangeAsync(seed, c =>
        {
            c.Set<SapIntegrationSettings>().Single().NfeCancellationWarningText = "Fale com a contabilidade.";
            c.Set<ShipmentLoad>().Single().Status = ShipmentLoadStatus.Discharged;
        });

        var warning = await Service(seed).GetAsync(invoice.Key);

        Assert.Equal("Fale com a contabilidade.", warning.Text);
        Assert.True(warning.LoadShipped);
        Assert.True(warning.LoadDischarged);
        Assert.Equal(["devolução 000123 (Confirmada)"], warning.Dependents);
    }

    [Fact]
    public async Task Planned_load_has_not_shipped_and_unauthorized_note_has_no_time()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await seed.InvoiceAsync(1_000m, seed.Contract45);
        await ChangeAsync(seed, c => c.Set<ShipmentLoad>().Single().Status = ShipmentLoadStatus.AdvanceInvoiced);

        var warning = await Service(seed).GetAsync(invoice.Key);

        Assert.Null(warning.AuthorizedAt);
        Assert.Null(warning.HoursSinceAuthorization);
        Assert.False(warning.PastDeadline);
        Assert.False(warning.LoadShipped);
        Assert.False(warning.LoadDischarged);
        Assert.Equal(SapIntegrationSettings.DefaultCancellationWarningText, warning.Text);
    }

    [Theory]
    [InlineData(false, "SAPB1")]
    [InlineData(true, "STANDALONE")]
    public async Task Without_the_coverage_the_warning_is_empty(bool coverageEnabled, string erp)
    {
        var seed = await FiscalCoverageSeed.CreateAsync(coverageEnabled);
        var invoice = await AuthorizedAsync(seed, hoursAgo: 30);
        await seed.ReturnAsync(invoice, 100m);

        var warning = await Service(seed, erp).GetAsync(invoice.Key);

        Assert.Null(warning.AuthorizedAt);
        Assert.Null(warning.HoursSinceAuthorization);
        Assert.Equal(0, warning.DeadlineHours);
        Assert.False(warning.PastDeadline);
        Assert.False(warning.LoadShipped);
        Assert.Equal(string.Empty, warning.Text);
        Assert.Empty(warning.Dependents);
    }

    [Fact]
    public async Task Unknown_document_is_not_found()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).GetAsync(Guid.NewGuid()));
    }

    /// <summary>
    /// GAC-1226 parte B, tarefa 10: o ajuste contábil vigente da entrega desta NF entra na lista do que será estornado — e o
    /// cancelamento de fato o estorna. O ajuste estornado antes não aparece.
    /// </summary>
    [Fact]
    public async Task Warning_lists_the_accounting_adjustments_of_the_delivery()
    {
        var (seed, delivery) = await FiscalAccountingAdjustmentsCreateServiceTests.ScenarioAsync();
        var service = FiscalAccountingAdjustmentsCreateServiceTests.Service(seed);
        await service.ExecuteAsync(FiscalAccountingAdjustmentsCreateServiceTests.Request(seed, delivery, -300m, -270m), "maria");
        var undone = await FiscalAccountingAdjustmentsCreateServiceTests.Service(seed).ExecuteAsync(
            FiscalAccountingAdjustmentsCreateServiceTests.Request(seed, delivery, -200m, -180m, reference: "LC 9999"), "maria");
        await new FiscalCoverageReverseLinkService(seed.NewDb().Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService { NonReentrant = true }).ExecuteAsync(undone, "Lançamento errado", "maria");

        var warning = await Service(seed).GetAsync(delivery.Key);

        Assert.Empty(warning.Dependents);
        Assert.Equal([("ajuste contábil LC 4512", -300m, -270m)],
            warning.ReversedAdjustmentLinks.Select(l => (l.Document, l.Quantity, l.Amount)).ToArray());

        // O aviso confere com o cancelamento: a NF-e cancelada e o documento cancelado estornam o ajuste.
        await ChangeAsync(seed, c => c.Set<SalesInvoice>().Single(i => i.Key == delivery.Key).NfeStatus = NfeStatus.Cancelled);
        await SiagroB1.Application.Tests.SalesInvoices.SalesInvoicesCancelServiceTests.Service(seed.NewDb())
            .CancelAfterNfeAsync(delivery.Key, "tester");
        Assert.All((await seed.LinksAsync()).Where(l => l.Kind == FiscalCoverageKind.AccountingAdjustment),
            l => Assert.Equal(FiscalCoverageStatus.Reversed, l.Status));
    }

    [Fact]
    public async Task Warning_never_blocks()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var invoice = await AuthorizedAsync(seed, hoursAgo: 30);
        Assert.True((await Service(seed).GetAsync(invoice.Key)).PastDeadline);
        await ChangeAsync(seed, c => c.Set<SalesInvoice>().Single().NfeStatus = NfeStatus.Cancelled);

        await SiagroB1.Application.Tests.SalesInvoices.SalesInvoicesCancelServiceTests.Service(seed.NewDb())
            .CancelAfterNfeAsync(invoice.Key, "tester");

        var saved = await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == invoice.Key);
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
    }
}
