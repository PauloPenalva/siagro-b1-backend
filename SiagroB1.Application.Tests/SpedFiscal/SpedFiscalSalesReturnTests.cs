using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Reports.Services.Sped;
using static SiagroB1.Application.Tests.Support.InvoiceReportSeed;
using static SiagroB1.Application.Tests.SpedFiscal.SpedFiscalFileServiceTests;

namespace SiagroB1.Application.Tests.SpedFiscal;

/// <summary>
/// Devolução de venda marcada para nota no arquivo do SPED Fiscal (GAC-1226, spec 2026-11-30 §6.6): a nota do cliente
/// informada sai como documento de terceiro (C100 IND_EMIT 1 + C170); a NF-e própria cancelada fica no mês da NF-e.
/// </summary>
public class SpedFiscalSalesReturnTests
{
    private const string InformedKey = "35261111735975000265550010001982381138560012";

    private static SalesInvoice TrackedReturn(string number, DateTime confirmedOn)
    {
        var line = SaleItem(quantity: 10m, unitPrice: 100m);
        line.Cfop = "1202";
        line.CstIcms = "00";
        line.IcmsBase = 1000m;
        line.IcmsRate = 12m;
        line.IcmsValue = 120m;
        line.CstPis = "98";
        line.CstCofins = "98";
        var ret = Sale(number, date: confirmedOn, type: SalesInvoiceType.Return, items: line);
        ret.IsNfeReturn = true;
        return ret;
    }

    [Fact]
    public async Task Informed_return_is_written_as_third_party_document_with_items()
    {
        var db = await Seeded();
        var ret = TrackedReturn("D1", new DateTime(2026, 6, 30));
        ret.TaxDocumentIssuedByThirdParty = true;
        ret.TaxDocumentIssueDate = new DateTime(2026, 7, 2);
        ret.ChaveNFe = InformedKey;
        ret.TaxDocumentNumber = "198238";
        ret.TaxDocumentSeries = "1";
        db.Context.SalesInvoices.Add(ret);
        await Save(db);

        var lines = Parse((await Service(db).GenerateAsync(Request())).Content);

        var c100 = Assert.Single(lines, l => l.StartsWith("|C100|"));
        Assert.StartsWith($"|C100|0|1|C001|55|00|1|198238|{InformedKey}|02072026|02072026|", c100);
        Assert.Single(lines, l => l.StartsWith("|C170|"));
        Assert.Contains(lines, l => l.StartsWith("|0200|10001|"));
    }

    [Fact]
    public async Task Return_without_note_is_not_written()
    {
        var db = await Seeded();
        db.Context.SalesInvoices.Add(TrackedReturn("D1", new DateTime(2026, 7, 10)));
        await Save(db);

        var lines = Parse((await Service(db).GenerateAsync(Request())).Content);

        Assert.DoesNotContain(lines, l => l.StartsWith("|C100|"));
    }

    [Fact]
    public async Task Cancelled_return_nfe_is_a_void_document_of_the_nfe_month()
    {
        var db = await Seeded();
        var ret = TrackedReturn("D1", new DateTime(2026, 6, 29));
        ret.InvoiceStatus = InvoiceStatus.Cancelled;
        ret.NfeStatus = NfeStatus.Cancelled;
        ret.NfeAuthorizedAt = new DateTime(2026, 7, 1, 9, 0, 0);
        ret.TaxDocumentSeries = "1";
        ret.TaxDocumentNumber = "77";
        db.Context.SalesInvoices.Add(ret);
        await Save(db);

        var june = await SpedVoidDocumentLoader.LoadAsync(db, "01", 2026, 6);
        var july = await SpedVoidDocumentLoader.LoadAsync(db, "01", 2026, 7);

        Assert.Empty(june);
        Assert.Equal("77", Assert.Single(july).Number);
    }
}
