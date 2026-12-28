using SiagroB1.Application.Services.Accounting;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Altera uma linha do documento de entrada — inclusive a AMARRAÇÃO com a nota de origem, que é o
/// que a grade edita depois de importar o XML.
///
/// A guarda de status é a do documento PAI, e é lida da linha existente e não da entrante: um
/// PATCH parcial não traz <c>PurchaseInvoiceKey</c>.
/// </summary>
public class PurchaseInvoicesItemsUpdateService(
    IUnitOfWork db,
    IItemService itemService,
    PurchaseInvoicesTaxApplyService taxApply,
    AccountingAssignmentValidator? dimensionValidator = null,
    AccountingAssignmentDefaultsResolver? dimensionDefaults = null,
    PurchaseFutureDeliveryRules? futureDelivery = null)
{
    public async Task ExecuteAsync(Guid key, PurchaseInvoiceItem entity, string userName)
    {
        var existing = await db.Context.PurchaseInvoicesItems
                           .FirstOrDefaultAsync(x => x.Key == key)
                       ?? throw new NotFoundException("Linha do documento de entrada não encontrada.");

        await PurchaseInvoiceLineGuard.EnsureParentIsPendingAsync(db, existing.PurchaseInvoiceKey);

        // GAC-1226 fatia 4 (spec §6.6): contra-nota com nota no SAP não tem a linha editada no Siagro.
        PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap(
            await db.Context.PurchaseInvoices.AsNoTracking().FirstAsync(x => x.Key == existing.PurchaseInvoiceKey));

        // Frete, seguro, desconto e outras despesas da linha (spec 2026-10-05 §5): antes de qualquer cópia.
        InvoiceLineChargeRules.Ensure(entity);

        // É por AQUI que a grade do Edit troca o produto: ela faz PATCH na LINHA
        // (`PurchaseInvoicesItems({key})`), não no cabeçalho, então o SyncItems do
        // PurchaseInvoicesUpdateService nunca vê essa alteração.
        //
        // Capturado ANTES da atribuição, e comparando com o EXISTENTE: o value help grava a
        // descrição com group ID null, então o PATCH chega só com `ItemCode` e a descrição que
        // sobra no `entity` é a do produto ANTERIOR. Sem isto a linha ficava com o código de um
        // produto e o nome de outro — verificado no navegador.
        //
        // Comparar `existing` com `entity` só é válido porque o GetService é AsNoTracking: se
        // viesse rastreado seriam O MESMO objeto e a comparação daria sempre falso.
        var itemCodeChanged = existing.ItemCode != entity.ItemCode;

        // Linha sem contrato (caso comum: insumo, serviço, frete) não precisa do CardCode do pai —
        // pula a query e a chamada ao guard.
        // Linha do complemento próprio: a regra do complemento valida o contrato (C10 no herdado; guarda no escolhido).
        if (entity.PurchaseContractKey is not null && entity.ComplementedItemKey is null)
        {
            var cardCode = await db.Context.PurchaseInvoices
                .Where(x => x.Key == existing.PurchaseInvoiceKey)
                .Select(x => x.CardCode)
                .FirstAsync();

            await PurchaseInvoiceLineGuard.EnsureContractIsCompatibleAsync(
                db, entity.PurchaseContractKey, entity.ItemCode, cardCode);
        }

        // O "antes" das dimensões, do rastreador (vale para a entidade solta e para a já rastreada).
        var previousDims = AccountingAssignmentSnapshot.FromOriginal(n => db.Context.Entry(existing).OriginalValues[n]);

        existing.ItemCode = entity.ItemCode;
        var parent = await db.Context.PurchaseInvoices.AsNoTracking().FirstAsync(x => x.Key == existing.PurchaseInvoiceKey);
        existing.ItemName = await PurchaseInvoiceLineGuard.ResolveItemNameAsync(
            itemService, entity.ItemCode, entity.ItemName, itemCodeChanged,
            otherPurchase: await taxApply.IsOtherPurchaseLineAsync(parent, entity));
        existing.Quantity = entity.Quantity;
        existing.UnitPrice = entity.UnitPrice;
        existing.UnitOfMeasureCode = entity.UnitOfMeasureCode;
        existing.SalesInvoiceItemKey = entity.SalesInvoiceItemKey;
        existing.PurchaseInvoiceItemOriginKey = entity.PurchaseInvoiceItemOriginKey;
        existing.PurchaseContractKey = entity.PurchaseContractKey;
        var usageChanged = existing.UsageCode != entity.UsageCode;
        existing.UsageCode = entity.UsageCode;
        await taxApply.ResolveUsageNameAsync(existing, usageChanged);
        existing.FreightValue = entity.FreightValue;
        existing.InsuranceValue = entity.InsuranceValue;
        existing.DiscountValue = entity.DiscountValue;
        existing.OtherExpensesValue = entity.OtherExpensesValue;
        existing.ComplementAmount = entity.ComplementAmount;
        existing.ComplementedItemKey = entity.ComplementedItemKey;
        // Complemento de ICMS (spec 2026-10-17 D4): base e valor são informados; nos demais o motor calcula.
        if (parent.InvoiceType == PurchaseInvoiceType.IcmsComplement)
        {
            existing.IcmsBase = entity.IcmsBase;
            existing.IcmsValue = entity.IcmsValue;
        }

        // Tributos pela natureza (no-op com a regra inativa, documento de terceiro ou confirmado).
        var invoice = await db.Context.PurchaseInvoices.FirstAsync(x => x.Key == existing.PurchaseInvoiceKey);

        // Dimensões gerenciais: copiadas do corpo, completadas pelos padrões e validadas só no que mudou.
        AccountingAssignmentSnapshot.Copy(entity, existing);
        await AccountingAssignmentWiring.ApplyAsync(dimensionDefaults, dimensionValidator, existing, invoice,
            invoice.CardCode, previousDims, documentDate: invoice.PostingDate ?? invoice.IssueDate, itemCode: existing.ItemCode);

        // Retorno de depósito: a linha editada substitui a versão gravada na conta (spec 2026-10-10 §3.3).
        var others = await db.Context.PurchaseInvoicesItems.AsNoTracking()
            .Where(x => x.PurchaseInvoiceKey == existing.PurchaseInvoiceKey && x.Key != existing.Key).ToListAsync();
        // A natureza decide se a linha exige ou recusa o contrato, sobre as linhas finais (spec 2026-10-17 §1).
        await taxApply.EnsureUsageContractRuleAsync(invoice, [.. others, existing]);
        // Ordem da grade: a da carga, com a linha editada no lugar dela.
        var inGridOrder = await db.Context.PurchaseInvoicesItems.AsNoTracking()
            .Where(x => x.PurchaseInvoiceKey == existing.PurchaseInvoiceKey).Select(x => x.Key).ToListAsync();
        PurchaseInvoiceLineGuard.EnsureUnitOfMeasure(invoice, [.. inGridOrder.Select(k => k == existing.Key ? existing : others.First(o => o.Key == k))]);
        await taxApply.EnsureComplementAsync(invoice, [.. others, existing]);
        await StorageDepositReturnGuard.EnsureAsync(db.Context, invoice.CardCode, existing.PurchaseInvoiceKey, [.. others, existing]);
        await StorageCustodyGuard.EnsurePurchaseAsync(db.Context, invoice, [.. others, existing]);

        // Entrega futura (GAC-1226 parte B): a grade grava por aqui, e a linha de origem é do sistema.
        if (futureDelivery is not null)
            await futureDelivery.ApplyOnSaveAsync(invoice, [existing], others);

        // Travas da NF-e: devolução de compra só muda a quantidade e os quatro valores; emitido/em processamento trava a linha.
        var entry = db.Context.Entry(existing);
        // O código de imposto do SAP (GAC-1226 fatia 3) é do servidor.
        PurchaseInvoiceSapLock.RestoreSapLineFields(entry);
        if (invoice.IsNfeReturn)
        {
            PurchaseInvoiceNfeLock.RestoreReturnLine(entry);
            // Revalida com o preço/produto que a trava restaurou: o Ensure do início viu os valores do corpo.
            InvoiceLineChargeRules.Ensure(existing);
        }

        // Contra-nota: a linha é a da escrituração (spec 2026-10-10 §7) — a grade faz PATCH aqui, não no cabeçalho.
        if (invoice.ProducerInvoiceKey is not null)
        {
            PurchaseInvoiceNfeLock.RestoreCounterNoteLine(entry);
            InvoiceLineChargeRules.Ensure(existing);
        }
        PurchaseInvoiceNfeLock.EnsureItemEditable(invoice.NfeStatus, entry);

        if (invoice.IsNfeReturn)
        {
            if (existing.Quantity <= 0)
                throw new DefaultException($"Item {existing.ItemCode}: informe a quantidade a devolver.");

            await PurchaseInvoiceNfeReturnBalance.EnsureWithinAsync(db.Context, invoice, [existing]);
        }

        // CT-e: as regras do documento valem também pela rota de itens.
        if (PurchaseInvoiceCteRules.IsCte(invoice))
            await PurchaseInvoiceCteRules.EnsureAsync(db.Context, invoice, [.. others, existing]);

        await taxApply.ApplyAsync(invoice, [existing]);

        // Valor declarado do terceiro Normal: a soma das linhas, como na emissão própria (o da tela não vale).
        if (PurchaseInvoiceDeclaredTotal.AppliesTo(invoice) && await taxApply.IsBranchActiveAsync(invoice.BranchCode))
            await PurchaseInvoiceDeclaredTotal.ApplyAsync(db, invoice, existing.Key, existing);

        // Retenções de serviço (spec 2026-10-17 §2): a base muda com a linha editada.
        await taxApply.ApplyWithholdingsAsync(invoice, [.. others, existing]);
        await taxApply.ApplyDifalAsync(invoice, [.. others, existing]);

        await db.SaveChangesAsync();
    }
}
