using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// O passo comum de Estornar e Cancelar o Documento de Entrada com nota no ERP (GAC-1226 fatia 3, spec §6.3 e §6.4):
/// transação → efeitos do Siagro → por ÚLTIMO o cancelamento da nota no ERP e a limpeza dos campos do SAP → gravação →
/// commit. A nota cancelada não volta: tudo o que pode recusar no Siagro (as regras de quem chama e os efeitos) roda antes.
/// </summary>
internal static class PurchaseInvoiceErpCancellation
{
    /// <param name="skipErp">Não chama o ERP: a nota já está cancelada nele (sincronização) ou não foi lançada pelo Siagro
    /// (adotada).</param>
    /// <param name="applyEffects">Os efeitos do Siagro, sem gravar (podem recusar: nada foi pedido ao ERP ainda).</param>
    public static async Task RunAsync(IUnitOfWork db, IPurchaseInvoiceErpDocument erp, PurchaseInvoice invoice,
        string userName, bool skipErp, Func<Task> applyEffects, ILogger? logger)
    {
        var cancelledNow = false;
        // Antes da limpeza dos campos do SAP: é o número que a recusa mostra se a gravação falhar.
        var docNum = invoice.SapDocNum ?? invoice.SapDocEntry;
        await db.BeginTransactionAsync();
        try
        {
            await applyEffects();

            // As linhas antes do ERP: nenhuma leitura do Siagro sobra para depois do cancelamento.
            var lines = await db.Context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync();

            if (!skipErp)
            {
                await erp.CancelAsync(invoice, userName);
                cancelledNow = true;
            }

            PurchaseInvoiceSapLock.ClearSapDocument(invoice, lines);
            await db.SaveChangesAsync();
            await db.CommitAsync();
        }
        catch (Exception e)
        {
            try
            {
                await db.RollbackAsync();
            }
            catch (Exception rollback)
            {
                // A falha do rollback não esconde o erro original (nem a nota já cancelada).
                logger?.LogError(rollback, "Rollback do estorno/cancelamento do documento de entrada {Key} falhou.", invoice.Key);
            }

            if (!cancelledNow)
                throw;

            // A nota já está cancelada no ERP e o Siagro não gravou: rastro e aviso no documento; a mensagem de negócio diz
            // como concluir (a próxima tentativa encontra a nota já cancelada). O erro original vai ao log e ao pedido.
            // Commit AMBÍGUO (o banco gravou e o cliente recebeu erro): o documento já está Pendente/Cancelado sem a nota;
            // CancelNotSavedAsync relê e só grava o aviso se o documento ainda apontar a nota cancelada. O aviso que chegar a
            // ser gravado é limpo pela próxima ação bem-sucedida: Estornar/Cancelar (ClearSapDocument) ou a sincronização.
            await erp.CancelNotSavedAsync(invoice, e);
            throw new DefaultException(string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, docNum));
        }
    }
}
