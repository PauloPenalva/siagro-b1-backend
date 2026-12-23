using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Esboço no SAP dos documentos só fiscais (GAC-1226 parte A, spec §5.1): o complemento de valor sai como nota de saída
/// citando a NF original; a devolução fiscal segue o caminho da devolução própria (nota de crédito baseada). Os
/// documentos são montados à mão aqui; o serviço que os cria vem depois.
/// </summary>
public sealed class SapSalesFiscalAdjustmentDraftServiceTests : IDisposable
{
    private const int OriginDraftEntry = 400;
    private const int OriginDocEntry = 500;
    private const int ChosenUsage = 77;
    private const decimal Quantity = 1_000m;
    private const decimal Price = 0.5m;

    private readonly SapDraftBillingScenario _s = new();
    private readonly SapErpDbContext _sapErp = new(new DbContextOptionsBuilder<SapErpDbContext>()
        .UseInMemoryDatabase("sap-erp-" + Guid.NewGuid()).Options);

    public void Dispose()
    {
        _sapErp.Dispose();
        _s.Dispose();
    }

    private SapSalesInvoiceDraftService Service(string erp = "SAPB1") =>
        new(_s.Db, TaxTestServices.IssuanceGate(_s.Db, erp), _s.Sap, _s.Log, NullLogger<SapSalesInvoiceDraftService>.Instance,
            sapErp: _sapErp);

    private async Task<SalesInvoice> SeedOriginAsync()
    {
        await _s.SeedAsync();
        var origin = _s.Invoice();
        origin.InvoiceNumber = "000009876";
        origin.TaxDocumentNumber = "9876";
        origin.InvoiceDate = new DateTime(2026, 12, 1);
        origin.InvoiceStatus = InvoiceStatus.Confirmed;
        origin.SapDraftEntry = OriginDraftEntry;
        origin.SapDocEntry = OriginDocEntry;
        origin.Items.Single().UsageCode = 70;
        _s.Db.Context.SalesInvoices.Add(origin);
        _sapErp.SapInvoiceLines.Add(new SapInvoiceLine
        {
            DocEntry = OriginDocEntry, LineNum = 0, ItemCode = "SOJA", Quantity = SapDraftBillingScenario.Quantity,
            Price = SapDraftBillingScenario.Price,
        });
        await _sapErp.SaveChangesAsync();
        await _s.Db.SaveChangesAsync();
        return origin;
    }

    private async Task<SalesInvoice> AddAsync(SalesInvoice origin, SalesInvoiceType type)
    {
        var fiscalReturn = type == SalesInvoiceType.FiscalReturn;
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = SapDraftBillingScenario.CardCode, BranchCode = "01", InvoiceType = type,
            TaxDocumentKind = TaxDocumentKind.Nfe, IsNfeReturn = fiscalReturn, InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceNumber = "000012345", InvoiceDate = new DateTime(2026, 12, 22), SalesInvoiceOriginKey = origin.Key,
            PaymentConditionCode = 1,
            TaxPayerComments = $"COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº {origin.TaxDocumentNumber}",
        };
        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = Quantity, UnitPrice = Price,
            UsageCode = ChosenUsage, SalesInvoiceItemOriginKey = fiscalReturn ? origin.Items.Single().Key : null,
        });
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();
        return invoice;
    }

    [Fact]
    public async Task Complement_creates_a_sales_invoice_draft_citing_the_original_note()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.Complement);
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(Quantity * Price, 777);

        await Service().CreateAsync(invoice, "tester");

        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal("oInvoices", draft.DocObjectCode);
        Assert.Equal(SapDraftLine.Priced("SOJA", Quantity, Price, "02", ChosenUsage), Assert.Single(draft.DocumentLines));
        Assert.Equal(new SapDraftDocumentReference(OriginDocEntry, "rot_SalesInvoice", "lrt_00"),
            Assert.Single(draft.DocumentReferences!));
        Assert.Equal(invoice.TaxPayerComments, draft.ClosingRemarks);
        Assert.Equal(777, invoice.SapDraftEntry);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestDocumentType.SalesInvoice, request.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(777, request.SapDraftEntry);
    }

    [Fact]
    public async Task Complement_without_a_load_in_stand_alone_never_calls_the_erp()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.Complement);

        await Service("STANDALONE").CreateAsync(invoice, "tester");

        Assert.Empty(_s.Sap.CreatedDrafts);
        Assert.Null(invoice.SapDraftEntry);
    }

    [Fact]
    public async Task Complement_total_beyond_the_tolerance_deletes_the_draft_and_refuses()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.Complement);
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(Quantity * Price + 0.05m, 778);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().CreateAsync(invoice, "tester"));

        Assert.StartsWith("O total calculado pelo SAP (", e.Message);
        Assert.EndsWith("Complemento não emitido.", e.Message);
        Assert.Equal([778], _s.Sap.DeletedDrafts);
        Assert.Null(invoice.SapDraftEntry);
    }

    [Fact]
    public async Task Complement_whose_original_has_no_sap_note_is_refused_before_calling_the_sap()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.Complement);
        var stored = await _s.Db.Context.SalesInvoices.FirstAsync(i => i.Key == origin.Key);
        stored.SapDocEntry = null;
        await _s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().CreateAsync(invoice, "tester"));

        Assert.Equal("A NF citada não tem nota no SAP.", e.Message);
        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Fiscal_return_creates_the_credit_memo_based_on_the_original_note()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.FiscalReturn);
        _s.Sap.DraftFactory = d => new SapDocumentResult(888, null, Quantity * Price, null, null,
            [new SapDocumentLineResult("RTS-0001", "1202")]);

        await Service().CreateAsync(invoice, "tester");

        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal("oCreditNotes", draft.DocObjectCode);
        Assert.Equal(SapDraftLine.Based(13, OriginDocEntry, 0, Quantity, "02", ChosenUsage), Assert.Single(draft.DocumentLines));
        Assert.Null(draft.DocumentReferences);
        Assert.Equal(888, invoice.SapDraftEntry);
        Assert.Equal("1202", invoice.Items.Single().Cfop);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestDocumentType.SalesReturn, request.DocumentType);
    }

    [Fact]
    public async Task Fiscal_return_total_beyond_the_tolerance_refuses_as_unconfirmed_return()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.FiscalReturn);
        _s.Sap.DraftFactory = _ => new SapDocumentResult(889, null, Quantity * Price + 0.05m, null, null,
            [new SapDocumentLineResult("RTS-0001", "1202")]);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().CreateAsync(invoice, "tester"));

        Assert.EndsWith("Devolução não confirmada.", e.Message);
        Assert.Equal([889], _s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Fiscal_return_without_a_marked_nfe_return_is_out_of_scope()
    {
        var origin = await SeedOriginAsync();
        var invoice = await AddAsync(origin, SalesInvoiceType.FiscalReturn);
        invoice.IsNfeReturn = false;
        await _s.Db.SaveChangesAsync();

        await Service().CreateAsync(invoice, "tester");

        Assert.Empty(_s.Sap.CreatedDrafts);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Return, true, SapRequestDocumentType.SalesReturn)]
    [InlineData(SalesInvoiceType.FiscalReturn, true, SapRequestDocumentType.SalesReturn)]
    [InlineData(SalesInvoiceType.Return, false, SapRequestDocumentType.SalesInvoice)]
    [InlineData(SalesInvoiceType.FiscalReturn, false, SapRequestDocumentType.SalesInvoice)]
    [InlineData(SalesInvoiceType.Complement, false, SapRequestDocumentType.SalesInvoice)]
    [InlineData(SalesInvoiceType.Normal, false, SapRequestDocumentType.SalesInvoice)]
    public void Document_type_of_each_sales_document(SalesInvoiceType type, bool isNfeReturn, SapRequestDocumentType expected)
    {
        var invoice = new SalesInvoice { CardCode = "C0001", InvoiceType = type, IsNfeReturn = isNfeReturn };

        Assert.Equal(expected, SapDocumentRequestLog.DocumentTypeOf(invoice));
        Assert.Equal(SapDocumentRequestLog.KindOf(expected), SapDocumentRequestLog.DocumentKindOf(type, isNfeReturn));
    }

    [Fact]
    public void Credit_note_and_sale_kinds_of_the_fiscal_types()
    {
        Assert.Equal(SapMarketingDocument.CreditMemo, SapDocumentRequestLog.DocumentKindOf(SalesInvoiceType.FiscalReturn, true));
        Assert.Equal(SapMarketingDocument.Invoice, SapDocumentRequestLog.DocumentKindOf(SalesInvoiceType.Complement, false));
    }
}
