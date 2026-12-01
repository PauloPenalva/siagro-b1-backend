using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using Xunit;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>Estado "nota pendente" da devolução de venda: derivado de campos que já existem, nunca gravado.</summary>
public class SalesReturnTaxDocumentTests
{
    private static SalesInvoice Return(
        InvoiceStatus status = InvoiceStatus.Confirmed, NfeStatus nfe = NfeStatus.None,
        bool isNfeReturn = true, bool informed = false) => new()
    {
        Key = Guid.NewGuid(), CardCode = "C1", InvoiceStatus = status, NfeStatus = nfe, IsNfeReturn = isNfeReturn,
        TaxDocumentIssuedByThirdParty = informed,
        TaxDocumentIssueDate = informed ? new DateTime(2026, 11, 20) : null,
    };

    [Fact]
    public void StateOf_not_a_marked_return_is_not_tracked() =>
        Assert.Equal(SalesReturnTaxDocumentState.NotTracked, SalesReturnTaxDocument.StateOf(Return(isNfeReturn: false)));

    [Fact]
    public void StateOf_cancelled_is_not_tracked() =>
        Assert.Equal(SalesReturnTaxDocumentState.NotTracked,
            SalesReturnTaxDocument.StateOf(Return(status: InvoiceStatus.Cancelled)));

    [Fact]
    public void StateOf_informed_wins_over_nfe_status() =>
        Assert.Equal(SalesReturnTaxDocumentState.Informed, SalesReturnTaxDocument.StateOf(Return(informed: true)));

    [Fact]
    public void StateOf_authorized_is_issued() =>
        Assert.Equal(SalesReturnTaxDocumentState.Issued,
            SalesReturnTaxDocument.StateOf(Return(nfe: NfeStatus.Authorized)));

    [Fact]
    public void StateOf_processing() =>
        Assert.Equal(SalesReturnTaxDocumentState.Processing,
            SalesReturnTaxDocument.StateOf(Return(nfe: NfeStatus.Processing)));

    [Theory]
    [InlineData(NfeStatus.Rejected)]
    [InlineData(NfeStatus.Denied)]
    public void StateOf_rejected_or_denied(NfeStatus nfe) =>
        Assert.Equal(SalesReturnTaxDocumentState.Rejected, SalesReturnTaxDocument.StateOf(Return(nfe: nfe)));

    [Fact]
    public void StateOf_no_note_is_pending() =>
        Assert.Equal(SalesReturnTaxDocumentState.Pending, SalesReturnTaxDocument.StateOf(Return()));

    [Fact]
    public void IsPending_false_for_unconfirmed_return() =>
        Assert.False(SalesReturnTaxDocument.IsPending(Return(status: InvoiceStatus.Pending)));

    [Fact]
    public void IsPending_true_for_confirmed_without_note_and_for_rejected()
    {
        Assert.True(SalesReturnTaxDocument.IsPending(Return()));
        Assert.True(SalesReturnTaxDocument.IsPending(Return(nfe: NfeStatus.Rejected)));
    }

    [Fact]
    public void IsPending_false_for_processing_issued_and_informed()
    {
        Assert.False(SalesReturnTaxDocument.IsPending(Return(nfe: NfeStatus.Processing)));
        Assert.False(SalesReturnTaxDocument.IsPending(Return(nfe: NfeStatus.Authorized)));
        Assert.False(SalesReturnTaxDocument.IsPending(Return(informed: true)));
    }

    [Fact]
    public void PendingExpression_matches_IsPending()
    {
        var all = new List<SalesInvoice>
        {
            Return(), Return(status: InvoiceStatus.Pending), Return(nfe: NfeStatus.Rejected),
            Return(nfe: NfeStatus.Denied), Return(nfe: NfeStatus.Processing), Return(nfe: NfeStatus.Authorized),
            Return(informed: true), Return(isNfeReturn: false), Return(status: InvoiceStatus.Cancelled),
        };
        var viaExpression = all.AsQueryable().Where(SalesReturnTaxDocument.PendingExpression).Select(i => i.Key).ToList();
        var viaMethod = all.Where(SalesReturnTaxDocument.IsPending).Select(i => i.Key).ToList();
        Assert.Equal(viaMethod, viaExpression);
        Assert.Equal(3, viaMethod.Count);
    }
}
