using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Exclui o documento de entrada e suas linhas.
///
/// Só documento PENDENTE: depois de confirmado o caminho é estornar e cancelar, que preserva o
/// rastro. Mesma regra do documento de saída.
///
/// As linhas são removidas explicitamente porque <c>PurchaseInvoiceKey</c> é nulável — a relação é
/// opcional, e sem o RemoveRange elas ficariam órfãs com FK nula em vez de sumir. Tudo num único
/// SaveChanges, então é atômico sem precisar de transação explícita.
///
/// O userName não carimba nada (o registro deixa de existir): só vai ao registro de pedidos ao SAP.
/// </summary>
public class PurchaseInvoicesDeleteService(IUnitOfWork db, IPurchaseInvoiceErpDocument? erp = null,
    IConfiguration? configuration = null)
{
    /// <param name="userName">Só para o registro de pedidos ao SAP (exclusão do esboço deixado por uma tentativa).</param>
    public async Task ExecuteAsync(Guid key, string userName = "Unknown")
    {
        // GAC-1226 fatia 3: a trava do documento (nfe:{Key}) ANTES de ler — um Confirmar em andamento pode estar lançando a
        // nota no SAP. Sem ERP, nenhuma trava.
        await using var held = erp is null ? null : await erp.LockAsync(key);

        await ExecuteUnderLockAsync(key, userName);
    }

    /// <summary>
    /// O mesmo <see cref="ExecuteAsync"/> para quem JÁ detém nfe:{Key} (a adoção que falhou, GAC-1226): a trava de sessão não
    /// é reentrante.
    /// </summary>
    public async Task ExecuteUnderLockAsync(Guid key, string userName)
    {
        var invoice = await db.Context.PurchaseInvoices
                          .Include(x => x.Items)
                          .FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap(invoice);

        if (invoice.InvoiceStatus != InvoiceStatus.Pending)
            throw new DefaultException(
                "Somente documento pendente pode ser excluído. Cancele o documento.");

        // GAC-1226 A1: vínculo de cobertura de compra (qualquer situação) tem FK Restrict. Decide pelo dado, antes do
        // interceptor (que, com as linhas rastreadas, recusaria com a mensagem da linha) e de qualquer remoção. Com a chave
        // ligada, a conciliação antiga das linhas: convertida sai junto, não convertida recusa (revisão final I3).
        await PurchaseCoverageDeleteGuard.EnsureInvoiceDeletableAsync(db.Context, invoice.Key, configuration);

        PurchaseInvoiceNfeLock.EnsureDeletable(invoice);
        await InvoiceSettledFinancialGuard.EnsurePurchaseHasNoSettlementAsync(db.Context, invoice.Key, invoice.InvoiceNumber);
        await PurchaseInvoiceCounterNote.EnsureNotReferencedAsync(db.Context, invoice.Key);
        await PurchaseInvoiceReferenceGuard.EnsureNotReferencedAsync(db.Context, invoice);
        await StorageCustodyGuard.EnsurePurchaseHasNoLaterStepAsync(db.Context, invoice.Key);

        // GAC-1226 fatia 3 (spec §6.4): o esboço que uma tentativa de confirmar deixou aberto no SAP sai junto; nota viva de
        // uma tentativa anterior recusa (o documento continua). Depois das guardas do Siagro, antes de remover.
        if (erp is not null)
            await erp.DeleteLeftoverDraftAsync(invoice, userName);

        // A FK de PURCHASE_INVOICE_NFE_XMLS para o documento é NoAction: sem remover os XMLs (da NF-e
        // rejeitada) antes, o delete estoura 547 no banco real. O InMemory dos testes não acusaria.
        db.Context.PurchaseInvoiceNfeXmls.RemoveRange(
            await db.Context.PurchaseInvoiceNfeXmls.Where(x => x.PurchaseInvoiceKey == invoice.Key).ToListAsync());

        await StorageReturnReconciliationsService.RemoveForInvoiceAsync(db.Context, invoice.Key);

        // Vínculos de CT-e: os do próprio documento somem (a FK do CT-e é Cascade, mas o InMemory dos testes não acusaria);
        // os que apontam para ele (FK Restrict) perdem só o vínculo e guardam a chave de acesso.
        db.Context.PurchaseInvoiceTransportedDocuments.RemoveRange(
            await db.Context.PurchaseInvoiceTransportedDocuments.Where(x => x.PurchaseInvoiceKey == invoice.Key).ToListAsync());
        foreach (var link in await db.Context.PurchaseInvoiceTransportedDocuments
                     .Where(x => x.TransportedPurchaseInvoiceKey == invoice.Key).ToListAsync())
            link.TransportedPurchaseInvoiceKey = null;

        // O DF-e recebido guarda o número do documento sem FK: solta o vínculo no mesmo SaveChanges.
        await PurchaseInvoiceReceivedDfeLink.ClearAsync(db.Context, invoice);

        db.Context.PurchaseInvoicesItems.RemoveRange(invoice.Items);
        db.Context.PurchaseInvoices.Remove(invoice);

        await db.SaveChangesAsync();
    }
}
