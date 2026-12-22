using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte A: a devolução fiscal sem carga cuja NF de origem é da carga entra na procura da nota morta e na consulta
/// na hora da carga, como a devolução física (só ela entrava).
/// </summary>
public class SapNoteCancellationFiscalReturnTests
{
    private static async Task<(SiagroB1.Infra.UnitOfWork Db, Guid LoadKey, Guid ReturnKey)> SeedAsync(SalesInvoiceType returnType)
    {
        var db = TestDb.CreateUnitOfWork();
        var loadKey = Guid.NewGuid();
        var origin = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C1", BranchCode = "01", InvoiceType = SalesInvoiceType.Normal,
            InvoiceStatus = InvoiceStatus.Confirmed, ShipmentLoadKey = loadKey,
        };
        var returned = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C1", BranchCode = "01", InvoiceType = returnType, IsNfeReturn = true,
            InvoiceStatus = InvoiceStatus.Confirmed, SalesInvoiceOriginKey = origin.Key, ShipmentLoadKey = null,
            SapDocEntry = 7, SapNoteCancelledAt = new DateTime(2026, 12, 20), TaxDocumentNumber = "123", InvoiceNumber = "000123",
        };
        db.Context.SalesInvoices.AddRange(origin, returned);
        await db.SaveChangesAsync();
        return (db, loadKey, returned.Key);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Return)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Return_documents_without_a_load_are_found_through_the_origin_load(SalesInvoiceType type)
    {
        var (db, loadKey, returnKey) = await SeedAsync(type);

        var dead = await SapNoteCancellation.FindLiveDeadNoteAsync(db.Context, loadKey);
        var keys = await SapNoteCancellation.LiveLoadNoteKeysAsync(db.Context, loadKey);

        Assert.Equal("123", dead?.TaxDocumentNumber);
        Assert.Equal([returnKey], keys);
    }

    [Fact]
    public async Task Complement_without_a_load_is_not_found_through_the_origin_load()
    {
        var (db, loadKey, _) = await SeedAsync(SalesInvoiceType.Complement);

        Assert.Null(await SapNoteCancellation.FindLiveDeadNoteAsync(db.Context, loadKey));
        Assert.Empty(await SapNoteCancellation.LiveLoadNoteKeysAsync(db.Context, loadKey));
    }
}
