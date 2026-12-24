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
/// </summary>
public class PurchaseCoverageCarrierResolver(IUnitOfWork db, SapRuralProducerNoteRule? ruralProducers = null)
{
    public async Task<PurchaseCoverageCarrier> ResolveAsync(PurchaseInvoice invoice)
    {
        var doc = PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);

        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException($"O documento de entrada {doc} está cancelado e não pode ser conciliado.");

        if (invoice.InvoiceType == PurchaseInvoiceType.ValueComplement)
            throw new DefaultException(
                $"O documento {doc} é complemento de valor: não se concilia com romaneio; o título nasce na confirmação.");

        if (invoice.InvoiceType == PurchaseInvoiceType.IcmsComplement)
            throw new DefaultException($"O documento {doc} é complemento de ICMS: não se concilia com romaneio.");

        if (invoice.CustodyStorageTransactionKey != null)
            throw new DefaultException($"A NF {doc} é nota de custódia de armazenagem, não NF de venda do fornecedor.");

        // A contranota é documento próprio, com linhas próprias: carrega a si mesma.
        if (invoice.ProducerInvoiceKey != null || ruralProducers is null || !await ruralProducers.StaysInSiagroAsync(invoice))
            return new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Self, null, null);

        return await PurchaseInvoiceCounterNote.FindValidAsync(db.Context, invoice.Key) is { } note
            ? new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.CounterNote, note.Key, note.InvoiceNumber)
            : new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Plan, null, null);
    }
}
