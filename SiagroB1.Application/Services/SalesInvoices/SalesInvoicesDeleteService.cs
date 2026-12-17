using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.SalesInvoices;

public class SalesInvoicesDeleteService(
    IUnitOfWork db,
    ShipmentLoadsBalanceHookService loadHook,
    ILogger<SalesInvoicesDeleteService> logger,
    ISalesInvoiceErpDraft? erpDraft = null)
{
    public async Task<bool> ExecuteAsync(Guid key, string userName)
    {
        return await DeleteAsyncWithTransaction(key, userName, async entity =>
        {
            // GAC-1226 parte B: nota emitida pelo Siagro que já existe no SAP. Antes do teste de Pendente, para a
            // mensagem apontar o SAP.
            SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice(entity);

            if (entity.InvoiceStatus != InvoiceStatus.Pending)
                throw new ApplicationException($"Entity {nameof(entity)} with ID {entity.Key} is not pending.");

            SalesInvoiceNfeLock.EnsureDeletable(entity);
            await InvoiceSettledFinancialGuard.EnsureSalesHasNoSettlementAsync(db.Context, entity.Key, entity.InvoiceNumber);
            await StorageCustodyGuard.EnsureSalesHasNoLaterStepAsync(db.Context, entity.Key);
            await SalesInvoicesRefusalLink.EnsureNotInPendingRefusalAsync(db.Context, entity);
            await SalesInvoicesRefusalLink.EnsureNotInCompletedRefusalAsync(db.Context, entity);

            // GAC-1226: a origem devolvida voltaria a segurar uma NF do SAP já vinculada a outro documento.
            await SalesInvoicesReturnOriginRestoreService.EnsureOriginSapLinkFreeAsync(db.Context, entity);

            // GAC-1171: as FKs de SHIPMENT_LOAD_DISCHARGE_ITEMS (o rateio do ticket) para a nota e
            // para a linha da nota são NoAction, de propósito — o ticket de descarga é a evidência
            // física que libera o pagamento do frete e não pode ser levado embora junto com o
            // documento. Sem este guard o banco devolve erro 547, a transação rola atrás e o
            // usuário vê um 500 de corpo vazio. O ticket nasce em nota Confirmada, e o estorno da
            // confirmação a devolve a Pending: o caminho é real.
            // ⚠️ O InMemory dos testes não aplica FK: só o guard faz o caminho aparecer.
            if (await db.Context.ShipmentLoadsDischargesItems.AnyAsync(x => x.SalesInvoiceKey == entity.Key))
                throw new DefaultException(
                    "Este documento de saída tem ticket de descarga registrado na carga. " +
                    "Exclua o registro de descarga antes.");

            // GAC-1226: vínculo de cobertura fiscal (qualquer situação) nunca é apagado e a FK é Restrict — o documento
            // que já teve cobertura sai pelo cancelamento. Antes de qualquer remoção marcada.
            await FiscalCoverageDeleteGuard.EnsureDocumentDeletableAsync(db.Context, entity.Key);

            // Troca nota: quebra/sobra de descarga ATIVA lançada no contrato de compra a partir
            // deste item — o acerto do fornecedor ficaria órfão se a nota sumisse debaixo dele.
            if (await PurchaseDischargeGuards.HasActiveForInvoiceAsync(db.Context, entity.Key))
                throw new DefaultException(PurchaseDischargeGuards.InvoiceMessage);

            // Depois de TODAS as guardas: recusado o delete, nada fica marcado para remoção.
            // A FK de SALES_INVOICE_NFE_XMLS para o documento é NoAction no banco real: sem remover
            // os XMLs (da NF-e rejeitada) antes, o delete estoura 547 em produção. O InMemory dos
            // testes não aplica FK e não acusaria.
            db.Context.SalesInvoiceNfeXmls.RemoveRange(
                await db.Context.SalesInvoiceNfeXmls.Where(x => x.SalesInvoiceKey == entity.Key).ToListAsync());

            // Vínculo de CT-e (FK Restrict): o CT-e guarda a chave de acesso e perde só o vínculo, no mesmo SaveChanges.
            foreach (var link in await db.Context.PurchaseInvoiceTransportedDocuments
                         .Where(x => x.SalesInvoiceKey == entity.Key).ToListAsync())
                link.SalesInvoiceKey = null;

            await db.Context.Entry(entity).Collection(e => e.Items).LoadAsync();

            // Excluir um RETORNO tem o mesmo efeito do cancelamento sobre a origem: o
            // documento deixa de existir, então o status "Retornado" e o fechamento da
            // entrega que ele aplicou são desfeitos. No-op para documento normal.
            await SalesInvoicesReturnOriginRestoreService.ExecuteAsync(
                db.Context, entity, userName);

            if (entity.Items.Any())
                db.Context.SalesInvoicesItems.RemoveRange(entity.Items);

            await db.SaveChangesAsync();
        });
    }
    
    private async Task<bool> DeleteAsyncWithTransaction(Guid key, string userName, Func<SalesInvoice, Task>? preDeleteAction = null)
    {
        try
        {
            await db.BeginTransactionAsync();
            var entity = await db.Context.SalesInvoices
                .FirstOrDefaultAsync(x => x.Key == key);
            
            if (entity == null)
            {
                logger.LogWarning("Entity {Entity} with ID {Id} not found.", nameof(SalesContract), key);
                return false;
            }

            
            if (preDeleteAction != null)
                await preDeleteAction(entity);

            db.Context.SalesInvoices.Remove(entity);
            
            await db.SaveChangesAsync();

            // Saldo da carga, DEPOIS do flush do Remove. E ainda com excludedInvoiceKeys como
            // cinto de segurança: a nota removida só some do SumAsync depois do flush, e
            // depender só disso deixaria o resultado à mercê da ordem das operações.
            //
            // Aqui o discriminador tem de ser o ESCALAR ShipmentLoadKey: este serviço não faz
            // Include de SalesTransactions, então SalesInvoiceOriginResolver.Resolve navegaria
            // numa coleção não carregada.
            await loadHook.ApplyAsync(
                entity,
                ShipmentLoadMovementType.BillingDeleted,
                userName,
                $"Documento de saída {entity.InvoiceNumber} excluído.",
                excludedInvoiceKeys: [entity.Key]);

            await db.SaveChangesAsync();

            // Esboço da nota no SAP (GAC-1226 parte B): o documento Pendente normalmente já não tem (o estorno apagou);
            // defensivo, por último e antes do commit — falha do SAP desfaz a exclusão. A entidade já saiu do
            // contexto: limpar o SapDraftEntry nela não grava nada. Os pedidos em SAP_DOCUMENT_REQUESTS ficam como
            // histórico (sem FK de propósito).
            if (erpDraft is not null)
                await erpDraft.DeleteAsync(entity, userName);

            await db.CommitAsync();
            return true;
        }
        catch (Exception ex)
        {
            await db.RollbackAsync();
            logger.LogError(ex, "Error deleting entity {Entity} with ID {Id}", nameof(SalesContract), key);
            throw;
        }
    }
}