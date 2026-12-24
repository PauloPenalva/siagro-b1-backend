using SiagroB1.Application.Services.StorageInvoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Infra.Queries;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Services.SalesInvoices;

public class SalesInvoicesCancelService(
    IUnitOfWork db,
    SalesShipmentReleasesRecalculateShippedService recalcShipped,
    SalesContractsAllocationDeleteForInvoiceService allocationDelete,
    ShipmentLoadsBalanceHookService loadHook,
    ILogger<SalesInvoicesCancelService> logger,
    ShipmentLoadRefusalCompleteService? refusalComplete = null,
    FinancialDocumentsSalesFirmSyncService? salesFirmSync = null,
    FinancialDocumentsSalesNoContractService? salesNoContract = null,
    FiscalStockPeriodGuard? periodGuard = null,
    SiagroB1.Application.Services.Accounting.Postings.IAccountingPostingService? accounting = null,
    ShipmentLoadRefusalReopenService? refusalReopen = null,
    ISalesInvoiceErpDraft? erpDraft = null,
    TimeProvider? clock = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    public const string InformedNoteMessage = "Remova a nota informada antes de cancelar a devolução.";

    /// <summary>GAC-1226 parte B: a devolução do cliente (fiscal, com a NF do cliente) se cancela no SAP, não aqui.</summary>
    public const string CustomerReturnCancelMessage =
        "A devolução do cliente se cancela no SAP: cancele a nota de crédito lá e o Siagro acompanha pela sincronização.";

    public Task ExecuteAsync(Guid key, string userName) => CancelAsync(key, userName, afterNfe: false);

    /// <summary>Fase 2 do cancelamento da NF-e: a SEFAZ já cancelou; a trava da NF-e não se aplica.</summary>
    public virtual Task CancelAfterNfeAsync(Guid key, string userName) => CancelAsync(key, userName, afterNfe: true);

    /// <summary>Cancelamento da devolução pendente pela recusa de carga (spec 2026-10-09 §5.4), na transação dela.</summary>
    public Task CancelForRefusalAsync(Guid key, string userName) =>
        CancelAsync(key, userName, afterNfe: false, CommitMode.Deferred, fromRefusal: true);

    public const string NotSapCancelledCreditMemoMessage =
        "Este documento não é a devolução da nota de crédito cancelada no SAP.";

    /// <summary>
    /// GAC-1226 §7.4: a nota de crédito <paramref name="creditMemoDocEntry"/> da devolução foi cancelada no SAP
    /// (<c>ORIN.CANCELED = 'Y'</c>, lido pela sincronização). Entrada própria e estreita da sincronização, pelo mesmo
    /// caminho do "Cancelar" da devolução com a nota pendente (reabertura da recusa; substituta quando o físico já
    /// andou, com esboço próprio em SAPB1). Só ela passa pela trava da nota no SAP — a nota de crédito não existe mais — e
    /// pela da nota informada: a nota do cliente era essa nota de crédito, e os campos dela saem junto com o cancelamento.
    /// NF-e própria em processamento, autorizada ou já cancelada não entra aqui (é o cancelamento pós-NF-e).
    /// <c>internal</c>: só a sincronização (mesmo assembly) a chama; nenhum controller a alcança.
    /// </summary>
    internal Task CancelForSapCancelledCreditMemoAsync(Guid key, int creditMemoDocEntry, string userName) =>
        CancelAsync(key, userName, afterNfe: false, sapCancelledCreditMemo: creditMemoDocEntry, sapNoteCancelled: true);

    /// <summary>
    /// GAC-1226 §8: a sincronização acompanha a nota do vínculo antigo cancelada no SAP (<c>OINV.CANCELED = 'Y'</c>). O
    /// mesmo cancelamento do <see cref="ExecuteAsync"/>, e com a cobertura fiscal ligada a carga recebe o aviso na mesma
    /// gravação. <c>internal</c>: só a sincronização a chama.
    /// </summary>
    internal Task CancelForSapCancelledNoteAsync(Guid key, string userName) =>
        CancelAsync(key, userName, afterNfe: false, sapNoteCancelled: true);

    /// <summary>O <see cref="CancelAfterNfeAsync"/> da nota emitida pelo Siagro cancelada no SAP, com o aviso da carga.</summary>
    internal Task CancelAfterSapNoteCancelledAsync(Guid key, string userName) =>
        CancelAsync(key, userName, afterNfe: true, sapNoteCancelled: true);

    /// <summary>Cancelamento pelo "Desvincular NFs do SAP" (GAC-1226), na transação de quem chama.</summary>
    public Task CancelForUnlinkAsync(Guid key, string userName) =>
        CancelAsync(key, userName, afterNfe: false, CommitMode.Deferred,
            divergenceVoidReason: SalesInvoiceDivergenceRules.UnlinkedReason);

    /// <summary>Ensaio antes de falar com a SEFAZ: só as regras de negócio, nada é alterado.</summary>
    /// <param name="sapIssuedCancellation">GAC-1226: o cancelamento pelo Siagro em SAPB1 (pedido ao TaxPlus, depois a
    /// nota no SAP) é o único caminho que cancela documento com nota no SAP; ele passa sem a trava
    /// <see cref="SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice"/> e com as mesmas regras de negócio.</param>
    public async Task EnsureCanCancelAsync(Guid key, bool sapIssuedCancellation = false)
    {
        var invoice = await db.Context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");

        // A devolução do cliente só se cancela no SAP, também pelo cancelamento do TaxPlus (que a recusa antes).
        EnsureNotCustomerReturn(invoice);

        // GAC-1226 parte B: nota emitida pelo Siagro que já existe no SAP não se cancela pelo Siagro (nem a NF-e) — a
        // não ser pelo cancelamento pelo TaxPlus.
        if (!sapIssuedCancellation)
            SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice(invoice);

        await EnsureBusinessRulesAsync(invoice);

        // O cancelamento da NF-e desfaz a recusa concluída: o ensaio recusa aqui o que não pode ser desfeito.
        if (refusalReopen is not null)
            await refusalReopen.EnsureCanReopenAsync(invoice);
        else
            await SalesInvoicesRefusalLink.EnsureNotInCompletedRefusalAsync(db.Context, invoice);
    }

    private async Task CancelAsync(Guid key, string userName, bool afterNfe,
        CommitMode commitMode = CommitMode.Auto, bool fromRefusal = false,
        string divergenceVoidReason = SalesInvoiceDivergenceRules.CancelledReason, int? sapCancelledCreditMemo = null,
        bool sapNoteCancelled = false)
    {
        var existingInvoice = await db.Context.SalesInvoices
                                  .Include(e => e.SalesTransactions)
                                  .FirstOrDefaultAsync(x => x.Key == key) ??
                                    throw new KeyNotFoundException($"Key {key} not found");

        if (existingInvoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento já está cancelado.");

        if (afterNfe)
        {
            if (existingInvoice.NfeStatus != NfeStatus.Cancelled)
                throw new DefaultException("A NF-e deste documento não está cancelada na SEFAZ.");
        }
        else if (sapCancelledCreditMemo is { } creditMemo)
        {
            // Só a devolução marcada cuja nota adotada é exatamente a nota de crédito cancelada no SAP — a física ou a
            // fiscal (GAC-1226 parte A).
            if (!existingInvoice.InvoiceType.IsReturnDocument() || !existingInvoice.IsNfeReturn
                || existingInvoice.SapDraftEntry is null || existingInvoice.SapDocEntry != creditMemo)
                throw new DefaultException(NotSapCancelledCreditMemoMessage);

            // NF-e própria em processamento/autorizada/cancelada: o cancelamento pós-NF-e, não este.
            SalesInvoiceNfeLock.EnsureCancellable(existingInvoice);
        }
        else
        {
            // GAC-1226 parte B: a devolução do cliente (fiscal, com a NF do cliente) se cancela no SAP; o texto próprio vem
            // antes da trava genérica da nota no SAP. A devolução física com a nota informada segue com o texto de antes.
            EnsureNotCustomerReturn(existingInvoice);

            // GAC-1226 parte B: com a nota já criada no SAP, só a sincronização (afterNfe) cancela o documento.
            SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice(existingInvoice);
            SalesInvoiceNfeLock.EnsureCancellable(existingInvoice);

            // GAC-1226 (spec §6.5): devolução com a nota do cliente informada — a nota sai primeiro (Remover nota
            // informada), depois o documento. Vale para toda devolução marcada para nota, da recusa ou do "Devolver".
            if (existingInvoice.IsNfeReturn && existingInvoice.TaxDocumentIssuedByThirdParty)
                throw new DefaultException(InformedNoteMessage);
        }

        // Diferido (recusa de carga, desvincular NFs do SAP): a transação é de outro e este cancelamento não fala com
        // o SAP. Documento com esboço sai pelo próprio cancelamento, que apaga o esboço antes do commit.
        if (commitMode != CommitMode.Auto && existingInvoice.SapDraftEntry is not null)
            throw new DefaultException(
                $"O documento {existingInvoice.InvoiceNumber} tem esboço de nota no SAP: cancele-o sozinho, pelo próprio documento, antes.");

        await EnsureBusinessRulesAsync(existingInvoice);

        // GAC-1226: a origem devolvida voltaria a segurar uma NF do SAP já vinculada a outro documento.
        await SalesInvoicesReturnOriginRestoreService.EnsureOriginSapLinkFreeAsync(db.Context, existingInvoice);

        // Pós-SEFAZ (2b) passa: a NF-e já foi cancelada e o documento precisa acompanhar (Review Focus 3).
        if (!afterNfe && !fromRefusal)
            await SalesInvoicesRefusalLink.EnsureNotInPendingRefusalAsync(db.Context, existingInvoice);

        // A recusa concluída se desfaz pela reabertura, dentro da transação abaixo, em dois casos: o cancelamento da NF-e
        // (afterNfe) e — GAC-1226 §6.5 — o "Cancelar" da devolução Confirmada com a nota pendente (sem nota, NF-e
        // rejeitada ou denegada), que não tem NF-e a cancelar. Por qualquer outro caminho o cancelamento é barrado.
        // A nota de crédito cancelada no SAP deixa a devolução sem nota (nota pendente, ou a do cliente que era essa nota de
        // crédito): mesmo caminho do "Cancelar" da nota pendente.
        var reopensRefusal = refusalReopen is not null &&
                             (afterNfe || (!fromRefusal && commitMode == CommitMode.Auto &&
                                           (sapCancelledCreditMemo is not null
                                            || SalesReturnTaxDocument.IsPending(existingInvoice))));
        if (!fromRefusal && !reopensRefusal)
            await SalesInvoicesRefusalLink.EnsureNotInCompletedRefusalAsync(db.Context, existingInvoice);

        // Antes de qualquer mudança: a nota do cliente informada sai junto com a nota de crédito cancelada.
        var noteNumber = SapNoteCancellation.NoteNumber(existingInvoice);
        // Nota morta no SAP já marcada (pendência da rodada): cancelar aqui, por qualquer entrada, resolve o aviso da carga.
        var hadDeadNote = existingInvoice.SapNoteCancelledAt is not null;

        var salesTransactionsKeys = existingInvoice.SalesTransactions?.Select(x => x.Key)
            .ToList() ?? [];
        
        existingInvoice.SalesTransactions?.Clear();

        // Liberações de venda afetadas: coletar antes de limpar a chave para recalcular depois.
        var affectedReleaseKeys = new HashSet<Guid>();

        // Substituta da reabertura (GAC-1226 §6.5), confirmada em Deferred: o esboço da nota de crédito dela é criado
        // aqui, antes do commit, e compensado se a transação falhar.
        SalesInvoice? replacement = null;

        try
        {
            if (commitMode == CommitMode.Auto)
                await db.BeginTransactionAsync();

            // Recusa CONCLUÍDA: desfaz os efeitos do destino e a devolve a Pendente ANTES do cancelamento — a
            // reavaliação no fim (TryCompleteAsync) a cancela ou a conclui de novo com as devoluções que sobraram.
            // Quando o físico já andou (mercadoria reembarcada), nada é desfeito: a devolução é SUBSTITUÍDA no fim.
            var reopenOutcome = reopensRefusal
                ? await refusalReopen!.ReopenAsync(existingInvoice, userName)
                : null;

            foreach (var salesTransactionsKey in salesTransactionsKeys)
            {
                var salesTransaction = await db.Context.StorageTransactions
                    .FirstOrDefaultAsync(x => x.Key == salesTransactionsKey);

                if (salesTransaction != null)
                {
                    if (salesTransaction.SalesShipmentReleaseKey is { } releaseKey)
                        affectedReleaseKeys.Add(releaseKey);

                    salesTransaction.TransactionStatus = StorageTransactionsStatus.Confirmed;
                    salesTransaction.InvoiceQty = 0;
                    salesTransaction.InvoiceSerie = string.Empty;
                    salesTransaction.InvoiceNumber = string.Empty;
                    salesTransaction.UpdatedAt = DateTime.Now;
                    salesTransaction.UpdatedBy = userName;
                    salesTransaction.SalesInvoiceKey = null;
                    salesTransaction.SalesShipmentReleaseKey = null;

                    await db.SaveChangesAsync();
                }
            }

            // Estorno da contabilização (630 itens / 635 total); sem lançamento da confirmação, não faz nada.
            if (accounting is not null)
            {
                var postingLines = await db.Context.SalesInvoicesItems.AsNoTracking()
                    .Where(l => l.SalesInvoiceKey == existingInvoice.Key).ToListAsync();
                var (itemsCtx, documentCtx) = await Accounting.Postings.SalesInvoicePostingContext.BuildAsync(db, existingInvoice,
                    postingLines, Accounting.Postings.SalesInvoicePostingContext.UndoEvent, DateTime.Today, afterNfe);
                await accounting.PostReversalAsync("630", itemsCtx, Accounting.Postings.SalesInvoicePostingContext.ConfirmEvent, userName);
                await accounting.PostReversalAsync("635", documentCtx, Accounting.Postings.SalesInvoicePostingContext.ConfirmEvent, userName);
            }

            // A nota do cliente informada era a nota de crédito cancelada no SAP: sai junto, depois das conferências (mês
            // fechado pela data dela) e do estorno do lançamento feito com ela.
            // Exceção (GAC-1226 parte B): a devolução do cliente é só fiscal e NASCEU com a nota do cliente — a nota fica no
            // documento cancelado, que segue mostrando de qual NF do cliente era (o cancelamento não a desfaz).
            if (sapCancelledCreditMemo is not null && existingInvoice.TaxDocumentIssuedByThirdParty
                && !(existingInvoice.InvoiceType == SalesInvoiceType.FiscalReturn))
            {
                existingInvoice.TaxDocumentNumber = null;
                existingInvoice.TaxDocumentSeries = null;
                existingInvoice.ChangeAccessKey(null);
                existingInvoice.TaxDocumentIssueDate = null;
                existingInvoice.TaxDocumentIssuedByThirdParty = false;
            }

            existingInvoice.InvoiceStatus = InvoiceStatus.Cancelled;
            existingInvoice.CanceledAt = DateTime.Now;
            existingInvoice.CanceledBy = userName;

            // GAC-1226: cancelado (pelo usuário ou pela sincronização com o SAP), a pendência de
            // cancelamento do SAP deixa de existir.
            existingInvoice.SapCancelPending = false;
            existingInvoice.SapCancelPendingReason = null;
            existingInvoice.SapCancelDetectedAt = null;

            // GAC-1226: a divergência do vínculo com a NF do SAP é anulada junto, no mesmo SaveChanges do status —
            // o recálculo da carga lê o estado GRAVADO. O documento cancelado já sai do termo pelo status; a
            // anulação é a trilha de auditoria.
            await SalesInvoiceDivergenceRules.VoidForInvoiceAsync(
                db.Context, existingInvoice.Key, userName, divergenceVoidReason);

            // Ledger: remove as alocações da nota (inclui pares de realocação) e recalcula
            // contratos e liberações derivado-da-soma, na mesma transação.
            await allocationDelete.ExecuteAsync(key, userName, CommitMode.Deferred);

            // Cancelar um RETORNO faz o documento deixar de valer: a origem volta a
            // "Confirmada" e a entrega reabre. Depois do allocationDelete, para que o
            // recálculo da restauração seja o último a rodar. No-op para documento normal.
            await SalesInvoicesReturnOriginRestoreService.ExecuteAsync(
                db.Context, existingInvoice, userName);

            // A devolução cancelada deixa de contar na quantidade devolvida da origem. Só a NF-e
            // própria CONFIRMADA chega aqui com valor a tirar (cancelamento da NF-e). Depois da troca
            // de status, que o serviço lê em memória, e antes do SaveChanges que a persiste.
            if (existingInvoice.InvoiceType == SalesInvoiceType.Return)
                await SalesInvoicesRecalculateReturnedService.RecalculateAsync(
                    db.Context, existingInvoice.SalesInvoiceOriginKey);

            await db.SaveChangesAsync();

            // Rodada residual R2: a compensação automática da devolução sai antes de o título dela ser cancelado.
            await UndoReturnAutoNettingAsync(existingInvoice, userName);

            // Spec 2026-10-15 (ponto 4): documento cancelado — os títulos soltos das linhas são cancelados.
            if (salesFirmSync is not null)
            {
                var lineKeys = await db.Context.SalesInvoicesItems.AsNoTracking()
                    .Where(i => i.SalesInvoiceKey == existingInvoice.Key)
                    .Select(i => i.Key)
                    .ToListAsync();
                await salesFirmSync.EnqueueSyncAsync(
                    lineKeys.Where(k => k != null).Select(k => k!.Value).ToList(), userName);
                await db.SaveChangesAsync();
            }

            // Spec 2026-10-19 parte 1: títulos sem contrato do documento cancelado.
            if (salesNoContract is not null)
            {
                salesNoContract.EnqueueUndo(existingInvoice.Key, userName);
                await db.SaveChangesAsync();
            }

            // Spec 2026-10-19 parte 3: situação da fatura de armazenagem que este documento fatura.
            await StorageInvoicesRecalculateStatusService.RecalculateForSalesInvoiceAsync(db.Context, existingInvoice.Key);
            await db.SaveChangesAsync();

            // Romaneios voltaram a Confirmed e perderam a chave → o saldo liberado é restaurado.
            // No fluxo da CARGA a coleção nasce vazia e este laço é no-op: allocationDelete já
            // recalcula contratos E liberações a partir do ledger. Não é esquecimento.
            foreach (var releaseKey in affectedReleaseKeys)
                await recalcShipped.RecalculateAsync(releaseKey);

            // Saldo da carga. Vale para os DOIS tipos: cancelar uma nota normal devolve saldo,
            // cancelar uma devolução volta a consumi-lo — o gancho deriva o sinal do delta. O complemento
            // de ICMS não tem efeito em carga (spec 2026-10-18 S8): nada a desfazer, nem movimento a gravar. Nem o
            // complemento e a devolução fiscal (GAC-1226 parte A, spec 2026-12-21 §2).
            if (!SalesInvoicesTaxApplyService.IsIcmsComplement(existingInvoice)
                && !existingInvoice.InvoiceType.IsFiscalOnly())
            {
                await loadHook.ApplyAsync(
                    existingInvoice,
                    ShipmentLoadMovementType.BillingCancelled,
                    userName,
                    $"Documento de saída {existingInvoice.InvoiceNumber} cancelado.");

                await db.SaveChangesAsync();
            }

            // GAC-1226 §8: nota cancelada no SAP com a cobertura ligada — o aviso entra na carga na mesma transação do
            // cancelamento, depois do gancho de saldo (a carga já rastreada é a mesma instância, com a RowVersion lida).
            // Vale também para o usuário que resolve a pendência da nota morta (Cancelar, cancelamento pelo Siagro): o
            // "ainda não pôde ser cancelado" vira "carga reaberta", mesmo que o aviso anterior tenha sido dispensado.
            if ((sapNoteCancelled || hadDeadNote)
                && await SapNoteCancellation.CoverageStartAsync(db.Context) is { } coverageStart)
            {
                await SapNoteCancellation.WriteAlertAsync(db.Context, existingInvoice,
                    SapNoteCancellation.ReopenedAlert(noteNumber, SapNoteCancellation.HadLinks(existingInvoice, coverageStart)),
                    (clock ?? TimeProvider.System).GetLocalNow().DateTime);
                await db.SaveChangesAsync();
            }

            // Recusa concluída cujos efeitos ficaram de pé: nasce a devolução que substitui a cancelada, Confirmada com a
            // nota pendente (GAC-1226). DEPOIS do cancelamento gravado — a origem precisa ter voltado a valer para ser
            // devolvida de novo.
            if (reopenOutcome is { KeepsEffects: true })
                replacement = await refusalReopen!.ReplaceReturnAsync(existingInvoice, reopenOutcome, userName);

            // Spec 2026-10-09: o 2b cancelou a NF-e de uma devolução de recusa pendente. Sem reavaliar aqui, nada
            // concluiria (as demais já confirmadas) nem cancelaria (era a única viva) a recusa — carga travada para
            // sempre. DEPOIS do cancelamento gravado: a reavaliação lê as devoluções vivas do banco. Mesma transação.
            // A reabertura pelo "Cancelar" da nota pendente devolveu a recusa a Pendente da mesma forma (GAC-1226).
            if ((afterNfe || reopensRefusal) && refusalComplete is not null &&
                existingInvoice.ShipmentLoadRefusalKey is { } refusalKey)
            {
                // A reabertura (que desfez a recusa) já registrou a linha da movimentação: sem uma segunda.
                await refusalComplete.TryCompleteAsync(refusalKey, userName,
                    cancellationLogged: reopenOutcome is { KeepsEffects: false });
                await db.SaveChangesAsync();
            }

            // Esboço da nota no SAP (GAC-1226 parte B), por último, imediatamente antes do commit: falha do SAP desfaz
            // o cancelamento. Com a nota já criada no SAP (SapDocEntry, caminho da sincronização) o esboço virou a nota
            // e não há o que apagar. Resíduo aceito: commit que falha depois da exclusão deixa o documento com um
            // SapDraftEntry que não existe mais; não se recria o esboço — cancelar de novo resolve.
            // A substituta ganha o esboço dela ANTES de o da cancelada sair: falha ao apagar este compensa aquele, e a
            // cancelada fica como estava.
            if (erpDraft is not null && commitMode == CommitMode.Auto && replacement is not null)
                await erpDraft.CreateAsync(replacement, userName);

            if (erpDraft is not null && commitMode == CommitMode.Auto && existingInvoice.SapDocEntry is null)
                await erpDraft.DeleteAsync(existingInvoice, userName);

            if (commitMode == CommitMode.Auto)
                await db.CommitAsync();
        }
        catch (Exception e)
        {
            // Diferido: quem abriu a transação desfaz; a exceção sobe sem embrulho.
            if (commitMode != CommitMode.Auto)
                throw;

            // Esboço da substituta criado nesta operação: apagado no SAP antes do rollback (melhor esforço).
            if (erpDraft is not null && replacement is not null)
                await erpDraft.CompensateAsync(replacement, userName);

            await db.RollbackAsync();
            logger.LogError(e.Message);
            throw new ApplicationException(e.Message);
        }
        
    }

    /// <summary>A devolução do cliente: <c>FiscalReturn</c> marcada para nota com a NF emitida pelo cliente.</summary>
    private static void EnsureNotCustomerReturn(SalesInvoice invoice)
    {
        // A devolução do cliente cancelada mantém o flag de terceiro (D-4): o já cancelado responde antes.
        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled && invoice.InvoiceType == SalesInvoiceType.FiscalReturn
            && invoice.IsNfeReturn && invoice.TaxDocumentIssuedByThirdParty)
            throw new DefaultException("Documento já está cancelado.");

        if (invoice.InvoiceType == SalesInvoiceType.FiscalReturn && invoice.IsNfeReturn
            && invoice.TaxDocumentIssuedByThirdParty)
            throw new DefaultException(CustomerReturnCancelMessage);
    }

    private async Task EnsureBusinessRulesAsync(SalesInvoice invoice)
    {
        if (invoice.InvoiceStatus == InvoiceStatus.Cancelled)
            throw new DefaultException("Documento já está cancelado.");

        // Documento que conta no estoque fiscal não sai de mês fechado (InvoiceDate gravada). Vale também no ensaio
        // do cancelamento da NF-e, antes de falar com a SEFAZ.
        if (FiscalStockPeriodGuard.IsBookable(invoice.InvoiceStatus))
            await _periodGuard.EnsureOpenAsync(invoice);

        // Título baixado (parcial ou integral), por qualquer caminho: primeira recusa, antes da SEFAZ. A compensação
        // automática do título da devolução contra o firme da venda de origem não conta: o cancelamento a desfaz
        // (rodada residual R2, UndoReturnAutoNettingAsync).
        await InvoiceSettledFinancialGuard.EnsureSalesHasNoSettlementAsync(db.Context, invoice.Key, invoice.InvoiceNumber,
            exemptReturnAutoNetting: true);

        // Decisão do usuário (01/12/2026, rodada residual 2): o firme da venda, a outra ponta da compensação automática,
        // não pode estar composto nem ter baixa real — recusa aqui, no ensaio de todo caminho (antes de SEFAZ/TaxPlus/SAP)
        // e de novo no passo final. Vale também para a devolução fiscal (GAC-1226 parte A), que compensa do mesmo jeito.
        if (invoice.InvoiceType.IsReturnDocument() &&
            await SalesReturnAutoNetting.FirmBlockerAsync(db.Context, invoice.Key) is { } blocker)
            throw new DefaultException(blocker.ProvisionalCode is { } provisional
                ? $"O título {blocker.FirmCode} da venda está composto no título {provisional}: desfaça a composição antes de cancelar a devolução {invoice.InvoiceNumber}."
                : $"O título {blocker.FirmCode} da venda possui baixa financeira: estorne a baixa antes de cancelar a devolução {invoice.InvoiceNumber}.");

        // A devolução com NF-e confirmada só sai pelo cancelamento da NF-e — que é justamente o caminho afterNfe.
        if (invoice.InvoiceType == SalesInvoiceType.Return && invoice.InvoiceStatus == InvoiceStatus.Confirmed
            && !invoice.IsNfeReturn)
            throw new DefaultException("Documento do tipo retorno já está confirmado. Não é possivel cancelar.");

        // GAC-1226 §8 (RG9): a mesma condição de antes (devolução não cancelada), listando cada uma. Vale para todos.
        if (await SalesInvoiceDependents.ListAsync(db.Context, invoice.Key) is { Count: > 0 } dependents)
            throw new DefaultException(SalesInvoiceDependents.Message(invoice, dependents));

        // Spec 2026-10-18 S9 (V6): complemento de ICMS não cancelado apontando para esta nota — vale para o documento e
        // para a NF-e (o ensaio do cancelamento da NF-e passa por aqui). Complemento cancelado não trava.
        await SalesInvoiceIcmsComplement.EnsureNoActiveComplementAsync(db.Context, invoice);

        await StorageDepositRules.EnsureRemittanceHasNoReturnAsync(db.Context, invoice.Key);
        await StorageCustodyGuard.EnsureSalesHasNoLaterStepAsync(db.Context, invoice.Key);

        // Troca nota: quebra/sobra de descarga ATIVA lançada no contrato de compra a partir de um
        // item desta nota — o acerto do fornecedor ficaria órfão se a nota fosse cancelada.
        if (await PurchaseDischargeGuards.HasActiveForInvoiceAsync(db.Context, invoice.Key))
            throw new DefaultException(PurchaseDischargeGuards.InvoiceMessage);

        // Spec 2026-10-15 (ponto 4): roda no ensaio antes da SEFAZ e no cancelamento.
        if (salesFirmSync is not null)
            await salesFirmSync.EnsureCanUndoAsync(invoice, exemptReturnAutoNetting: true);
        if (salesNoContract is not null)
            await salesNoContract.EnsureCanUndoAsync(invoice.Key);
    }

    public const string ReturnAutoNettingUndoneReason = "Devolução cancelada: compensação automática com a venda desfeita.";

    /// <summary>
    /// Rodada residual R2: estorna a compensação automática do título da devolução contra o firme da venda de origem
    /// (o par inteiro, pelo estorno genérico de baixa — linhas negativas espelho, saldos recalculados), DENTRO da transação
    /// do cancelamento e antes de a sincronização cancelar o título da devolução. Só as pontas ainda vivas: depois de uma
    /// falha no meio (rollback) ou de um estorno manual anterior, nada é estornado duas vezes.
    /// </summary>
    private async Task UndoReturnAutoNettingAsync(SalesInvoice invoice, string userName)
    {
        // A devolução fiscal (GAC-1226 parte A) compensa o firme da origem como a física: o cancelamento desfaz igual.
        if (!invoice.InvoiceType.IsReturnDocument())
            return;

        var reverse = new FinancialDocumentsReverseSettlementService(db, accounting);
        foreach (var line in await SalesReturnAutoNetting.LiveAsync(db.Context, invoice.Key))
            await reverse.ExecuteAsync(line.SettlementKey, ReturnAutoNettingUndoneReason, userName, CommitMode.Deferred);
    }
}