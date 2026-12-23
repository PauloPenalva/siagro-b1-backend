using SiagroB1.Application.Services.Accounting;
using SiagroB1.Application.Services.StorageInvoices;
using SiagroB1.Application.Services.StorageCustody;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Services.SalesInvoices;

public class SalesInvoicesConfirmService(
    IUnitOfWork db,
    SalesShipmentReleasesRecalculateShippedService recalcShipped,
    SalesContractsAllocationCreateService allocationCreate,
    SalesContractsAllocationCreateForReturnService allocationCreateForReturn,
    SalesInvoicesUsageGuardService usageGuard,
    SalesContractsAllocationCreateForFiscalAdjustmentService fiscalAdjustment,
    ShipmentLoadsBalanceHookService loadHook,
    ShipmentLoadsClosureHookService loadClosureHook,
    IStringLocalizer<Resource> resource,
    TaxCalculationGate? gate = null,
    ShipmentLoadRefusalCompleteService? refusalComplete = null,
    FinancialDocumentsSalesFirmSyncService? salesFirmSync = null,
    FinancialDocumentsSalesNoContractService? salesNoContract = null,
    FiscalStockPeriodGuard? periodGuard = null,
    AccountingAssignmentGuard? dimensionGuard = null,
    SiagroB1.Application.Services.Accounting.Postings.IAccountingPostingService? accounting = null,
    SiagroB1.Infra.Context.SapErpDbContext? sapErp = null,
    NfeIssuanceGate? issuanceGate = null,
    ISalesInvoiceErpDraft? erpDraft = null,
    SiagroB1.Application.Services.FiscalCoverage.PhysicalReturnFiscalGuard? fiscalReturnGuard = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    public const string LegacyPendingRefusalMessage =
        "Esta devolução pertence a uma recusa de carga pendente: transmita a NF-e para concluir a recusa ou cancele a recusa.";

    /// <summary>Tolerância de fechamento, a mesma casa decimal das quantidades.</summary>
    private const decimal Tolerance = 0.001m;

    /// <summary>
    /// Só com o contexto do SAP (modo SAPB1) e documento vinculado. Fora do ar, recusa com a mesma mensagem da listagem
    /// de NFs vinculáveis: confirmar sem conseguir olhar a NF deixaria passar uma cancelada.
    /// </summary>
    private async Task EnsureSapInvoiceStillValidAsync(SalesInvoice invoice)
    {
        if (sapErp is null || invoice.SapDocEntry is not { } docEntry)
            return;

        bool exists;
        string? canceled;
        try
        {
            (exists, canceled) = await FindSapInvoiceAsync(sapErp, docEntry);
        }
        catch (Exception e) when (e is System.Data.Common.DbException or TimeoutException)
        {
            throw new DefaultException("Não foi possível consultar as notas fiscais no SAP. Tente novamente em instantes.");
        }

        if (!exists)
            throw new DefaultException("A NF do SAP vinculada não foi encontrada. Exclua este documento.");

        if (canceled != "N")
            throw new DefaultException("A NF do SAP vinculada foi cancelada. Exclua este documento.");
    }

    /// <summary>
    /// A leitura da invoice no SAP é <c>protected virtual</c> só para o teste simular o banco fora do ar
    /// (<c>DbException</c>/<c>TimeoutException</c>), que o provider InMemory não reproduz.
    /// </summary>
    protected virtual async Task<(bool Exists, string? Canceled)> FindSapInvoiceAsync(
        SiagroB1.Infra.Context.SapErpDbContext sap, int docEntry)
    {
        var row = await sap.SapInvoices.AsNoTracking()
            .Where(x => x.DocEntry == docEntry)
            .Select(x => new { x.Canceled })
            .FirstOrDefaultAsync();
        return (row is not null, row?.Canceled);
    }

    /// <param name="commitMode">
    /// <c>Auto</c> abre e comita transação própria. <c>Deferred</c> compõe dentro da transação
    /// de quem chama e NÃO comita nem faz rollback.
    /// <para>
    /// ⚠️ <c>Deferred</c> não é conveniência: <c>UnitOfWork.CommitAsync</c> comita e zera
    /// <c>_transaction</c> INCONDICIONALMENTE. Chamado em <c>Auto</c> de dentro de uma
    /// transação alheia, este serviço comitaria a transação DO CHAMADOR no meio da operação —
    /// tudo o que viesse depois rodaria sem proteção e o commit final estouraria NRE.
    /// É o que <c>ShipmentLoadsRefuseService</c> precisa evitar ao confirmar N devoluções.
    /// </para>
    /// <para>
    /// ⚠️ Em <c>Deferred</c> a devolução marcada para nota confirma SEM o esboço do SAP (GAC-1226 §7.1): o dono da
    /// transação chama <see cref="ISalesInvoiceErpDraft.CreateAsync"/> para ela imediatamente antes do commit dele e
    /// <see cref="ISalesInvoiceErpDraft.CompensateAsync"/> se a transação falhar (recusa de carga e substituta da
    /// reabertura fazem assim).
    /// </para>
    /// </param>
    /// <param name="shipmentOutcomes">
    /// Destino de cada romaneio da origem numa devolução do fluxo LEGADO: a chave do romaneio e o
    /// <see cref="StorageTransactionsStatus"/> em que ele deve ficar. Só os romaneios listados são
    /// tocados.
    /// <para>
    /// <c>null</c> mantém o comportamento histórico — TODOS os romaneios da origem viram
    /// <c>Returned</c> —, e é o que preserva as devoluções criadas antes desta feature, que ficaram
    /// pendentes e serão confirmadas pela tela.
    /// </para>
    /// <para>
    /// ⚠️ <b>Nenhum dos dois destinos do retorno deixa o romaneio em <c>Returned</c>.</b> Aquele
    /// status significa "o embarque não aconteceu": o romaneio sai das consultas de saldo e o
    /// armazém de ORIGEM é re-creditado sozinho. Nos dois destinos o grão saiu de lá — segue no
    /// caminhão (<c>Confirmed</c>, disponível para refaturar) ou foi descarregado em outro armazém
    /// (<c>Invoiced</c>, e o crédito vai para o romaneio de devolução). Deixá-lo <c>Returned</c>
    /// no destino armazém creditaria o grão duas vezes.
    /// </para>
    /// </param>
    /// <remarks>
    /// GAC-1226 (spec 2026-11-30 §6.3): a devolução marcada para nota (<c>IsNfeReturn</c>) também confirma por aqui,
    /// ANTES da nota — é a confirmação que movimenta carga, contrato, armazém e a quantidade devolvida da venda; a
    /// nota (emitida ou informada) vem depois e não movimenta de novo. O Confirmar da tela, a recusa de carga e o
    /// retorno autorizado da SEFAZ da devolução ainda Pendente usam esta mesma entrada.
    /// </remarks>
    public virtual async Task ExecuteAsync(
        Guid key,
        string userName,
        CommitMode commitMode = CommitMode.Auto,
        IReadOnlyDictionary<Guid, StorageTransactionsStatus>? shipmentOutcomes = null,
        bool enforceAccountingAssignment = false)
    {
        var invoice = await db.Context.SalesInvoices
            .Include(x => x.SalesTransactions)
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Key == key)
            ?? throw new NotFoundException(
                resource["SALES_INVOICE_NOT_FOUND"].Value);

        // Remessa para depósito (spec 2026-10-10 §3.1): a tela permite editar o rascunho, a confirmação recusa o que
        // deixou de ser a remessa da liberação.
        await StorageDepositRules.EnsureRemittanceMatchesReleaseAsync(db.Context, invoice);

        if (invoice.InvoiceStatus != InvoiceStatus.Pending)
        {
            throw new ApplicationException(
                "Invoice is not pending.");
        }

        // Documento vinculado a uma NF do SAP (GAC-1226): a NF pode ter sido cancelada no SAP enquanto o documento
        // esteve Pendente (após estornar a confirmação). A primeira confirmação do vínculo não passa por aqui.
        await EnsureSapInvoiceStillValidAsync(invoice);

        // A saída cai no estoque fiscal na InvoiceDate: mês fechado recusa.
        await _periodGuard.EnsureOpenAsync(invoice);

        // Amarração contábil exigida pela conta (flags do plano de contas): só ao confirmar.
        // Só na confirmação pedida pelo usuário: fluxos do sistema (faturamento de romaneio, devolução, NF-e autorizada)
        // geram linhas sem padrão e não podem travar quando a empresa liga a obrigatoriedade.
        if (enforceAccountingAssignment && dimensionGuard is not null)
        {
            // Ordem estável (sem campo de ordem nas linhas): o rótulo da linha não muda entre chamadas.
            var orderedItems = invoice.Items.OrderBy(x => x.ItemCode).ThenBy(x => x.Key).ToList();
            await dimensionGuard.EnsureAsync(orderedItems, i => $"{i + 1} ({orderedItems[i].ItemCode})", invoice.InvoiceDate);
        }

        // Complemento de ICMS (spec 2026-10-18 S8): só fiscal. Leva a natureza da original — a de uma nota de custódia tem
        // papel de custódia —, mas não tem romaneio nem efeito de custódia: a guarda recusaria a confirmação que a NF-e
        // AUTORIZADA dispara. Sem ela o papel fica None, como o de qualquer documento sem custódia.
        var icmsComplement = SalesInvoicesTaxApplyService.IsIcmsComplement(invoice);

        // Complemento e devolução fiscal (GAC-1226 parte A): sem efeito físico nenhum (ramo próprio abaixo).
        var fiscalOnly = invoice.InvoiceType.IsFiscalOnly();

        // Nota de custódia editada pela tela depois de gerada: a confirmação recusa o que deixou de bater com o romaneio.
        // O complemento e a devolução fiscal (GAC-1226 parte A) também ficam de fora: a devolução fiscal herda a natureza
        // da NF citada, que pode ser de custódia, e não tem romaneio — o papel fica None.
        if (!icmsComplement && !fiscalOnly)
            await StorageCustodyGuard.EnsureSalesAsync(db.Context, invoice, invoice.Items.ToList());

        // Devolução marcada para nota (GAC-1226): confirma antes da NF-e, como o documento Normal (spec 2026-10-06 D1).
        // Com a NF-e na SEFAZ é o retorno dela que confirma — confirmar à mão no meio confirmaria duas vezes; com a NF-e
        // denegada ou cancelada a nota não sai mais e confirmar devolveria saldo por ela.
        if (invoice.IsNfeReturn)
        {
            if (invoice.NfeStatus == NfeStatus.Processing)
                throw new DefaultException(NfeLockRules.ProcessingMessage);

            if (invoice.NfeStatus is NfeStatus.Denied or NfeStatus.Cancelled)
                throw new DefaultException("A NF-e deste documento foi denegada ou cancelada: cancele o documento.");

            // Recusa Pendente LEGADA (dois tempos, de antes da GAC-1226): segue só pelo código de sempre — conclui quando
            // a NF-e autoriza (o retorno da SEFAZ chama esta confirmação com a NF-e Autorizada) ou é cancelada pelo
            // "Cancelar recusa", que desfaria pelo cancelamento genérico uma devolução confirmada sem NF-e. A recusa
            // nova nasce Concluída antes de confirmar as devoluções dela e não passa aqui.
            if (invoice.NfeStatus != NfeStatus.Authorized &&
                invoice.ShipmentLoadRefusalKey is { } refusalKey &&
                await db.Context.ShipmentLoadRefusals.AsNoTracking()
                    .AnyAsync(r => r.Key == refusalKey && r.Status == ShipmentLoadRefusalStatus.Pending))
            {
                throw new DefaultException(LegacyPendingRefusalMessage);
            }
        }

        // Complemento de ICMS (spec 2026-10-18 S7): como a devolução própria, só confirma pela NF-e autorizada — o
        // resultado da SEFAZ chama esta confirmação. Sem depender do gate: o complemento só existe com NF-e própria, e
        // confirmado sem ela não seria mais transmitido (a emissão exige Pendente) e travaria o cancelamento da original.
        if (icmsComplement && invoice.NfeStatus != NfeStatus.Authorized)
            throw new DefaultException("Na filial que emite NF-e pelo Siagro, confirme emitindo a NF-e.");

        // Documento legado (de antes do confirmar-e-transmitir) que ficou Pendente com a NF-e denegada ou cancelada: essa
        // nota não sai mais, e confirmar baixaria o contrato por ela. O caminho é cancelar o documento.
        if (gate is not null &&
            invoice.InvoiceType == SalesInvoiceType.Normal &&
            invoice.NfeStatus is NfeStatus.Denied or NfeStatus.Cancelled &&
            (issuanceGate is not null
                ? await issuanceGate.IsActiveForDocumentAsync(invoice)
                : await gate.IsActiveAsync(invoice.BranchCode)))
        {
            throw new DefaultException("A NF-e deste documento foi denegada ou cancelada: cancele o documento.");
        }

        // Antes de abrir a transação: uma devolução cujo peso de cabeçalho discorda das linhas
        // devolveria ao contrato a quantidade das LINHAS, calada, enquanto o operador lê o peso
        // que digitou. O peso já nasce derivado e se mantém assim a cada edição de item — este
        // guard cobre quem chega pela API crua e o documento legado.
        SalesInvoicesReturnWeightService.EnsureHeaderWeightMatchesItems(invoice);

        // Spec 2026-10-19 parte 2: NFS emitida no portal da prefeitura — número, série e data digitados, sem repetir.
        await SalesInvoiceNfseDuplicateGuard.EnsureConfirmableAsync(db.Context, invoice);

        if (commitMode == CommitMode.Auto)
            await db.BeginTransactionAsync();

        // Esboço da nota no SAP (GAC-1226 parte B), como no faturamento: só no documento de carga/romaneio e na devolução
        // marcada para nota (ramos abaixo), só com transação própria (em Deferred quem comita é outro) e nunca no
        // vínculo manual antigo (SapDocEntry sem esboço espelha uma nota que já existe no SAP). Fora de escopo, o próprio
        // serviço não faz nada.
        var draftsInErp = false;

        try
        {
            var affectedReleaseKeys = new HashSet<Guid>();

            if (icmsComplement)
            {
                // Complemento de ICMS (spec 2026-10-18 S8): só fiscal — nada de contrato, razão nem liberação. Sem este
                // ramo cairia no AVULSO, e a guarda da natureza recusaria a confirmação com a NF-e já autorizada.
            }
            else if (fiscalOnly)
            {
                // Complemento e devolução fiscal (GAC-1226 parte A, spec 2026-12-21 §2 e §5.1): só fiscais. Nada de
                // romaneio, alocação, ajuste fiscal pela natureza, ReturnedQuantity, liberação ou carga — quem devolve
                // saldo é a conferência de entrega. ANTES do ramo da devolução: a devolução fiscal não é a física. O
                // esboço no SAP sai no fim, como o do documento de carga.
                draftsInErp = erpDraft is not null && commitMode == CommitMode.Auto && invoice.SapDocEntry is null;
            }
            else if (invoice.InvoiceType == SalesInvoiceType.Return)
            {
                // Devolução marcada para nota em SAPB1 (GAC-1226 fatia 2, spec §7.1): esboço da nota de crédito, pela
                // mesma regra do documento de carga (ramo seguinte). Só com transação própria: em Deferred (recusa de carga,
                // substituta da reabertura) quem cria o esboço é o dono da transação, imediatamente antes do commit
                // dele, e quem o compensa se a transação falhar. STANDALONE nunca chama o ERP.
                draftsInErp = erpDraft is not null && commitMode == CommitMode.Auto && invoice.IsNfeReturn &&
                              invoice.SapDocEntry is null && issuanceGate is { IsSapB1: true };

                // GAC-1226 I1: a devolução física não passa do que a devolução fiscal viva deixou na linha da NF. Aqui é a
                // última linha de defesa de toda devolução física (recusa, retorno, "Confirmar" da tela), dentro da
                // transação: trava a linha da NF como a emissão da devolução fiscal, e só então lê. Só SAPB1.
                if (fiscalReturnGuard is not null)
                    await fiscalReturnGuard.EnsureWithinAsync(
                        invoice.Items.Where(i => i.SalesInvoiceItemOriginKey != null)
                            .Select(i => new SiagroB1.Application.Services.FiscalCoverage.PhysicalReturnLine(
                                i.SalesInvoiceItemOriginKey!.Value, i.Quantity)),
                        excludingReturnKey: invoice.Key, lockLines: true);

                await ProcessReturnInvoiceAsync(
                    invoice,
                    userName,
                    affectedReleaseKeys,
                    shipmentOutcomes);

                // Ledger: linhas negativas proporcionais à distribuição vigente dos itens
                // de origem (respeita realocações). Devolve saldo às liberações onde o
                // volume está alocado hoje.
                var returnReleases = await allocationCreateForReturn.ExecuteAsync(
                    invoice, userName, CommitMode.Deferred);
                affectedReleaseKeys.UnionWith(returnReleases);
            }
            // Pelo RESOLVEDOR, não pela contagem de SalesTransactions: o documento de carga
            // tem essa coleção vazia e cairia no ramo AVULSO abaixo, gravando alocação de
            // ajuste fiscal em vez de faturamento — corrompendo o saldo do contrato em
            // silêncio, e só por Estornar Confirmação -> Confirmar.
            else if (SalesInvoiceOriginResolver.ConsumesShipments(invoice))
            {
                draftsInErp = erpDraft is not null && commitMode == CommitMode.Auto && invoice.SapDocEntry is null;

                await ProcessNormalInvoiceAsync(
                    invoice,
                    userName);

                // Ledger: alocação padrão (item → contrato original, consumindo a liberação).
                await allocationCreate.ExecuteForInvoiceAsync(
                    invoice, userName, CommitMode.Deferred);

                foreach (var item in invoice.Items)
                {
                    if (item.SalesShipmentReleaseKey is { } itemReleaseKey)
                        affectedReleaseKeys.Add(itemReleaseKey);
                }
            }
            else
            {
                // Documento AVULSO (sem romaneio): quem decide o efeito no contrato é a
                // natureza de operação.
                //
                // O caminho é escolhido pela ORIGEM do documento — tem romaneio ou não — e
                // não pela natureza. É isso que impede o caminho novo de mexer no
                // faturamento que já funciona: nota de romaneio continua entrando pelo ramo
                // acima, com o mesmo comportamento de antes.
                var lineUsages = await usageGuard.ValidateAsync(invoice);

                await fiscalAdjustment.ExecuteAsync(
                    invoice, lineUsages, userName, CommitMode.Deferred);
            }

            invoice.InvoiceStatus = InvoiceStatus.Confirmed;
            invoice.ApprovedBy = userName;
            invoice.ApprovedAt = DateTime.Now;

            // Contabilização on-line (610 itens / 620 total), na mesma transação: LP com erro recusa a confirmação.
            // Devolução marcada para nota sem nota não lança (decisão do cliente em 30/11/2026): quem lança é a
            // autorização da NF-e ou a nota informada. Confirmada pela autorização (fluxo antigo), lança aqui.
            if (accounting is not null)
                await SalesInvoiceAccountingPosting.PostAsync(db, accounting, invoice, invoice.Items.ToList(), userName);

            // GAC-1171 (rateio): a quantidade devolvida da ORIGEM nasce aqui, com a devolução já
            // Confirmada no rastreador. A Recusa de carga passa por este ponto, e o recálculo da
            // carga (loadHook, logo abaixo) já enxerga o valor novo.
            if (invoice.InvoiceType == SalesInvoiceType.Return)
                await SalesInvoicesRecalculateReturnedService.RecalculateAsync(
                    db.Context, invoice.SalesInvoiceOriginKey);

            await db.SaveChangesAsync();

            // Spec 2026-10-15 (ponto 1): firmes a receber das linhas. Depois do SaveChanges acima — o ledger já está
            // gravado — e na mesma transação: uma recusa desfaz a confirmação.
            // O complemento de ICMS não gera título (S8) — o DesiredAsync também o exclui pelo tipo.
            if (salesFirmSync is not null && !icmsComplement)
            {
                await salesFirmSync.EnqueueSyncAsync(
                    invoice.Items.Where(i => i.Key != null).Select(i => i.Key!.Value).ToList(), userName);
                await db.SaveChangesAsync();
            }

            // Spec 2026-10-19 parte 1: linhas SEM contrato com natureza que gera financeiro → parcelas a receber.
            if (salesNoContract is not null && !icmsComplement)
            {
                await salesNoContract.EnqueueAsync(invoice, userName);
                await db.SaveChangesAsync();
            }

            // Spec 2026-10-19 parte 3: situação da fatura de armazenagem que este documento fatura.
            await StorageInvoicesRecalculateStatusService.RecalculateForSalesInvoiceAsync(db.Context, invoice.Key);
            await db.SaveChangesAsync();

            // Ledger flusheado acima → recálculo das liberações afetadas lê as alocações.
            foreach (var releaseKey in affectedReleaseKeys)
                await recalcShipped.RecalculateAsync(releaseKey);

            // Saldo da carga: só a DEVOLUÇÃO mexe nele aqui. Confirmar uma nota NORMAL não
            // muda o saldo, porque Pending já consome — o consumo nasce na criação da nota. Por
            // isso a nota normal não passa pelo gancho de saldo, e não grava movimento.
            if (invoice.InvoiceType == SalesInvoiceType.Return)
            {
                await loadHook.ApplyAsync(
                    invoice,
                    ShipmentLoadMovementType.Returned,
                    userName,
                    $"Devolução {invoice.InvoiceNumber} confirmada: saldo devolvido à carga.");

                await db.SaveChangesAsync();

                // Spec 2026-10-09: a última devolução de uma recusa aguardando NF-e conclui a recusa, na mesma
                // transação — falhar aqui desfaz a confirmação.
                if (refusalComplete is not null)
                    await refusalComplete.ApplyAsync(invoice, userName);
            }
            // GAC-1171 (melhorias): a SITUAÇÃO da carga muda, mesmo com o saldo igual. Uma nota
            // Normal Pendente impede a Concluída, e o estorno de confirmação não reabre os itens:
            // ao confirmar de novo uma nota já conferida, a carga precisa voltar a Concluída.
            // O complemento de ICMS não tem efeito em carga (S8), nem o complemento e a devolução fiscal (GAC-1226).
            else if (!icmsComplement && !fiscalOnly)
            {
                await loadClosureHook.ApplyAsync(invoice, userName);

                await db.SaveChangesAsync();
            }

            // Por último, imediatamente antes do commit: recusa do SAP desfaz a confirmação. Usa a natureza/complemento
            // que o documento já carrega; o que o esboço não suporta recusa a confirmação com a mensagem do builder.
            if (draftsInErp) await erpDraft!.CreateAsync(invoice, userName);

            if (commitMode == CommitMode.Auto)
                await db.CommitAsync();
        }
        catch
        {
            // Antes do rollback: esboço criado nesta confirmação e transação que falhou depois dele (ex.: commit) —
            // apaga-o no SAP. Melhor esforço, nunca lança; o que sobrar fica para a limpeza de órfãos.
            if (draftsInErp) await erpDraft!.CompensateAsync(invoice, userName);

            // Em Deferred o rollback é do dono da transação: chamá-lo aqui derrubaria trabalho
            // dele que não tem nada a ver com esta nota.
            if (commitMode == CommitMode.Auto)
                await db.RollbackAsync();

            throw;
        }
    }

    private async Task ProcessNormalInvoiceAsync(
        SalesInvoice invoice,
        string userName)
    {
        if (invoice.SalesTransactions == null)
        {
            return;
        }

        foreach (var transaction in invoice.SalesTransactions)
        {
            transaction.TransactionStatus =
                StorageTransactionsStatus.Invoiced;

            transaction.InvoiceNumber =
                invoice.TaxDocumentNumber;

            transaction.InvoiceSerie =
                invoice.TaxDocumentSeries;

            transaction.InvoiceQty =
                transaction.NetWeight;

            transaction.IsInvoiced = true;

            transaction.InvoicedAt = DateTime.Now;

            transaction.UpdatedAt = DateTime.Now;
            transaction.UpdatedBy = userName;
        }
    }

    private async Task ProcessReturnInvoiceAsync(
        SalesInvoice returnInvoice,
        string userName,
        HashSet<Guid> affectedReleaseKeys,
        IReadOnlyDictionary<Guid, StorageTransactionsStatus>? shipmentOutcomes = null)
    {
        foreach (var item in returnInvoice.Items)
        {
            ValidateLineItemBalance(item);

            item.DeliveredQuantity = item.Quantity;

            item.DeliveryStatus =
                SalesInvoiceDeliveryStatus.Closed;
        }

        var originInvoice = await db.Context.SalesInvoices
            .Include(x => x.SalesTransactions)
            .FirstOrDefaultAsync(
                x => x.Key == returnInvoice.SalesInvoiceOriginKey)
            ?? throw new KeyNotFoundException(
                $"Origin invoice not found.");

        if (originInvoice.InvoiceStatus ==
            InvoiceStatus.Cancelled)
        {
            throw new ApplicationException(
                "Sales invoice origin is cancelled.");
        }

        // A titularidade do status da origem é DESTA operação, não só da criação do retorno
        // (SalesInvoicesReturnService). O estorno devolve a origem para Confirmed; sem
        // regravar aqui, a sequência Retornar → Confirmar → Estornar → Confirmar deixaria a
        // origem presa em Confirmed com o retorno confirmado ao lado. Idempotente de
        // propósito: reescrever o mesmo valor não tem efeito, e o estado se autocorrige.
        //
        // Antes do return abaixo: documento sem romaneio também tem que marcar a origem.
        //
        // CONDICIONAL ao retorno TOTAL: numa devolução PARCIAL (recusa de carga) carimbar a
        // origem como Returned a fecharia — SalesInvoicesReturnService também põe
        // DeliveryStatus = Closed — e a SEGUNDA recusa do mesmo documento morreria em
        // "Invoice closed.", sem saída pela tela. O caminho total avalia true aqui, então
        // continua idêntico ao que era. O saldo não muda nos dois casos: a fórmula da carga
        // conta Confirmed e Returned igual.
        if (await IsFullyReturnedAsync(originInvoice))
        {
            originInvoice.InvoiceStatus = InvoiceStatus.Returned;
        }

        originInvoice.UpdatedAt = DateTime.Now;
        originInvoice.UpdatedBy = userName;

        if (originInvoice.SalesTransactions == null)
        {
            return;
        }

        foreach (var transaction in originInvoice.SalesTransactions)
        {
            // Com destinos informados, só os romaneios escolhidos são tocados: devolver meia
            // nota não pode devolver a carreta inteira do vizinho. Sem eles, todos entram e
            // viram Returned, como sempre foi.
            if (shipmentOutcomes != null &&
                !shipmentOutcomes.TryGetValue(transaction.Key, out _))
            {
                continue;
            }

            if (transaction.SalesShipmentReleaseKey is { } releaseKey)
                affectedReleaseKeys.Add(releaseKey);

            var outcome = shipmentOutcomes is null
                ? StorageTransactionsStatus.Returned
                : shipmentOutcomes[transaction.Key];

            transaction.TransactionStatus = outcome;

            // "Segue viagem": o romaneio precisa voltar ao pool, e o que o mantém fora dele é a
            // nota — ShipmentBillingTransactionGuardService recusa por SalesInvoiceKey != null,
            // antes mesmo de olhar o status. Soltá-la é o que faz o romaneio reaparecer no
            // faturamento e na Montagem de Carga.
            if (outcome == StorageTransactionsStatus.Confirmed)
            {
                transaction.SalesInvoiceKey = null;
                transaction.InvoiceNumber = null;
                transaction.InvoiceSerie = null;
                transaction.InvoicedAt = null;
            }

            transaction.ReturnInvoiceKey =
                returnInvoice.Key;

            transaction.ReturnedAt =
                DateTime.Now;

            transaction.ReturnedBy =
                userName;

            // No destino ARMAZÉM o romaneio segue Invoiced para continuar debitando o armazém de
            // origem, mas o faturamento dele foi desfeito como em qualquer devolução: o volume
            // faturado é zero e a nota está devolvida.
            transaction.IsInvoiced = false;

            transaction.InvoiceQty = 0;

            transaction.UpdatedAt = DateTime.Now;
            transaction.UpdatedBy = userName;
        }
    }

    /// <summary>
    /// A origem está inteiramente devolvida? Para CADA item de origem, a soma das devoluções
    /// vivas (não canceladas) — incluindo a que está sendo confirmada agora — tem de alcançar a
    /// quantidade faturada.
    /// </summary>
    /// <remarks>
    /// Item de origem que não aparece em devolução nenhuma derruba o total na hora: uma carga
    /// com dois produtos e só um recusado não pode fechar a nota inteira.
    /// <para>
    /// A devolução em confirmação já está gravada (nasce <c>Pending</c> pelo
    /// <c>SalesInvoicesCreateService</c>) e o filtro é por <c>!= Cancelled</c>, então ela entra
    /// na soma sem precisar ser somada à parte.
    /// </para>
    /// </remarks>
    private async Task<bool> IsFullyReturnedAsync(SalesInvoice originInvoice)
    {
        var originItems = await db.Context.SalesInvoicesItems
            .AsNoTracking()
            .Where(x => x.SalesInvoiceKey == originInvoice.Key)
            .Select(x => new { x.Key, x.Quantity })
            .ToListAsync();

        if (originItems.Count == 0)
            return true;

        foreach (var originItem in originItems)
        {
            var returned = await db.Context.SalesInvoicesItems
                .AsNoTracking()
                .Where(x => x.SalesInvoiceItemOriginKey == originItem.Key &&
                            x.SalesInvoice!.InvoiceType == SalesInvoiceType.Return &&
                            x.SalesInvoice.InvoiceStatus != InvoiceStatus.Cancelled)
                .SumAsync(x => (decimal?)x.Quantity) ?? decimal.Zero;

            if (returned < originItem.Quantity - Tolerance)
                return false;
        }

        return true;
    }

    private void ValidateLineItemBalance(
        SalesInvoiceItem item)
    {
        var totalOriginal = db.Context.SalesInvoicesItems
            .AsNoTracking()
            .Where(x => x.Key == item.SalesInvoiceItemOriginKey)
            .Select(x => x.Quantity)
            .SingleOrDefault();

        if (totalOriginal <= 0)
        {
            throw new ApplicationException(
                "Original invoice item not found.");
        }

        var totalIncoming = db.Context.SalesInvoicesItems
            .Where(x =>
                x.SalesInvoice.InvoiceType ==
                    SalesInvoiceType.Return &&

                x.SalesInvoice.InvoiceStatus !=
                    InvoiceStatus.Cancelled &&

                x.SalesInvoiceItemOriginKey ==
                    item.SalesInvoiceItemOriginKey &&

                x.Key != item.Key)
            .Sum(x => x.Quantity);

        if (totalIncoming + item.Quantity > totalOriginal)
        {
            throw new ApplicationException(
                "Returned quantity exceeds the original invoice item quantity.");
        }
    }
}