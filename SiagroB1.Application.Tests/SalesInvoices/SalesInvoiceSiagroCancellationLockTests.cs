using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226: com o cancelamento pedido pelo Siagro ao TaxPlus em aberto, o documento fica travado como o "aguardando
/// autorização": nada no cabeçalho nem nas linhas muda e a carga não é recusada.
/// </summary>
public class SalesInvoiceSiagroCancellationLockTests
{
    private static SalesInvoice Issued(string? reason) => new()
    {
        Key = Guid.NewGuid(), CardCode = "C1", BranchCode = "3", InvoiceNumber = "DS000123",
        InvoiceStatus = InvoiceStatus.Confirmed, InvoiceType = SalesInvoiceType.Normal,
        SapDraftEntry = 131416, SapDocEntry = 310027, NfeStatus = NfeStatus.Authorized, NfeStatusReason = reason,
    };

    [Fact]
    public void Requested_reason_is_the_one_the_cancel_service_writes()
    {
        Assert.Equal("Cancelamento da NF-e solicitado ao TaxPlus. Aguardando a SEFAZ.",
            SapSalesInvoiceCancelService.RequestedReason);
        Assert.Equal(SapSalesInvoiceCancelService.RequestedReason, SalesInvoiceNfeLock.SiagroCancellationRequestedReason);
    }

    [Fact]
    public async Task Header_is_frozen_while_the_cancellation_is_requested()
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = Issued(SapSalesInvoiceCancelService.RequestedReason);
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();

        invoice.Comments = "comentário novo";

        var ex = Assert.Throws<DefaultException>(() => SalesInvoiceNfeLock.EnsureHeaderEditable(db.Context.Entry(invoice)));
        Assert.Equal(SalesInvoiceNfeLock.SiagroCancellationRequestedMessage, ex.Message);
    }

    [Fact]
    public async Task Header_of_an_authorized_document_without_request_keeps_non_fiscal_fields_editable()
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = Issued(SapInvoiceSyncService.AuthorizedReason);
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();

        invoice.Comments = "comentário novo";

        SalesInvoiceNfeLock.EnsureHeaderEditable(db.Context.Entry(invoice));
    }

    [Fact]
    public async Task Lines_are_frozen_while_the_cancellation_is_requested()
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = Issued(SapSalesInvoiceCancelService.RequestedReason);
        var item = new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, ItemCode = "SOJA", UnitOfMeasureCode = "KG",
            Quantity = 10m, UnitPrice = 2m,
        };
        db.Context.SalesInvoices.Add(invoice);
        db.Context.SalesInvoicesItems.Add(item);
        await db.SaveChangesAsync();

        var ex = Assert.Throws<DefaultException>(() => SalesInvoiceNfeLock.EnsureItemEditable(NfeStatus.Authorized,
            db.Context.Entry(item), sapLinked: true,
            siagroCancellationRequested: SalesInvoiceNfeLock.IsSiagroCancellationRequested(invoice)));
        Assert.Equal(SalesInvoiceNfeLock.SiagroCancellationRequestedMessage, ex.Message);
    }

    [Fact]
    public void Load_refusal_is_refused_while_the_cancellation_is_requested()
    {
        var ex = Assert.Throws<DefaultException>(() =>
            SalesInvoiceNfeLock.EnsureNoUntransmittedSapDraft(Issued(SapSalesInvoiceCancelService.RequestedReason)));

        Assert.Contains("DS000123", ex.Message);
        Assert.Contains("cancelamento da NF-e solicitado ao TaxPlus", ex.Message);
    }

    [Fact]
    public void Load_refusal_of_an_authorized_document_without_request_passes()
    {
        SalesInvoiceNfeLock.EnsureNoUntransmittedSapDraft(Issued(SapInvoiceSyncService.AuthorizedReason));
    }

    [Fact]
    public void Same_reason_without_invoice_in_sap_is_not_a_request()
    {
        var invoice = Issued(SapSalesInvoiceCancelService.RequestedReason);
        invoice.SapDocEntry = null;

        Assert.False(SalesInvoiceNfeLock.IsSiagroCancellationRequested(invoice));
    }

    [Fact]
    public async Task F3_header_stays_frozen_while_only_the_sap_invoice_cancel_is_owed()
    {
        Assert.Equal("NF-e cancelada na SEFAZ. Aguardando o cancelamento da nota no SAP.",
            SapSalesInvoiceCancelService.SapPendingReason);
        var db = TestDb.CreateUnitOfWork();
        var invoice = Issued(SapSalesInvoiceCancelService.SapPendingReason);
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();

        invoice.Comments = "comentário novo";

        var ex = Assert.Throws<DefaultException>(() => SalesInvoiceNfeLock.EnsureHeaderEditable(db.Context.Entry(invoice)));
        Assert.Equal(SalesInvoiceNfeLock.SiagroCancellationRequestedMessage, ex.Message);
        Assert.True(SalesInvoiceNfeLock.IsSiagroCancellationRequested(invoice));
    }
}
