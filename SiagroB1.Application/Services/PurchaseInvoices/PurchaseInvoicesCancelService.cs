using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Cancela o documento de entrada.
///
/// Nesta fase não há nada para estornar: o documento nunca moveu saldo, ledger ou romaneio.
/// Cancelar tira o registro da conciliação — sem apagar o documento, porque o índice único é filtrado
/// por status e o rastro do que foi lançado precisa sobreviver. A chave da NF-e de TERCEIRO volta a
/// ficar livre para relançamento; a da NF-e PRÓPRIA nunca é reaproveitada (o número é da reserva).
/// </summary>
public class PurchaseInvoicesCancelService(
    IUnitOfWork db,
    FinancialDocumentsOtherPurchaseService otherPurchaseTitles,
    FiscalStockPeriodGuard? periodGuard = null,
    IAccountingPostingService? accounting = null,
    IPurchaseInvoiceErpDocument? erp = null,
    ILogger<PurchaseInvoicesCancelService>? logger = null,
    PurchaseFutureDeliveryRules? futureDelivery = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    public Task ExecuteAsync(Guid key, string userName) => CancelAsync(key, userName, afterNfe: false);

    /// <summary>Fase 2 do cancelamento da NF-e: a SEFAZ já cancelou; a trava da NF-e não se aplica.</summary>
    public virtual Task CancelAfterNfeAsync(Guid key, string userName) => CancelAsync(key, userName, afterNfe: true);

    /// <summary>Ensaio antes de falar com a SEFAZ: só as regras de negócio, nada é alterado.</summary>
    public async Task EnsureCanCancelAsync(Guid key)
    {
        var invoice = await db.Context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        PurchaseInvoiceSapLock.EnsureNotAdopted(invoice);
        await EnsureNoLiveRemittancesAsync(invoice);
        await EnsureBusinessRulesAsync(invoice.Key, invoice.InvoiceStatus, invoice.InvoiceNumber);
        await EnsurePeriodOpenAsync(invoice);
    }

    /// <summary>NF mãe de entrega futura com remessa viva não é cancelada pelo usuário (GAC-1226 parte B §6.2).</summary>
    private Task EnsureNoLiveRemittancesAsync(Domain.Entities.PurchaseInvoice invoice) =>
        futureDelivery is not null && invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother
            ? futureDelivery.EnsureNoLiveRemittancesAsync(invoice.Key)
            : Task.CompletedTask;

    /// <summary>Documento que conta no estoque fiscal não sai de mês fechado (data gravada).</summary>
    private async Task EnsurePeriodOpenAsync(Domain.Entities.PurchaseInvoice invoice)
    {
        if (FiscalStockPeriodGuard.IsBookable(invoice.InvoiceStatus))
            await _periodGuard.EnsureOpenAsync(invoice, FiscalStockPeriodGuard.StockDate(invoice));
    }

    private async Task CancelAsync(Guid key, string userName, bool afterNfe)
    {
        // GAC-1226 fatia 3: a trava do documento (nfe:{Key}) ANTES de ler, como no Confirmar. A fase 2 do cancelamento da
        // NF-e própria não a toma: quem chama (o cancelamento da NF-e) já a segura e ela não é reentrante — e documento
        // com NF-e própria nunca tem nota de entrada no SAP.
        await using var held = erp is null || afterNfe ? null : await erp.LockAsync(key);

        var invoice = await db.Context.PurchaseInvoices.FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento de entrada já está cancelado.");

        PurchaseInvoiceSapLock.EnsureNotAdopted(invoice);

        if (afterNfe)
        {
            if (invoice.NfeStatus != NfeStatus.Cancelled)
                throw new DefaultException("A NF-e deste documento não está cancelada na SEFAZ.");
        }
        else
        {
            // Contra-nota com nota no SAP: cancelar é no SAP (a sincronização usa o caminho pós-NF-e, que segue livre).
            PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap(invoice);
            PurchaseInvoiceNfeLock.EnsureCancellable(invoice);
            // Só no cancelamento pedido pelo usuário (e no ensaio acima): depois da SEFAZ/SAP não há mais o que recusar.
            await EnsureNoLiveRemittancesAsync(invoice);
        }

        await EnsureBusinessRulesAsync(invoice.Key, invoice.InvoiceStatus, invoice.InvoiceNumber);
        await EnsurePeriodOpenAsync(invoice);

        // GAC-1226 fatia 3 (spec §6.4): o Pendente com uma tentativa anterior no SAP — nota viva recusa (o SAP ficaria com
        // uma nota viva sem documento), esboço aberto é apagado como no Excluir. Sem ciclo aberto, nenhuma leitura no SAP.
        if (erp is not null && !afterNfe && invoice.InvoiceStatus == InvoiceStatus.Pending)
            await erp.CancelLeftoverAsync(invoice, userName);

        // O Confirmado com nota no SAP cancela a nota por último, dentro de uma transação; o resto cancela como sempre.
        if (erp is null || afterNfe || invoice.InvoiceStatus != InvoiceStatus.Confirmed || invoice.SapDocEntry is null)
        {
            await ApplyEffectsAsync(invoice, userName, afterNfe);
            await db.SaveChangesAsync();
            await RefreshInboxCoverageAsync(invoice);
            return;
        }

        await PurchaseInvoiceErpCancellation.RunAsync(db, erp, invoice, userName, skipErp: false,
            () => ApplyEffectsAsync(invoice, userName, afterNfe), logger);
        await RefreshInboxCoverageAsync(invoice);
    }

    /// <summary>
    /// GAC-1226 parte B: a remessa cancelada deixa de consumir a NF mãe, cuja linha na caixa de recebidas muda. A do próprio
    /// documento já foi solta nos efeitos. Documento comum não consulta nada.
    /// </summary>
    private Task RefreshInboxCoverageAsync(Domain.Entities.PurchaseInvoice invoice) =>
        invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.None
            ? Task.CompletedTask
            : ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, invoice, logger);

    /// <summary>Os efeitos do cancelamento no Siagro (contabilidade, situação, conciliação, DF-e, títulos), sem gravar.</summary>
    private async Task ApplyEffectsAsync(Domain.Entities.PurchaseInvoice invoice, string userName, bool afterNfe)
    {
        // Estorno da contabilização (655 itens / 665 total); sem lançamento da confirmação, não faz nada.
        if (accounting is not null)
        {
            var postingLines = await db.Context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync();
            var (itemsCtx, documentCtx) = await PurchaseInvoicePostingContext.BuildAsync(db, invoice, postingLines,
                PurchaseInvoicePostingContext.UndoEvent, DateTime.Today, afterNfe);
            await accounting.PostReversalAsync("655", itemsCtx, PurchaseInvoicePostingContext.ConfirmEvent, userName);
            await accounting.PostReversalAsync("665", documentCtx, PurchaseInvoicePostingContext.ConfirmEvent, userName);
        }

        invoice.InvoiceStatus = InvoiceStatus.Cancelled;
        invoice.CanceledAt = DateTime.Now;
        invoice.CanceledBy = userName;
        // GAC-1226 fatia 3: o aviso do SAP (ex.: "nota cancelada no SAP: confirme de novo ou cancele") perde a razão.
        PurchaseInvoiceSapTracking.ClearPending(invoice);

        await StorageReturnReconciliationsService.RemoveForInvoiceAsync(db.Context, invoice.Key);
        // Cancelada, a chave volta a ficar livre: o DF-e recebido deixa de apontar para o documento.
        await PurchaseInvoiceReceivedDfeLink.ClearAsync(db.Context, invoice);
        otherPurchaseTitles.EnqueueUndo(invoice.Key, userName);
    }

    private async Task EnsureBusinessRulesAsync(Guid key, InvoiceStatus status, string? invoiceNumber)
    {
        if (status == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento de entrada já está cancelado.");

        // Título baixado (parcial ou integral), por qualquer caminho: primeira recusa, antes da SEFAZ.
        await InvoiceSettledFinancialGuard.EnsurePurchaseHasNoSettlementAsync(db.Context, key, invoiceNumber);

        // Complemento de valor próprio aponta itens desta nota (spec 2026-10-14, D4/C8). Vale para o cancelamento do
        // documento e, pelo ensaio do handler, para o da NF-e — antes de falar com a SEFAZ. Primeira das recusas: a nº 5
        // de referência da CEAGUI dev tem uma devolução Rejeitada ainda ativa, e o roteiro espera ver C8.
        await PurchaseInvoiceComplement.EnsureNoActiveComplementAsync(db.Context, key, invoiceNumber);

        // A devolução referencia a chave desta nota (refNFe): cancelar a origem a deixaria apontando
        // para uma NF-e cancelada. Mesma regra que a saída já tem.
        if (await db.Context.PurchaseInvoices.AnyAsync(x =>
                x.PurchaseInvoiceOriginKey == key && x.IsNfeReturn && x.InvoiceStatus != InvoiceStatus.Cancelled))
            throw new DefaultException("Documento de entrada possui devolução.");

        // A contra-nota referencia a chave desta escrituração (spec 2026-10-10 D10).
        await PurchaseInvoiceCounterNote.EnsureNoValidAsync(db.Context, key, "cancelar a escrituração");

        // Cadeia de custódia na ordem inversa (spec 2026-10-12 §4.5).
        await StorageCustodyGuard.EnsurePurchaseHasNoLaterStepAsync(db.Context, key);

        // Títulos firmes (spec 2026-10-13, regras 6-7): cancelar o documento desfaz os vínculos, e o interceptor recusa
        // se algum firme está composto ou baixado. Sem este ensaio a recusa viria no SaveChanges da fase 2, DEPOIS de
        // a SEFAZ já ter cancelado a NF-e (NfeStatus=Cancelled com o documento ainda ativo).
        // Vínculos da conciliação antiga e da cobertura de compra (GAC-1226).
        var lineKeys = await db.Context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => l.PurchaseInvoiceKey == key)
            .Select(l => l.Key!.Value)
            .ToListAsync();
        var linkKeys = await PurchaseCoverageLinkKeys.OfLinesAsync(db.Context, lineKeys);
        foreach (var firm in PurchaseFirmPayableRules.ActiveFirmsOf(db.Context, linkKeys))
            PurchaseFirmPayableRules.EnsureLoose(db.Context, firm);

        // Spec 2026-10-13 D11: o complemento de valor tem o firme na LINHA (OriginType PurchaseInvoice); composto ou
        // baixado, recusa aqui também, antes da SEFAZ (P12).
        PurchaseFirmPayableRules.EnsureValueComplementFirmsLoose(db.Context, lineKeys);

        // Outra compra (spec 2026-10-17 §3): parcela ou retenção já baixada recusa aqui, antes da SEFAZ.
        await otherPurchaseTitles.EnsureCanUndoAsync(key);
    }
}
