using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseCoverage;

public enum PurchaseCoverageCarrierKind { Self, CounterNote, Plan }

/// <summary>Quem carrega a cobertura: a própria linha, a contranota viva (<see cref="CounterNoteKey"/>) ou, sem ela, o plano.</summary>
public sealed record PurchaseCoverageCarrier(PurchaseCoverageCarrierKind Kind, Guid? CounterNoteKey, string? CounterNoteNumber);

/// <summary>
/// Decide quem carrega a cobertura fiscal de uma NF de compra (GAC-1226 A1). NF de produtor que fica no Siagro
/// (<see cref="SapRuralProducerNoteRule.StaysInSiagroAsync"/>) é só escrituração: a cobertura vai na contranota.
/// Recusa o que nunca se concilia (cancelada, complemento de valor ou de ICMS, nota de custódia).
/// A regra do produtor é opcional porque só existe em SAPB1 (<c>AddSapPurchaseInvoiceDocument</c>); em SAPB1 ela tem de
/// estar lá: sem ela a NF de produtor responderia "a própria linha" e ganharia vínculo em vez de plano — falha alto
/// (<see cref="InvalidOperationException"/>, revisão final). Sem <see cref="IConfiguration"/> (testes), o modo não é lido.
/// </summary>
public class PurchaseCoverageCarrierResolver(IUnitOfWork db, SapRuralProducerNoteRule? ruralProducers = null,
    IConfiguration? configuration = null)
{
    public async Task<PurchaseCoverageCarrier> ResolveAsync(PurchaseInvoice invoice)
    {
        var doc = PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);

        PurchaseFiscalReconciliationRules.EnsureDocumentLinkable(invoice.InvoiceStatus, invoice.InvoiceType, doc);
        PurchaseFiscalReconciliationRules.EnsureNotCustodyNote(invoice.CustodyStorageTransactionKey != null, doc);

        if (ruralProducers is null && ErpMode.IsSapB1(configuration))
            throw new InvalidOperationException(
                "Cobertura de compra em SAPB1 sem a regra do produtor rural (SapRuralProducerNoteRule): erro de montagem.");

        // A contranota é documento próprio, com linhas próprias: carrega a si mesma.
        if (invoice.ProducerInvoiceKey != null || ruralProducers is null || !await ruralProducers.StaysInSiagroAsync(invoice))
            return new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Self, null, null);

        return await PurchaseInvoiceCounterNote.FindValidAsync(db.Context, invoice.Key) is { } note
            ? new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.CounterNote, note.Key, note.InvoiceNumber)
            : new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Plan, null, null);
    }
}
