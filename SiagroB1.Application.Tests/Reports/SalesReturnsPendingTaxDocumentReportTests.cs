using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Reports.Controllers;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Services;
using static SiagroB1.Application.Tests.Support.InvoiceReportSeed;

namespace SiagroB1.Application.Tests.Reports;

public class SalesReturnsPendingTaxDocumentReportTests
{
    private static readonly DateTime Today = new(2026, 7, 31);

    private static SalesInvoice Return(
        string number,
        DateTime? date = null,
        bool tracked = true,
        InvoiceStatus? status = InvoiceStatus.Confirmed,
        string branchCode = "01",
        string cardCode = "C001",
        params SalesInvoiceItem[] items)
    {
        var invoice = Sale(number, date ?? new DateTime(2026, 7, 10), status, SalesInvoiceType.Return, branchCode, cardCode,
            items: items);
        invoice.IsNfeReturn = tracked;
        return invoice;
    }

    [Fact]
    public async Task PendingShowsAndIssuedDoesNotWithoutIncludeResolved()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("PEND"));
        var issued = Return("EMIT");
        issued.NfeStatus = NfeStatus.Authorized;
        issued.NfeAuthorizedAt = new DateTime(2026, 7, 12);
        db.Context.SalesInvoices.Add(issued);
        var informed = Return("INFO");
        informed.TaxDocumentIssuedByThirdParty = true;
        informed.TaxDocumentIssueDate = new DateTime(2026, 7, 11);
        db.Context.SalesInvoices.Add(informed);
        await Save(db);

        var rows = await Service(db).BuildRowsAsync(Request());

        Assert.Equal(new[] { "PEND" }, rows.Select(r => r.InvoiceNumber));
        Assert.Equal("Pendente", rows[0].State);
    }

    [Fact]
    public async Task ProcessingCountsAsOpenAndRejectedCarriesTheReason()
    {
        var db = TestDb.CreateUnitOfWork();
        var processing = Return("PROC", new DateTime(2026, 7, 10));
        processing.NfeStatus = NfeStatus.Processing;
        db.Context.SalesInvoices.Add(processing);
        var rejected = Return("REJ", new DateTime(2026, 7, 11));
        rejected.NfeStatus = NfeStatus.Rejected;
        rejected.NfeStatusReason = "Rejeição 539: duplicidade";
        db.Context.SalesInvoices.Add(rejected);
        var cancelled = Return("CANC-NFE", new DateTime(2026, 7, 12));
        cancelled.NfeStatus = NfeStatus.Cancelled;
        db.Context.SalesInvoices.Add(cancelled);
        await Save(db);

        var rows = (await Service(db).BuildRowsAsync(Request())).ToDictionary(r => r.InvoiceNumber);

        Assert.Equal("Em processamento", rows["PROC"].State);
        Assert.Equal("Rejeitada: Rejeição 539: duplicidade", rows["REJ"].State);
        Assert.Equal("Pendente", rows["CANC-NFE"].State);
    }

    [Fact]
    public async Task IncludeResolvedBringsIssuedAndInformedWithResolvedAtAndDaysOpen()
    {
        var db = TestDb.CreateUnitOfWork();
        var issued = Return("EMIT", new DateTime(2026, 7, 10));
        issued.NfeStatus = NfeStatus.Authorized;
        issued.NfeAuthorizedAt = new DateTime(2026, 7, 15, 14, 30, 0);
        db.Context.SalesInvoices.Add(issued);
        var informed = Return("INFO", new DateTime(2026, 7, 10));
        informed.TaxDocumentIssuedByThirdParty = true;
        informed.TaxDocumentIssueDate = new DateTime(2026, 7, 20);
        db.Context.SalesInvoices.Add(informed);
        var early = Return("EARLY", new DateTime(2026, 7, 10));
        early.TaxDocumentIssuedByThirdParty = true;
        early.TaxDocumentIssueDate = new DateTime(2026, 7, 5); // nota do cliente anterior à devolução
        db.Context.SalesInvoices.Add(early);
        await Save(db);
        var request = Request();
        request.IncludeResolved = true;

        var rows = (await Service(db).BuildRowsAsync(request)).ToDictionary(r => r.InvoiceNumber);

        Assert.Equal("Emitida", rows["EMIT"].State);
        Assert.Equal(new DateTime(2026, 7, 15, 14, 30, 0), rows["EMIT"].ResolvedAt);
        Assert.Equal(5, rows["EMIT"].DaysOpen);
        Assert.Equal("Informada", rows["INFO"].State);
        Assert.Equal(new DateTime(2026, 7, 20), rows["INFO"].ResolvedAt);
        Assert.Equal(10, rows["INFO"].DaysOpen);
        Assert.Equal(0, rows["EARLY"].DaysOpen);
    }

    [Fact]
    public async Task DaysOpenOfAPendingReturnUsesTheInjectedClock()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("PEND", new DateTime(2026, 7, 10)));
        await Save(db);

        var rows = await Service(db).BuildRowsAsync(Request());

        Assert.Equal(21, rows[0].DaysOpen);
        Assert.Null(rows[0].ResolvedAt);
    }

    [Fact]
    public async Task NeverShowsUntrackedOrCancelledReturns()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("PAPEL", tracked: false));
        db.Context.SalesInvoices.Add(Return("CANC", status: InvoiceStatus.Cancelled));
        db.Context.SalesInvoices.Add(Sale("NORMAL"));
        await Save(db);
        var request = Request();
        request.IncludeResolved = true;

        Assert.Empty(await Service(db).BuildRowsAsync(request));
    }

    [Fact]
    public async Task FiltersByPeriodBranchAndCustomer()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("OK", new DateTime(2026, 7, 10)));
        db.Context.SalesInvoices.Add(Return("FORA", new DateTime(2026, 6, 30)));
        db.Context.SalesInvoices.Add(Return("OUTRA-FILIAL", branchCode: "02"));
        db.Context.SalesInvoices.Add(Return("OUTRO-CLIENTE", cardCode: "C002"));
        await Save(db);

        var request = Request();
        request.BranchCode = "01";
        request.CardCode = "C001";

        var rows = await Service(db).BuildRowsAsync(request);

        Assert.Equal(new[] { "OK" }, rows.Select(r => r.InvoiceNumber));
    }

    [Fact]
    public async Task OrdersByBranchThenDaysOpenDescending()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("B-NOVA", new DateTime(2026, 7, 25), branchCode: "02"));
        db.Context.SalesInvoices.Add(Return("A-NOVA", new DateTime(2026, 7, 25), branchCode: "01"));
        db.Context.SalesInvoices.Add(Return("A-VELHA", new DateTime(2026, 7, 2), branchCode: "01"));
        await Save(db);

        var rows = await Service(db).BuildRowsAsync(Request());

        Assert.Equal(new[] { "A-VELHA", "A-NOVA", "B-NOVA" }, rows.Select(r => r.InvoiceNumber));
    }

    [Fact]
    public async Task FillsOriginLoadReasonItemSummaryAndTotals()
    {
        var db = TestDb.CreateUnitOfWork();
        var origin = Sale("100", new DateTime(2026, 6, 20));
        origin.TaxDocumentNumber = "5000";
        origin.TaxDocumentSeries = "1";
        db.Context.SalesInvoices.Add(origin);

        var load = new ShipmentLoad { Key = Guid.NewGuid(), Code = "CG000123", ItemCode = "10001", UnitOfMeasureCode = "TN", BranchCode = "01" };
        db.Context.ShipmentLoads.Add(load);
        var refusal = new ShipmentLoadRefusal { Key = Guid.NewGuid(), ShipmentLoadKey = load.Key, Reason = "Cliente recusou a carga" };
        db.Context.ShipmentLoadRefusals.Add(refusal);

        var viaRefusal = Return("REC", items:
        [
            SaleItem(quantity: 3m, unitPrice: 100m),
            SaleItem(itemCode: "10002", itemName: "MILHO", quantity: 2m, unitPrice: 50m),
        ]);
        viaRefusal.SalesInvoiceOriginKey = origin.Key;
        viaRefusal.ShipmentLoadRefusalKey = refusal.Key;
        viaRefusal.CreatedBy = "ana";
        db.Context.SalesInvoices.Add(viaRefusal);

        db.Context.SalesInvoices.Add(Return("DEV", items: SaleItem(quantity: 1m, unitPrice: 10m)));
        await Save(db);

        var rows = (await Service(db).BuildRowsAsync(Request())).ToDictionary(r => r.InvoiceNumber);

        var rec = rows["REC"];
        Assert.Equal("100", rec.OriginInvoiceNumber);
        Assert.Equal("5000", rec.OriginTaxDocumentNumber);
        Assert.Equal("1", rec.OriginTaxDocumentSeries);
        Assert.Equal("CG000123", rec.ShipmentLoadCode);
        Assert.Equal("Cliente recusou a carga", rec.Reason);
        Assert.Equal("2 itens", rec.ItemSummary);
        Assert.Equal(5m, rec.Quantity);
        Assert.Equal(400m, rec.TotalValue);
        Assert.Equal("ana", rec.CreatedBy);
        Assert.Equal("(C001) COOPERATIVA CENTRAL", rec.CardName);

        var dev = rows["DEV"];
        Assert.Equal("", dev.ShipmentLoadCode);
        Assert.Equal("", dev.OriginInvoiceNumber);
        Assert.Equal("SOJA EM GRÃOS (10001)", dev.ItemSummary);
    }

    [Fact]
    public async Task PassesTemplateAndSubtitleToTheRenderer()
    {
        var db = TestDb.CreateUnitOfWork();
        var recorder = new RecordingFastReportService();
        var request = Request();
        request.IncludeResolved = true;

        await new SalesReturnsPendingTaxDocumentReportService(db, recorder, TestConfiguration.Erp("STANDALONE"), new FixedClock(Today))
            .ExecuteAsync(request);

        Assert.Equal("SalesReturnsPendingTaxDocument.frx", recorder.LastReportName);
        Assert.Equal("Inclui devoluções já resolvidas", recorder.LastParameters!["pSubtitle"]);
    }

    [Fact]
    public async Task ControllerRefusesAnInvertedPeriod()
    {
        var request = Request();
        request.DateTo = new DateTime(2026, 6, 1);

        var result = await Controller(TestDb.CreateUnitOfWork()).Report(request);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task DeniedIsShownAsRejectedAndVoidedAsPending()
    {
        var db = TestDb.CreateUnitOfWork();
        var deniedWithReason = Return("DEN-MOTIVO");
        deniedWithReason.NfeStatus = NfeStatus.Denied;
        deniedWithReason.NfeStatusReason = "Irregularidade fiscal do destinatário";
        db.Context.SalesInvoices.Add(deniedWithReason);
        var denied = Return("DEN");
        denied.NfeStatus = NfeStatus.Denied;
        db.Context.SalesInvoices.Add(denied);
        var voided = Return("INUT");
        voided.NfeStatus = NfeStatus.Voided;
        db.Context.SalesInvoices.Add(voided);
        await Save(db);

        var rows = (await Service(db).BuildRowsAsync(Request())).ToDictionary(r => r.InvoiceNumber);

        Assert.Equal("Rejeitada: Irregularidade fiscal do destinatário", rows["DEN-MOTIVO"].State);
        Assert.Equal("Rejeitada", rows["DEN"].State);
        Assert.Equal("Pendente", rows["INUT"].State);
    }

    [Fact]
    public async Task InformedWithoutIssueDateHasNoResolvedAtAndZeroDaysOpen()
    {
        var db = TestDb.CreateUnitOfWork();
        var informed = Return("INFO", new DateTime(2026, 7, 10));
        informed.TaxDocumentIssuedByThirdParty = true;
        informed.TaxDocumentIssueDate = null;
        db.Context.SalesInvoices.Add(informed);
        await Save(db);
        var request = Request();
        request.IncludeResolved = true;

        var row = Assert.Single(await Service(db).BuildRowsAsync(request));

        Assert.Equal("Informada", row.State);
        Assert.Null(row.ResolvedAt);
        Assert.Equal(0, row.DaysOpen);
    }

    [Fact]
    public async Task RowsRouteSerializesCamelCaseWithWebDefaults()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("PEND"));
        await Save(db);

        var ok = Assert.IsType<OkObjectResult>(await Controller(db).Rows(Request()));
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        foreach (var property in new[] { "invoiceNumber", "daysOpen", "resolvedAt", "originTaxDocumentNumber" })
            Assert.Contains($"\"{property}\"", json);
    }

    [Fact]
    public async Task ControllerRowsRouteRefusesAnInvertedPeriodAndReturnsTheRows()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(Return("PEND"));
        await Save(db);

        var inverted = Request();
        inverted.DateTo = new DateTime(2026, 6, 1);
        Assert.IsType<BadRequestObjectResult>(await Controller(db).Rows(inverted));

        var ok = Assert.IsType<OkObjectResult>(await Controller(db).Rows(Request()));
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyCollection<SalesReturnsPendingTaxDocumentRowDto>>(ok.Value));
    }

    [Fact]
    public async Task ReportFilterSelectsTheSameDocumentsAsSalesReturnTaxDocument()
    {
        // A consulta do relatório repete o critério de SalesReturnTaxDocument (Reports não referencia Application);
        // este teste impede que os dois se separem em silêncio.
        var db = TestDb.CreateUnitOfWork();
        var all = new List<SalesInvoice>();
        foreach (var tracked in new[] { true, false })
        foreach (var status in new InvoiceStatus?[] { InvoiceStatus.Pending, InvoiceStatus.Confirmed, InvoiceStatus.Cancelled, InvoiceStatus.Returned })
        foreach (var third in new[] { false, true })
        foreach (var nfe in Enum.GetValues<NfeStatus>())
        {
            var invoice = Return($"{all.Count:D3}", tracked: tracked, status: status);
            invoice.TaxDocumentIssuedByThirdParty = third;
            invoice.NfeStatus = nfe;
            all.Add(invoice);
        }
        db.Context.SalesInvoices.AddRange(all);
        await Save(db);

        var expected = all
            .Where(i => SalesReturnTaxDocument.IsPending(i)
                        || (i.InvoiceStatus == InvoiceStatus.Confirmed
                            && SalesReturnTaxDocument.StateOf(i) == SalesReturnTaxDocumentState.Processing))
            .Select(i => i.InvoiceNumber)
            .Order()
            .ToList();

        var rows = await Service(db).BuildRowsAsync(Request());

        Assert.Equal(expected, rows.Select(r => r.InvoiceNumber).Order().ToList());
    }

    internal sealed class FixedClock(DateTime localDay) : TimeProvider
    {
        // 15:00Z = meio-dia em Brasília: o "hoje" da regra de negócio é localDay.
        public override DateTimeOffset GetUtcNow() => new(localDay.Date.AddHours(15), TimeSpan.Zero);
    }

    private static SalesReturnsPendingTaxDocumentReportService Service(IUnitOfWork db) =>
        new(db, new RecordingFastReportService(), TestConfiguration.Erp("STANDALONE"), new FixedClock(Today));

    private static SalesReturnsPendingTaxDocumentController Controller(IUnitOfWork db) =>
        new(Service(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static SalesReturnsPendingTaxDocumentRequest Request() => new() { DateFrom = Jul01, DateTo = Jul31 };

    private static async Task Save(IUnitOfWork db)
    {
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
    }
}
