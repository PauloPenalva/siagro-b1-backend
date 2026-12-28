using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Estorna a confirmação, devolvendo o documento a pendente para poder ser corrigido.
///
/// Reabre a edição e LIMPA o carimbo de aprovação: documento pendente com aprovador preenchido mente na tela e no
/// relatório. O único efeito a desfazer é o da "outra compra" (spec 2026-10-17 §3): as parcelas e as retenções nascidas na
/// confirmação são canceladas no mesmo SaveChanges, e recusadas se já tiverem baixa. A confirmação é idempotente por
/// título ativo, então sem este cancelamento um estorno + edição + nova confirmação manteria títulos velhos.
/// </summary>
public class PurchaseInvoicesReverseConfirmService(
    IUnitOfWork db,
    FinancialDocumentsOtherPurchaseService otherPurchaseTitles,
    FiscalStockPeriodGuard? periodGuard = null,
    IAccountingPostingService? accounting = null,
    IPurchaseInvoiceErpDocument? erp = null,
    ILogger<PurchaseInvoicesReverseConfirmService>? logger = null,
    PurchaseFutureDeliveryRules? futureDelivery = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    /// <param name="sapAlreadyCancelled">A nota já está cancelada no SAP (sincronização, GAC-1226 fatia 3): as mesmas regras e
    /// efeitos, sem chamar o SAP.</param>
    /// <param name="expectedSapDocEntry">Revisão final BE-I1: a nota que quem chama viu cancelada (sincronização). Lido o
    /// documento sob a trava, se ele já não aponta essa nota (o usuário estornou e confirmou de novo nesse meio tempo),
    /// nada é feito.</param>
    /// <returns>true quando estornou; false só quando o documento já não aponta <paramref name="expectedSapDocEntry"/>.</returns>
    public async Task<bool> ExecuteAsync(Guid key, string userName, bool sapAlreadyCancelled = false,
        int? expectedSapDocEntry = null)
    {
        // GAC-1226 fatia 3: a trava do documento (nfe:{Key}) ANTES de ler, como no Confirmar. Sem ERP, nenhuma trava.
        await using var held = erp is null ? null : await erp.LockAsync(key);

        var invoice = await db.Context.PurchaseInvoices
                          .FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        // BE-I1: lido sob a trava — estornar outra nota (viva) com o passo do SAP pulado deixaria nota viva sem documento.
        if (expectedSapDocEntry is not null && invoice.SapDocEntry != expectedSapDocEntry)
            return false;

        // GAC-1226 fatia 4 (spec §6.6): a contra-nota com nota no SAP só se desfaz no SAP.
        PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap(invoice);

        // NF-e emitida continua valendo na SEFAZ: desfazer a confirmação deixaria a nota
        // sem efeito no sistema. O caminho é o cancelamento da NF-e.
        if (invoice.NfeStatus is NfeStatus.Processing or NfeStatus.Authorized or NfeStatus.Cancelled)
            throw new DefaultException(NfeLockRules.EmittedReverseMessage);

        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException("Somente documento confirmado pode ser estornado.");

        // O estorno tira a entrada do estoque fiscal do mês gravado: mês fechado recusa.
        await _periodGuard.EnsureOpenAsync(invoice, FiscalStockPeriodGuard.StockDate(invoice));

        // A contra-nota referencia a chave desta escrituração (spec 2026-10-10 D10).
        await PurchaseInvoiceCounterNote.EnsureNoValidAsync(db.Context, invoice.Key, "estornar a confirmação");

        // NF mãe com remessa viva não volta a Pendente pelo usuário. Cancelada no SAP, volta: as remessas ficam (parte B §6.2).
        if (!sapAlreadyCancelled && futureDelivery is not null && invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
            await futureDelivery.EnsureNoLiveRemittancesAsync(invoice.Key);

        await otherPurchaseTitles.EnsureCanUndoAsync(invoice.Key);

        // GAC-1226 fatia 3 (spec §6.3): só o documento com nota no SAP fala com o SAP. O confirmado antes de a filial ser
        // ligada (sem SapDocEntry) estorna como sempre, num SaveChanges só, sem transação.
        if (erp is null || invoice.SapDocEntry is null)
        {
            await EffectsAsync();
            await db.SaveChangesAsync();
            await RefreshInboxCoverageAsync(invoice);
            return true;
        }

        // GAC-1226 A2: a nota adotada é do fiscal e continua viva no SAP; o estorno desfaz só o que é do Siagro.
        await PurchaseInvoiceErpCancellation.RunAsync(db, erp, invoice, userName,
            skipErp: sapAlreadyCancelled || invoice.SapAdopted, EffectsAsync, logger);
        await RefreshInboxCoverageAsync(invoice);
        return true;

        async Task EffectsAsync()
        {
            await ApplyEffectsAsync(invoice, userName);
            // As remessas da mãe cancelada no SAP ficam, com o aviso (parte B §6.2).
            if (sapAlreadyCancelled && futureDelivery is not null && invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
                await futureDelivery.WarnRemittancesOfCancelledMotherAsync(invoice.Key, DateTime.Now);
        }
    }

    /// <summary>
    /// GAC-1226 A2: o estorno desfez os vínculos de compra; a NF-e recebida deixa de aparecer como coberta, e a remessa deixa de
    /// consumir a NF mãe. Sem linha da caixa do add-on (e sempre no STANDALONE), só as consultas que a procuram.
    /// </summary>
    private Task RefreshInboxCoverageAsync(Domain.Entities.PurchaseInvoice invoice) =>
        ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, invoice, logger);

    /// <summary>Os efeitos do estorno no Siagro (títulos, contabilidade, situação), sem gravar.</summary>
    private async Task ApplyEffectsAsync(Domain.Entities.PurchaseInvoice invoice, string userName)
    {
        otherPurchaseTitles.EnqueueUndo(invoice.Key, userName);

        // Estorno da contabilização (655 itens / 665 total); sem lançamento da confirmação, não faz nada.
        if (accounting is not null)
        {
            var postingLines = await db.Context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync();
            var (itemsCtx, documentCtx) = await PurchaseInvoicePostingContext.BuildAsync(db, invoice, postingLines,
                PurchaseInvoicePostingContext.UndoEvent, DateTime.Today, false);
            await accounting.PostReversalAsync("655", itemsCtx, PurchaseInvoicePostingContext.ConfirmEvent, userName);
            await accounting.PostReversalAsync("665", documentCtx, PurchaseInvoicePostingContext.ConfirmEvent, userName);
        }

        invoice.InvoiceStatus = InvoiceStatus.Pending;
        invoice.ApprovedAt = null;
        invoice.ApprovedBy = null;
        invoice.UpdatedAt = DateTime.Now;
        invoice.UpdatedBy = userName;
    }
}
