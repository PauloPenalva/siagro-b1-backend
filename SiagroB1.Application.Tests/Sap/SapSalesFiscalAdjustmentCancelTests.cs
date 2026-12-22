using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Cancelar" pelo Siagro (TaxPlus → SAP → documento) e XML/DANFE do complemento e da devolução fiscal (GAC-1226 parte A,
/// tarefa 5, spec §6 e §8): o complemento vai pela nota de saída (lote 13, <c>Invoices(n)/Cancel</c>); a devolução fiscal,
/// pela nota de crédito (lote 14, <c>CreditNotes(n)/Cancel</c>). Depois do cancelamento: documento Cancelado e nenhum
/// efeito em contrato ou carga. Nada fala com SAP, Service Layer ou TaxPlus reais.
/// </summary>
public class SapSalesFiscalAdjustmentCancelTests
{
    public static IEnumerable<object[]> Cases() =>
    [
        [SalesInvoiceType.Complement, false], [SalesInvoiceType.Complement, true],
        [SalesInvoiceType.FiscalReturn, false], [SalesInvoiceType.FiscalReturn, true],
    ];

    private static async Task<SapFiscalAdjustmentScenario> AuthorizedAsync(SalesInvoiceType type, bool withLoad)
    {
        var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();
        await s.MarkIssuedAsync(NfeStatus.Authorized);
        return s;
    }

    private static TaxPlusDocument Requested(SapFiscalAdjustmentScenario s) => s.Fake.Doc(TaxPlusStatus.CancellationRequested);

    private static TaxPlusDocument Cancelled(SapFiscalAdjustmentScenario s) =>
        s.Fake.Doc(10, SapFiscalAdjustmentScenario.TaxPlusFake.CancelledEntry());

    // ---------------------------------------------------------------- cancelar

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Cancel_goes_taxplus_then_sap_then_document_by_the_note_of_its_kind(SalesInvoiceType type, bool withLoad)
    {
        using var s = await AuthorizedAsync(type, withLoad);
        var before = await s.SnapshotAsync();
        s.Fake.Answer(() => Requested(s), () => Cancelled(s));

        var outcome = await s.CancelAsync();

        Assert.Equal([(s.BatchId, SapFiscalAdjustmentScenario.Justification)], s.Fake.CancellationRequests);
        // O lote da nota do tipo: 13 (nota de saída) para o complemento, 14 (nota de crédito) para a devolução fiscal.
        Assert.All(s.Fake.QueriedBatches, b => Assert.Equal(s.BatchId, b));
        if (s.IsComplement)
        {
            Assert.Equal([s.NoteEntry], s.Sap.CancelledInvoices);
            Assert.Empty(s.Sap.CancelledCreditMemos);
        }
        else
        {
            Assert.Equal([s.NoteEntry], s.Sap.CancelledCreditMemos);
            Assert.Empty(s.Sap.CancelledInvoices);
        }

        var saved = await s.ReloadAsync();
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.Equal(SapFiscalAdjustmentScenario.Justification, saved.NfeCancellationReason);
        Assert.Equal("135260000999999", saved.NfeCancellationProtocol);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(NfeStatus.Cancelled, outcome.NfeStatus);
        Assert.Equal(before, await s.SnapshotAsync());

        var request = Assert.Single(await s.RequestsAsync(SapRequestOperation.CancelNfe));
        Assert.Equal(s.IsComplement ? SapRequestDocumentType.SalesInvoice : SapRequestDocumentType.SalesReturn, request.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Nfe_that_is_not_authorized_is_refused_without_calling_taxplus_or_sap(SalesInvoiceType type, bool withLoad)
    {
        using var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();
        await s.MarkIssuedAsync(NfeStatus.Processing);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.Equal(SapSalesInvoiceCancelService.OnlyAuthorizedMessage, e.Message);
        Assert.Empty(s.Fake.CancellationRequests);
        Assert.Empty(s.Sap.CancelledInvoices);
        Assert.Empty(s.Sap.CancelledCreditMemos);
        Assert.Equal(InvoiceStatus.Confirmed, (await s.ReloadAsync()).InvoiceStatus);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Document_without_a_note_in_the_sap_is_refused(SalesInvoiceType type, bool withLoad)
    {
        using var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        // Complemento: a venda recusa ("só o emitido pelo Siagro com nota no SAP"); devolução fiscal: a da devolução (nota
        // pendente, que sai pelo "Cancelar" comum do documento).
        Assert.Equal(s.IsComplement ? SapSalesInvoiceCancelService.NotIssuedMessage : SapSalesInvoiceCancelService.PendingReturnMessage,
            e.Message);
        Assert.Empty(s.Fake.CancellationRequests);
        Assert.Empty(s.Sap.CancelledInvoices);
        Assert.Empty(s.Sap.CancelledCreditMemos);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Sap_refusal_after_the_sefaz_keeps_the_document_alive_with_the_pending_flag(SalesInvoiceType type, bool withLoad)
    {
        using var s = await AuthorizedAsync(type, withLoad);
        var before = await s.SnapshotAsync();
        s.Fake.Answer(() => Requested(s), () => Cancelled(s));
        s.Sap.FailCancelWith = new DefaultException("Documento com baixa");
        s.Sap.FailCancelCreditMemoWith = new DefaultException("Documento com baixa");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.CancelAsync());

        Assert.StartsWith(SapSalesInvoiceCancelService.SapRefusedPrefix, e.Message);
        var saved = await s.ReloadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.True(saved.SapCancelPending);
        Assert.Equal(before, await s.SnapshotAsync());

        // Resolvido o problema no SAP, o novo "Cancelar" só conclui a nota do SAP e o documento: sem novo pedido ao TaxPlus.
        s.Sap.FailCancelWith = null;
        s.Sap.FailCancelCreditMemoWith = null;
        await s.CancelAsync();

        Assert.Single(s.Fake.CancellationRequests);
        Assert.Equal(InvoiceStatus.Cancelled, (await s.ReloadAsync()).InvoiceStatus);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    // ---------------------------------------------------------------- XML e DANFE

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Xml_and_danfe_come_from_the_batch_of_the_note_kind(SalesInvoiceType type, bool withLoad)
    {
        using var s = await AuthorizedAsync(type, withLoad);

        var (xml, xmlName) = await s.FiscalFiles().GetXmlAsync(s.DocKey);
        var (danfe, danfeName) = await s.FiscalFiles().GetDanfeAsync(s.DocKey);

        Assert.Equal(new byte[] { 1, 2, 3 }, xml);
        Assert.Equal($"{SapFiscalAdjustmentScenario.AccessKey}-procNFe.xml", xmlName);
        Assert.Equal(new byte[] { 9, 8 }, danfe);
        Assert.Equal($"{SapFiscalAdjustmentScenario.AccessKey}.pdf", danfeName);
        // 13 = nota de saída (complemento); 14 = nota de crédito (devolução fiscal).
        Assert.Equal([s.BatchId, s.BatchId], s.Fake.FileBatches);
        Assert.Contains(s.IsComplement ? "13" : "14", s.BatchId[2..4]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Xml_of_a_nfe_not_authorized_is_refused_without_calling_taxplus(SalesInvoiceType type, bool withLoad)
    {
        using var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();
        await s.MarkIssuedAsync(NfeStatus.Processing);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.FiscalFiles().GetXmlAsync(s.DocKey));

        Assert.Equal(SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage, e.Message);
        Assert.Empty(s.Fake.FileBatches);
    }
}
