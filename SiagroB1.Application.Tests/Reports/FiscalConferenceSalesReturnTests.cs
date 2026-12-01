using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Services;
using static SiagroB1.Application.Tests.Support.InvoiceReportSeed;

namespace SiagroB1.Application.Tests.Reports;

/// <summary>
/// Devolução de venda marcada para nota na Conferência Fiscal (GAC-1226, spec 2026-11-30 §6.6) — e, por ela, no SPED
/// Fiscal e na EFD Contribuições: sem nota fica fora; com a NF-e própria entra pela data da NF-e; com a nota do cliente
/// informada entra como emissão de terceiros, com a chave, o número, a série e a data informados.
/// </summary>
public class FiscalConferenceSalesReturnTests
{
    private const string InformedKey = "35261111735975000265550010001982381138560012";
    private static readonly DateTime ConfirmedOn = new(2026, 7, 28);

    private static SalesInvoice TrackedReturn(string number, Action<SalesInvoice>? adjust = null)
    {
        var item = SaleItem();
        item.Cfop = "1202";
        item.CstIcms = "00";
        var ret = Sale(number, date: ConfirmedOn, type: SalesInvoiceType.Return, items: item);
        ret.IsNfeReturn = true;
        ret.NfeStatus = NfeStatus.None;
        adjust?.Invoke(ret);
        return ret;
    }

    private static void Inform(SalesInvoice ret, DateTime issuedOn)
    {
        ret.TaxDocumentIssuedByThirdParty = true;
        ret.TaxDocumentIssueDate = issuedOn;
        ret.ChaveNFe = InformedKey;
        ret.TaxDocumentNumber = "198238";
        ret.TaxDocumentSeries = "1";
    }

    [Theory]
    [InlineData(NfeStatus.None)]
    [InlineData(NfeStatus.Processing)]
    [InlineData(NfeStatus.Rejected)]
    public async Task Return_without_note_is_neither_booked_nor_an_issue(NfeStatus nfe)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", r => r.NfeStatus = nfe));
        await Save(db);

        var data = await new FiscalConferenceService(db).BuildAsync(July());

        Assert.Empty(data.Documents);
        Assert.Empty(data.Issues);
    }

    [Fact]
    public async Task Issued_return_is_booked_on_the_nfe_date_not_on_the_confirmation_date()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", r =>
        {
            r.NfeStatus = NfeStatus.Authorized;
            r.NfeAuthorizedAt = new DateTime(2026, 8, 3, 10, 30, 0);
            r.ChaveNFe = "35260812345678000195550010000004561000004560";
        }));
        await Save(db);

        var july = await new FiscalConferenceService(db).BuildAsync(July());
        var august = await new FiscalConferenceService(db).BuildAsync(August());

        Assert.Empty(july.Documents);
        var line = Assert.Single(august.Documents);
        Assert.Equal(("0", new DateTime(2026, 8, 3), (DateTime?)new DateTime(2026, 8, 3)), (line.IssuerType, line.Date, line.IssueDate));
    }

    [Fact]
    public async Task Informed_return_is_booked_as_third_party_issued_with_the_informed_note()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", r => Inform(r, new DateTime(2026, 8, 2))));
        await Save(db);

        var july = await new FiscalConferenceService(db).BuildAsync(July());
        var august = await new FiscalConferenceService(db).BuildAsync(August());

        Assert.Empty(july.Documents);
        Assert.Empty(july.Issues);
        var line = Assert.Single(august.Documents);
        Assert.Equal("1", line.IssuerType);
        Assert.Equal(("55", "1", "198238", InformedKey), (line.Model, line.Series, line.Number, line.AccessKey));
        Assert.Equal(new DateTime(2026, 8, 2), line.Date);
        Assert.Equal(new DateTime(2026, 8, 2), line.IssueDate);
        Assert.Equal(("E", "D1", true), (line.Direction, line.InternalNumber, line.IsReturn));
        Assert.Empty(august.Issues);
    }

    [Fact]
    public async Task Informed_return_with_a_previously_rejected_own_attempt_is_booked_once()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", r =>
        {
            r.NfeStatus = NfeStatus.Rejected;
            Inform(r, new DateTime(2026, 7, 30));
        }));
        await Save(db);

        var data = await new FiscalConferenceService(db).BuildAsync(July());

        Assert.Equal("1", Assert.Single(data.Documents).IssuerType);
        Assert.Empty(data.Issues);
    }

    [Fact]
    public async Task Return_not_tracked_for_a_note_keeps_the_document_date()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", r =>
        {
            r.IsNfeReturn = false;
            r.TaxDocumentKind = TaxDocumentKind.Other;
        }));
        await Save(db);

        var data = await new FiscalConferenceService(db).BuildAsync(July());

        var line = Assert.Single(data.Documents);
        Assert.Equal(("0", ConfirmedOn), (line.IssuerType, line.Date));
    }

    private static FiscalConferenceRequest July() => new() { Year = 2026, Month = 7 };
    private static FiscalConferenceRequest August() => new() { Year = 2026, Month = 8 };

    private static async Task Save(IUnitOfWork db)
    {
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
    }
}
