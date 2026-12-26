using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>Documento do produtor confirmado; sem contra-nota, <paramref name="Message"/> diz o motivo.</summary>
public sealed record ProducerEntryResultDto(Guid ProducerInvoiceKey, Guid? CounterNoteKey, string? Message);

/// <summary>
/// "Confirmar e gerar contra-nota" (GAC-1226 A2, só SAPB1): a NF do produtor rural na filial que emite contra-nota
/// confirma só no Siagro e a contra-nota nasce na mesma ação. As duas chamadas são em sequência: cada uma toma e solta a
/// própria trava do documento (nfe:{Key}), que não é reentrante — nada aqui a toma por fora. Contra-nota recusada depois
/// da confirmação não a desfaz: o documento fica Confirmado e "Gerar contra-nota" continua disponível.
/// </summary>
public class PurchaseInvoicesProducerEntryService(
    IUnitOfWork db,
    IConfiguration configuration,
    SapRuralProducerNoteRule ruralProducers,
    PurchaseInvoicesConfirmService confirmService,
    PurchaseInvoicesCounterNoteCreateService counterNoteService)
{
    public const string NotProducerMessage =
        "Este documento não é de produtor rural em filial que emite contra-nota.";

    public const string CounterNoteRefusedMessage = "Documento confirmado. A contra-nota não foi gerada: {0}";

    public async Task<ProducerEntryResultDto> ExecuteAsync(Guid key, string userName)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is null)
            throw new DefaultException(FiscalCoverageManualGuard.DisabledMessage);

        var invoice = await db.Context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        if (invoice.IssuerType != DocumentIssuerType.ThirdParty || invoice.InvoiceType != PurchaseInvoiceType.Normal ||
            invoice.TaxDocumentKind != TaxDocumentKind.Nfe || !await ruralProducers.StaysInSiagroAsync(invoice))
            throw new DefaultException(NotProducerMessage);

        // Qualquer situação que não a Confirmada passa pelo Confirmar: é ele que recusa a cancelada, com a mensagem dele.
        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            await confirmService.ExecuteAsync(key, userName, enforceAccountingAssignment: true);

        try
        {
            var note = await counterNoteService.ExecuteAsync(key, userName);
            return new ProducerEntryResultDto(key, note.Key, null);
        }
        catch (DefaultException e)
        {
            return new ProducerEntryResultDto(key, null, string.Format(CounterNoteRefusedMessage, e.Message));
        }
    }
}
