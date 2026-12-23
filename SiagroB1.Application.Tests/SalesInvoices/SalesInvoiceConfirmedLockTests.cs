using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Confirmar e depois transmitir: com a regra da NF-e ativa, o documento Normal confirmado é o que vai para o XML e já
/// baixou o contrato. Até a NF-e sair, o que vai para a nota não muda pela API — o caminho é estornar a confirmação.
/// Comentários e a Conferência de entregas seguem livres; na Yokotobi (SAPB1) e na MH Agro nada muda.
/// </summary>
public class SalesInvoiceConfirmedLockTests
{
    private const string ConfirmedMessage = "Documento confirmado: estorne a confirmação para alterar.";

    private static async Task<(UnitOfWork Db, SalesInvoice Invoice)> SeedAsync(
        InvoiceStatus status = InvoiceStatus.Confirmed, SalesInvoiceType type = SalesInvoiceType.Normal,
        bool nfeReturn = false)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "SP", IssuesNfe = true, SapNfSequenceCode = 44, SapWarehouseCode = "02",
        });
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C1", BranchCode = "01", InvoiceStatus = status, InvoiceType = type,
            NfeStatus = NfeStatus.None, InvoiceDate = new DateTime(2026, 10, 2), Comments = "antes", IsNfeReturn = nfeReturn,
            Items =
            [
                new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 2m },
            ],
        };
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return (db, invoice);
    }

    private static FakeBusinessPartnerService Partners() =>
        new(names: new() { ["C1"] = "CLIENTE", ["C2"] = "OUTRO" }, states: new() { ["C1"] = "SP", ["C2"] = "SP" });

    private static SalesInvoicesTaxApplyService Apply(UnitOfWork db, string erp) =>
        TaxTestServices.Apply(db, Partners(), erp, withIssuanceGate: erp == "SAPB1");

    private static SalesInvoicesUpdateService HeaderUpdate(UnitOfWork db, string erp = "STANDALONE") =>
        new(db, Partners(), Apply(db, erp), TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    private static SalesInvoicesItemsUpdateService ItemUpdate(UnitOfWork db, string erp = "STANDALONE") =>
        new(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            Apply(db, erp), TaxTestServices.InactiveFiscalComplement(db), PurchaseDischargeTestServices.Sync(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    private static SalesInvoicesItemsCreateService ItemCreate(UnitOfWork db, string erp = "STANDALONE") =>
        new(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }), Apply(db, erp),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesItemsCreateService>.Instance);

    private static SalesInvoicesItemsDeleteService ItemDelete(UnitOfWork db, string erp = "STANDALONE") =>
        new(db, Apply(db, erp), NullLogger<SalesInvoicesItemsDeleteService>.Instance);

    [Fact]
    public async Task Confirmed_document_cannot_change_the_customer()
    {
        var (db, invoice) = await SeedAsync();
        invoice.CardCode = "C2";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    /// <summary>
    /// GAC-1226 fatia 3: a devolução própria confirmada já movimentou saldo (carga, contrato, venda) e é dela que a NF-e
    /// sai depois — travada como o documento Normal confirmado; o caminho para mudar é estornar.
    /// </summary>
    /// <summary>
    /// GAC-1226 parte A: o documento só fiscal confirmado não é editado em modo nenhum (a trava do tipo vem antes da do
    /// confirmado); o congelamento do confirmado só vale para ele em SAPB1 (<c>IsNfeFlowActiveAsync</c>).
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement, false, "SAPB1")]
    [InlineData(SalesInvoiceType.FiscalReturn, true, "SAPB1")]
    [InlineData(SalesInvoiceType.Complement, false, "STANDALONE")]
    [InlineData(SalesInvoiceType.FiscalReturn, true, "STANDALONE")]
    public async Task Confirmed_fiscal_only_document_is_not_edited_by_the_real_path(SalesInvoiceType type, bool nfeReturn, string erp)
    {
        var (db, invoice) = await SeedAsync(type: type, nfeReturn: nfeReturn);
        invoice.VolumeSpecies = "SACO";
        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db, erp).ExecuteAsync(invoice.Key, invoice, "tester"));
        Assert.Equal(SalesInvoiceFiscalOnlyLock.EditMessage, ex.Message);

        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.Quantity = 5m;
        ex = await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db, erp).ExecuteAsync(item.Key!.Value, item, "tester"));
        Assert.NotNull(ex.Message);
    }

    [Theory]
    [InlineData("SAPB1", SalesInvoiceType.Complement, false, true)]
    [InlineData("SAPB1", SalesInvoiceType.FiscalReturn, true, true)]
    [InlineData("STANDALONE", SalesInvoiceType.Complement, false, false)]
    [InlineData("STANDALONE", SalesInvoiceType.FiscalReturn, true, false)]
    [InlineData("STANDALONE", SalesInvoiceType.Normal, false, true)]
    [InlineData("STANDALONE", SalesInvoiceType.Return, true, true)]
    [InlineData("STANDALONE", SalesInvoiceType.IcmsComplement, false, true)]
    public async Task Nfe_flow_that_freezes_the_confirmed_document_by_mode_and_type(
        string erp, SalesInvoiceType type, bool nfeReturn, bool expected)
    {
        var (db, _) = await SeedAsync();
        var apply = Apply(db, erp);

        var flow = await apply.IsNfeFlowActiveAsync("01", Guid.NewGuid(), type, TaxDocumentKind.Nfe, nfeReturn);

        Assert.Equal(expected, flow);
    }

    [Fact]
    public async Task Confirmed_own_return_cannot_change_the_volume()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true);
        invoice.VolumeSpecies = "SACO";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Confirmed_own_return_line_cannot_change_quantity()
    {
        var (db, _) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true);
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.Quantity = 5m;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Confirmed_own_return_line_cannot_change_freight()
    {
        var (db, _) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true);
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.FreightValue = 3m;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Confirmed_own_return_can_change_internal_comments()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true);
        invoice.Comments = "depois";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("depois", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).Comments);
    }

    /// <summary>A devolução sem marca de nota (as de sempre) continua editável depois de confirmada.</summary>
    [Fact]
    public async Task Confirmed_return_without_the_tax_document_mark_can_still_change_the_volume()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return);
        invoice.VolumeSpecies = "SACO";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("SACO", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).VolumeSpecies);
    }

    [Fact]
    public async Task Confirmed_document_can_change_internal_comments()
    {
        var (db, invoice) = await SeedAsync();
        invoice.Comments = "depois";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("depois", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).Comments);
    }

    /// <summary>Yokotobi: a chave da filial é ignorada em SAPB1, e o documento confirmado segue editável como hoje.</summary>
    [Fact]
    public async Task Sapb1_confirmed_document_can_still_change_the_customer()
    {
        var (db, invoice) = await SeedAsync();
        invoice.CardCode = "C2";

        await HeaderUpdate(db, "SAPB1").ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("C2", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).CardCode);
    }

    /// <summary>Campo que vai para o XML mas não entra no cálculo: prova a trava sem montar o cadastro tributário.</summary>
    [Fact]
    public async Task Pending_document_can_change_the_volume()
    {
        var (db, invoice) = await SeedAsync(InvoiceStatus.Pending);
        invoice.VolumeSpecies = "SACO";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("SACO", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).VolumeSpecies);
    }

    [Fact]
    public async Task Confirmed_document_cannot_change_the_volume()
    {
        var (db, invoice) = await SeedAsync();
        invoice.VolumeSpecies = "SACO";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Confirmed_line_cannot_change_quantity()
    {
        var (db, _) = await SeedAsync();
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.Quantity = 20m;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    /// <summary>A Conferência de entregas acontece depois da confirmação, pelo mesmo serviço.</summary>
    [Fact]
    public async Task Confirmed_line_accepts_the_delivery_reconciliation()
    {
        var (db, _) = await SeedAsync();
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.DeliveredQuantity = 9m;

        await ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester");

        Assert.Equal(9m, (await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync()).DeliveredQuantity);
    }

    [Fact]
    public async Task Sapb1_confirmed_line_can_still_change_quantity()
    {
        var (db, _) = await SeedAsync();
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.Quantity = 20m;

        await ItemUpdate(db, "SAPB1").ExecuteAsync(item.Key!.Value, item, "tester");

        Assert.Equal(20m, (await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync()).Quantity);
    }

    [Fact]
    public async Task Line_cannot_be_added_to_a_confirmed_document()
    {
        var (db, invoice) = await SeedAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ItemCreate(db).ExecuteAsync(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m,
        }, "tester"));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Line_cannot_be_removed_from_a_confirmed_document()
    {
        var (db, _) = await SeedAsync();
        var item = await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ItemDelete(db).ExecuteAsync(item.Key!.Value));

        Assert.Equal(ConfirmedMessage, ex.Message);
    }

    [Fact]
    public async Task Sapb1_confirmed_document_line_can_still_be_removed()
    {
        var (db, _) = await SeedAsync();
        var item = await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync();

        Assert.True(await ItemDelete(db, "SAPB1").ExecuteAsync(item.Key!.Value));
    }
}
