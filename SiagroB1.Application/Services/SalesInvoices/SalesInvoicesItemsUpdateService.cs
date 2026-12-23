using SiagroB1.Application.Services.Accounting;
using SiagroB1.Application.Services.StorageInvoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.SalesInvoices;

public class SalesInvoicesItemsUpdateService(
    IUnitOfWork db,
    IItemService itemService,
    ShipmentLoadsClosureHookService loadClosureHook,
    SalesInvoicesTaxApplyService taxApply,
    SalesInvoicesFiscalComplementApplier fiscalComplement,
    PurchaseDischargeTransactionsSyncService dischargeSync,
    ILogger<SalesInvoicesUpdateService> logger,
    FiscalStockPeriodGuard? periodGuard = null,
    AccountingAssignmentValidator? dimensionValidator = null,
    AccountingAssignmentDefaultsResolver? dimensionDefaults = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);
    public async Task<SalesInvoiceItem?> ExecuteAsync(Guid key, SalesInvoiceItem entity, string userName)
    {
        var existingEntity = await db.Context.SalesInvoicesItems
            .FirstOrDefaultAsync(tc => tc.Key == key) ?? throw new KeyNotFoundException("Entity not found.");

        // Complemento de ICMS (spec 2026-10-18 S6): caminho próprio, antes da conferência de entrega e dos recálculos —
        // a linha não se move, só Base/ICMS. Pelo documento GRAVADO: no PATCH a linha chega já mutada.
        var storedInvoiceKey = (Guid?)db.Context.Entry(existingEntity).OriginalValues[nameof(SalesInvoiceItem.SalesInvoiceKey)];
        // O tipo por projeção sem rastreio: carregar o cabeçalho rastreado em todo PATCH de linha (Normal, devolução,
        // SAPB1) o deixaria no identity map dos recálculos abaixo. Só o complemento precisa dele rastreado.
        var storedInvoiceType = await db.Context.SalesInvoices.AsNoTracking()
            .Where(x => x.Key == storedInvoiceKey)
            .Select(x => (SalesInvoiceType?)x.InvoiceType)
            .FirstOrDefaultAsync();

        // Complemento e devolução fiscal (GAC-1226 parte A): a linha não se edita, nem pela conferência de entrega.
        SalesInvoiceFiscalOnlyLock.EnsureEditable(storedInvoiceType);

        if (storedInvoiceType == SalesInvoiceType.IcmsComplement)
        {
            var parent = await db.Context.SalesInvoices.FirstAsync(x => x.Key == storedInvoiceKey);
            await UpdateIcmsComplementLineAsync(parent, existingEntity, entity);
            return existingEntity;
        }

        try
        {
            entity.ItemName = (await itemService.GetByIdAsync(entity.ItemCode))?.ItemName;

            // Frete, seguro, desconto e outras despesas da linha (spec 2026-10-05 §5).
            InvoiceLineChargeRules.Ensure(entity);
            CustomerOrderRules.Ensure(entity);

            // No PATCH a entidade chega JÁ rastreada e mutada — o controller a carrega e
            // aplica o Delta nela no MESMO DbContext, então o FirstOrDefault acima devolve
            // essa mesma instância (identity map) e comparar existingEntity com entity
            // compararia o objeto com ele mesmo, nunca acusando mudança. O "antes"
            // verdadeiro está no OriginalValues do rastreador, que serve aos dois caminhos
            // (PATCH aliasado e PUT com entidade desanexada).
            var original = db.Context.Entry(existingEntity).OriginalValues;

            var deliveryChanged =
                (decimal)original[nameof(SalesInvoiceItem.DeliveredQuantity)]! != entity.DeliveredQuantity ||
                (decimal)original[nameof(SalesInvoiceItem.QuantityLoss)]! != entity.QuantityLoss ||
                (SalesInvoiceDeliveryStatus)original[nameof(SalesInvoiceItem.DeliveryStatus)]! != entity.DeliveryStatus;

            // O entregue digitado já vem sem o que voltou antes: fotografa o devolvido quando o peso muda ou quando a
            // entrega é encerrada. Mexer só no desconto não muda o que o peso significa. Do servidor, nunca do corpo.
            var returnedAtDelivery = (decimal)original[nameof(SalesInvoiceItem.ReturnedQuantityAtDelivery)]!;
            if ((decimal)original[nameof(SalesInvoiceItem.DeliveredQuantity)]! != entity.DeliveredQuantity ||
                (entity.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed &&
                 (SalesInvoiceDeliveryStatus)original[nameof(SalesInvoiceItem.DeliveryStatus)]! != SalesInvoiceDeliveryStatus.Closed))
                returnedAtDelivery = (decimal)original[nameof(SalesInvoiceItem.ReturnedQuantity)]!;

            // Encerrar com líquido zerado/negativo faria o fator efetivo virar 0 ou negativo
            // e devolver todo o volume ao contrato. Só barra quando a entrega está sendo
            // mexida: linha Closed legada com líquido <= 0 segue editável nos demais campos.
            if (deliveryChanged &&
                entity.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed &&
                entity.DeliveredQuantity - entity.QuantityLoss <= 0)
                throw new DefaultException(
                    "Não é possível encerrar a entrega com peso líquido zerado ou negativo. " +
                    "Informe a quantidade entregue e o desconto antes de encerrar.");

            // GAC-1226 §7.2: a NF antecipada da carga ainda não expedida não tem o que conferir.
            if (deliveryChanged)
                await EnsureLoadShippedAsync(storedInvoiceKey);

            // Troca nota: as travas do contrato de compra (encerrado, sobra acima do saldo) rodam
            // AQUI, antes de qualquer gravação — recusar depois deixaria a conferência encerrada
            // sem o acerto do fornecedor.
            // GAC-1226 §7.5: na carga com NF antecipada a base da quebra é o expedido que cabe à linha, não a NF.
            var dischargeBase = entity.Quantity - returnedAtDelivery;
            if (deliveryChanged && entity.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed && storedInvoiceKey is { } invoiceKey)
                dischargeBase = await ShipmentLoadShippedShare.PurchaseLossBaseAsync(db.Context, invoiceKey, key, dischargeBase);

            var dischargePlan = deliveryChanged
                ? await dischargeSync.PrepareAsync(
                    key, entity.DeliveryStatus, dischargeBase, entity.DeliveredQuantity, entity.QuantityLoss)
                : null;

            // Quantidade ou "movimenta estoque" de linha que conta no estoque fiscal, em documento confirmado/retornado:
            // mês fechado recusa (antes da transação).
            var originalMoves = (bool)original[nameof(SalesInvoiceItem.MovesFiscalInventory)]!;
            if ((originalMoves || entity.MovesFiscalInventory) &&
                ((decimal?)original[nameof(SalesInvoiceItem.Quantity)] != entity.Quantity ||
                 originalMoves != entity.MovesFiscalInventory))
            {
                var parent = await db.Context.SalesInvoices.AsNoTracking()
                    .Where(i => i.Key == storedInvoiceKey)
                    .Select(i => new { i.InvoiceStatus, i.BranchCode, i.InvoiceDate })
                    .FirstOrDefaultAsync();
                if (parent is not null && FiscalStockPeriodGuard.IsBookable(parent.InvoiceStatus))
                    await _periodGuard.EnsureOpenIfDatedAsync(parent.BranchCode, parent.InvoiceDate);
            }

            // Daqui em diante tudo é uma coisa só: conferência, recálculos da venda e acerto da compra.
            await db.BeginTransactionAsync();

            // Log e carimbo ANTES do SaveChanges, mas montados a partir do OriginalValues:
            // depois do SetValues o "de" já teria sido sobrescrito. Nada disso chega ao banco
            // se o guard acima tiver estourado.
            var logs = deliveryChanged ? BuildDeliveryLogs(existingEntity, entity, original, userName) : [];

            // Numeração do item na NF-e é do servidor: só a emissão a grava.
            var storedNfeItemNumber = (int?)original[nameof(SalesInvoiceItem.NfeItemNumber)];

            // O "antes" das dimensões, do rastreador: no PATCH a entidade já chega mutada.
            var previousDims = AccountingAssignmentSnapshot.FromOriginal(n => original[n]);

            db.Context.Entry(existingEntity).CurrentValues.SetValues(entity);
            existingEntity.NfeItemNumber = storedNfeItemNumber;
            existingEntity.ReturnedQuantityAtDelivery = returnedAtDelivery;

            // Dimensões gerenciais: padrões só em linha de nota ainda pendente (a conferência de entrega usa este serviço
            // em nota confirmada e não pode preencher dimensão por baixo); validação só do que mudou.
            var dimHeader = await db.Context.SalesInvoices.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == existingEntity.SalesInvoiceKey);
            await AccountingAssignmentWiring.ApplyAsync(dimensionDefaults, dimensionValidator, existingEntity, dimHeader,
                dimHeader?.CardCode, previousDims,
                applyDefaults: dimHeader?.InvoiceStatus is null or InvoiceStatus.Pending,
                documentDate: dimHeader?.InvoiceDate, itemCode: existingEntity.ItemCode);

            var stored = await db.Context.SalesInvoices.AsNoTracking()
                .Where(i => i.Key == existingEntity.SalesInvoiceKey)
                .Select(i => new { i.NfeStatus, i.InvoiceStatus, i.InvoiceType, i.BranchCode, i.SapDocEntry, i.ShipmentLoadKey, i.TaxDocumentKind, i.IsNfeReturn, i.NfeStatusReason })
                .FirstOrDefaultAsync();
            var confirmedFrozen = stored is not null && SalesInvoiceNfeLock.IsConfirmedFrozen(
                stored.InvoiceStatus, stored.InvoiceType, await taxApply.IsNfeFlowActiveAsync(
                    stored.BranchCode, stored.ShipmentLoadKey, stored.InvoiceType, stored.TaxDocumentKind, stored.IsNfeReturn),
                    stored.IsNfeReturn);
            SalesInvoiceNfeLock.EnsureItemEditable(
                stored?.NfeStatus ?? NfeStatus.None, db.Context.Entry(existingEntity), confirmedFrozen,
                sapLinked: stored?.SapDocEntry is not null,
                siagroCancellationRequested: stored is not null
                                             && SalesInvoiceNfeLock.IsSiagroCancellationRequested(stored.SapDocEntry, stored.NfeStatusReason));

            await ApplyTaxLockAsync(existingEntity);

            // Spec 2026-10-19 parte 3: preço/quantidade da linha de documento que fatura a fatura de armazenagem.
            await StorageInvoiceBillingGuardService.EnsureCanBillAsync(db.Context, existingEntity.SalesInvoiceKey);

            if (deliveryChanged)
            {
                // Depois do SetValues: os carimbos não vêm no corpo do PATCH, e o SetValues
                // sobrescreveria com o nulo da entidade recebida no caminho PUT.
                existingEntity.UpdatedAt = DateTime.Now;
                existingEntity.UpdatedBy = userName;
                db.Context.SalesInvoicesChangeLogs.AddRange(logs);
            }

            await db.SaveChangesAsync();

            // Numa devolução o peso do cabeçalho é a soma das linhas — quem devolve saldo ao
            // contrato é a Quantity do item, e deixar os dois números seguirem caminhos
            // separados foi o que fez uma devolução de 20 estornar 30. Depois do flush: a soma
            // agrega no SERVIDOR e leria a quantidade anterior.
            await SalesInvoicesReturnWeightService.RecalculateAsync(
                db.Context, existingEntity.SalesInvoiceKey);

            await db.SaveChangesAsync();

            // Entrega/quebra mudou → o fator efetivo do item mudou; recalcula os contratos
            // com alocação neste item no ledger (inclui destinos de realocação).
            if (deliveryChanged)
            {
                await SalesContractsRecalculateBalanceService.RecalculateForItemsAsync(
                    db.Context, [key]);
                await db.SaveChangesAsync();

                // A liberação de entrega segue a MESMA regra do contrato, então precisa do
                // mesmo gatilho. Depois do flush acima: a titularidade da diferença é
                // reeleita em memória lá, e a projeção SQL daqui leria a flag antiga.
                await SalesShipmentReleasesRecalculateShippedService.RecalculateForItemsAsync(
                    db.Context, [key]);
                await db.SaveChangesAsync();

                if (dischargePlan is { IsEmpty: false })
                    await dischargeSync.ApplyAsync(dischargePlan, userName);

                // GAC-1171 (melhorias): encerrar ou estornar a entrega muda a situação da carga
                // (Faturada/Descarregada ↔ Concluída). Depois dos flushes acima, embora a regra
                // já leia o estado rastreado: manter o gancho no fim deixa a ordem igual à dos
                // outros recálculos.
                await RecalculateShipmentLoadAsync(existingEntity, userName);
                await db.SaveChangesAsync();
            }

            await db.CommitAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.RollbackAsync();
            logger.Log(LogLevel.Error, "Failed to update entity.");
            throw new DefaultException("Error updating entity due to concurrency issues.");
        }
        catch
        {
            await db.RollbackAsync();
            throw;
        }

        return entity;
    }

    /// <summary>Conferência de entrega em documento de carga "Faturada antecipada": recusada até haver romaneio.</summary>
    private async Task EnsureLoadShippedAsync(Guid? invoiceKey)
    {
        var load = await db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.Key == invoiceKey && i.ShipmentLoad != null)
            .Select(i => new { i.ShipmentLoad!.Code, i.ShipmentLoad.Status })
            .FirstOrDefaultAsync();

        if (load?.Status == ShipmentLoadStatus.AdvanceInvoiced)
            throw new DefaultException(ShipmentLoadAdvanceBilling.NotShippedMessage(load.Code));
    }

    /// <summary>
    /// Linha do complemento de ICMS: tudo volta ao gravado — produto, quantidade, preço, natureza, valores da linha, vínculo
    /// com a original, contrato e tributos —, exceto Base ICMS e ICMS, e só enquanto o documento está Pendente sem NF-e
    /// emitida ou em processamento; aí o motor recalcula e o aplicador repõe o informado. Restaura em vez de recusar: o
    /// PATCH da tela reenvia a linha inteira.
    /// </summary>
    private async Task UpdateIcmsComplementLineAsync(SalesInvoice invoice, SalesInvoiceItem existing, SalesInvoiceItem incoming)
    {
        // Antes da restauração: no PATCH, incoming É a instância rastreada.
        var (typedBase, typedValue) = (incoming.IcmsBase, incoming.IcmsValue);

        var entry = db.Context.Entry(existing);
        entry.CurrentValues.SetValues(entry.OriginalValues.Clone());

        var editable = invoice.InvoiceStatus is null or InvoiceStatus.Pending
                       && invoice.NfeStatus is not NfeStatus.Processing
                       && !NfeLockRules.IsFrozen(invoice.NfeStatus);
        if (editable)
        {
            existing.IcmsBase = typedBase;
            existing.IcmsValue = typedValue;
            await taxApply.ApplyAsync(invoice, [existing]);
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Trava da tributação STANDALONE. Pendente: o cálculo sobrescreve o que veio no corpo (o
    /// PATCH reenvia a entidade inteira, então recusar quebraria a tela). Já confirmado (a
    /// Conferência de entregas usa este mesmo serviço): os campos travados voltam ao gravado.
    /// Regra inativa: nada muda — é o caminho da Yokotobi e da MH Agro.
    /// </summary>
    private async Task ApplyTaxLockAsync(SalesInvoiceItem item)
    {
        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == item.SalesInvoiceKey);

        if (invoice is null || !await taxApply.IsActiveForAsync(invoice))
            return;

        // Pendente com NF-e autorizada (a confirmação falhou ou foi estornada) ou cancelada (o cancelamento
        // local falhou): o que foi ao XML não se recalcula — um recálculo com alíquota ou natureza novas
        // descolaria a linha da nota.
        if (invoice.InvoiceStatus is null or InvoiceStatus.Pending && !NfeLockRules.IsFrozen(invoice.NfeStatus))
        {
            if (SalesInvoicesTaxApplyService.IsOwnNfeReturn(invoice))
            {
                SalesInvoiceNfeReturnLock.RestoreLine(db.Context.Entry(item));
                // Revalida com o preço/produto que a trava restaurou: o Ensure do início viu os valores do corpo.
                InvoiceLineChargeRules.Ensure(item);

                if (item.Quantity <= 0)
                    throw new DefaultException($"Item {item.ItemCode}: informe a quantidade a devolver.");

                await SalesInvoiceNfeReturnBalance.EnsureWithinAsync(db.Context, invoice, [item]);
            }

            // Complemento fiscal do contrato (spec 2026-10-07 §4.2): aqui, e não antes do SetValues, porque só o ramo
            // que recalcula pode trocar a natureza — o PATCH reenvia a linha inteira, então a natureza do corpo volta
            // à do complemento antes do imposto. No ramo travado abaixo a linha já foi ao XML/confirmação e fica como
            // está gravada. No-op fora da regra, em devolução e em linha sem contrato.
            await fiscalComplement.ApplyToLineAsync(invoice, item);
            await taxApply.ApplyAsync(invoice, [item]);
            return;
        }

        TaxSnapshot.RestoreLocked(db.Context.Entry(item));
    }

    /// <summary>
    /// Recalcula a situação da carga da nota do item pelo <see cref="ShipmentLoadsClosureHookService"/>,
    /// que também registra no log da carga quem causou a mudança: a transição Concluída vem de um
    /// ato do conferente. No-op para item sem nota ou nota sem carga (legada ou avulsa).
    /// </summary>
    private async Task RecalculateShipmentLoadAsync(SalesInvoiceItem item, string userName)
    {
        if (item.SalesInvoiceKey is not { } invoiceKey)
            return;

        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(x => x.Key == invoiceKey);
        if (invoice is null)
            return;

        await loadClosureHook.ApplyAsync(invoice, userName);
    }

    /// <summary>
    /// Uma linha de log por campo da conferência que realmente mudou. O "de" sai do
    /// <paramref name="original"/> (no PATCH a entidade chega rastreada e mutada, então o
    /// valor anterior só existe no rastreador) e os dois lados são formatados aqui, para
    /// "de" e "para" ficarem comparáveis mesmo que a máscara da tela mude depois.
    /// </summary>
    private static List<SalesInvoiceChangeLog> BuildDeliveryLogs(
        SalesInvoiceItem existingEntity,
        SalesInvoiceItem entity,
        PropertyValues original,
        string userName)
    {
        var logs = new List<SalesInvoiceChangeLog>();

        void Add(string field, string oldValue, string newValue)
        {
            if (oldValue == newValue) return;

            logs.Add(new SalesInvoiceChangeLog
            {
                SalesInvoiceKey = existingEntity.SalesInvoiceKey,
                SalesInvoiceItemKey = existingEntity.Key,
                ChangedBy = userName,
                Field = field,
                OldValue = oldValue,
                NewValue = newValue,
            });
        }

        Add(ContractChangeLogFields.DeliveredQuantity,
            ContractChangeLogFields.DescribeQuantity(
                (decimal)original[nameof(SalesInvoiceItem.DeliveredQuantity)]!),
            ContractChangeLogFields.DescribeQuantity(entity.DeliveredQuantity));

        Add(ContractChangeLogFields.QuantityLoss,
            ContractChangeLogFields.DescribeQuantity(
                (decimal)original[nameof(SalesInvoiceItem.QuantityLoss)]!),
            ContractChangeLogFields.DescribeQuantity(entity.QuantityLoss));

        Add(ContractChangeLogFields.DeliveryStatus,
            ContractChangeLogFields.DescribeDeliveryStatus(
                (SalesInvoiceDeliveryStatus)original[nameof(SalesInvoiceItem.DeliveryStatus)]!),
            ContractChangeLogFields.DescribeDeliveryStatus(entity.DeliveryStatus));

        return logs;
    }
}
