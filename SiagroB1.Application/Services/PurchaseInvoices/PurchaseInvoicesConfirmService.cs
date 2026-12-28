using SiagroB1.Application.Services.Accounting;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.StorageCustody;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// Confirma o documento de entrada: fecha para edição e o torna definitivo para a conciliação.
///
/// Nesta fase a confirmação SÓ transiciona o status — o gate de edição já é o valor: a devolução
/// antiga não tinha nenhum, e qualquer documento era alterável para sempre.
///
/// A Fase 3 pendura aqui o efeito da natureza de operação sobre o contrato de compra, sem mexer
/// nesta máquina de estados.
///
/// Documento eletrônico de terceiro: conferência da chave e, em Produção, consulta à SEFAZ (spec terceiro-chave §8).
/// </summary>
public class PurchaseInvoicesConfirmService(
    IUnitOfWork db,
    TaxCalculationGate gate,
    IBusinessPartnerService businessPartnerService,
    SupplierNfeAuthorizationService supplierNfe,
    FinancialDocumentsFirmSyncService firmSync,
    FinancialDocumentsOtherPurchaseService otherPurchaseTitles,
    PurchaseInvoicesTaxApplyService taxApply,
    FiscalStockPeriodGuard? periodGuard = null,
    AccountingAssignmentGuard? dimensionGuard = null,
    IAccountingPostingService? accounting = null,
    IPurchaseInvoiceErpDocument? erp = null,
    ILogger<PurchaseInvoicesConfirmService>? logger = null,
    NfeIssuanceGate? issuanceGate = null,
    PurchaseFutureDeliveryRules? futureDelivery = null)
{
    /// <summary>GAC-1226 fatia 4: em SAPB1 a contra-nota só confirma pela emissão da NF-e.</summary>
    public const string SapCounterNoteIssueFirstMessage = "Confirme emitindo a NF-e.";

    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    /// <param name="adoptOnly">Só adoção (GAC-1226 fatia 3: sincronização e "Atualizar situação"): confirma apenas
    /// adotando a nota viva de uma tentativa anterior no ERP; sem ela, recusa sem lançar nada. O Confirmar do usuário não
    /// usa.</param>
    public async Task ExecuteAsync(Guid key, string userName, bool enforceAccountingAssignment = false,
        bool adoptOnly = false)
    {
        // GAC-1226 fatia 3: a trava do documento (nfe:{Key}) ANTES de ler — a segunda requisição de um duplo clique leria o
        // documento ainda Pendente e lançaria a nota de novo no SAP. Sem ERP (STANDALONE), nenhuma trava.
        await using var held = erp is null ? null : await erp.LockAsync(key);

        await ConfirmCoreAsync(key, userName, enforceAccountingAssignment, adoptOnly, postsToErp: true);
    }

    /// <summary>
    /// Para quem JÁ detém nfe:{Key} (rodada da sincronização, emissão): as mesmas regras e efeitos do
    /// <see cref="ExecuteAsync"/>, sem <c>erp.LockAsync</c> (a trava de sessão não é reentrante) e sem lançar nada no ERP
    /// (<c>PostsOnConfirmAsync</c> não é consultado). Pressupõe NfeStatus Authorized.
    /// </summary>
    public Task ConfirmAfterNfeAsync(Guid key, string userName) =>
        ConfirmCoreAsync(key, userName, enforceAccountingAssignment: false, adoptOnly: false, postsToErp: false);

    /// <summary>
    /// Confirma sem lançar (GAC-1226 A2): a nota <paramref name="sapDocEntry"/> foi lançada no SAP pelo fiscal e o documento
    /// a adota. As mesmas conferências e efeitos do Confirmar, sem consultar nem chamar o ERP. Quem chama JÁ detém nfe:{Key}.
    /// </summary>
    public async Task ConfirmAdoptedAsync(Guid key, int sapDocEntry, int sapDocNum, string userName)
    {
        var (invoice, lines) = await LoadForConfirmAsync(key, enforceAccountingAssignment: true);

        if (await SapPurchaseInvoicePostService.AnotherDocumentRefusalAsync(db.Context, sapDocEntry, sapDocNum, key)
            is { } refusal)
            throw new DefaultException(refusal);

        invoice.SapDocEntry = sapDocEntry;
        invoice.SapDocNum = sapDocNum;
        invoice.SapAdopted = true;
        await ApplyEffectsAsync(invoice, lines, userName);
        await db.SaveChangesAsync();
    }

    /// <summary>Lê o documento e faz as conferências do Siagro, comuns a toda confirmação; nada é gravado.</summary>
    private async Task<(PurchaseInvoice Invoice, List<PurchaseInvoiceItem> Lines)> LoadForConfirmAsync(Guid key,
        bool enforceAccountingAssignment)
    {
        var invoice = await db.Context.PurchaseInvoices
                          .FirstOrDefaultAsync(x => x.Key == key)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        if (invoice.InvoiceStatus != InvoiceStatus.Pending)
            throw new DefaultException("Somente documento pendente pode ser confirmado.");

        // A entrada cai no estoque fiscal na data de entrada (PostingDate ?? IssueDate): mês fechado recusa.
        await _periodGuard.EnsureOpenAsync(invoice, FiscalStockPeriodGuard.StockDate(invoice));

        // Emitir é o que confirma (spec D3): na filial com a regra ativa, o documento de emissão própria só
        // confirma com a NF-e autorizada — é o que a emissão chama. O de terceiro tem a conferência própria logo abaixo.
        if (invoice.IssuerType == DocumentIssuerType.Own && invoice.NfeStatus != NfeStatus.Authorized &&
            await gate.IsActiveAsync(invoice.BranchCode))
            throw new DefaultException("Na filial que emite NF-e pelo Siagro, confirme emitindo a NF-e.");

        // GAC-1226 fatia 4: em SAPB1 a contra-nota do produtor da filial ligada nasce no SAP junto com a NF-e; confirmar
        // sem a NF-e autorizada deixaria o documento confirmado sem nota. Vale também em ConfirmAfterNfeAsync (lá já Autorizada).
        if (issuanceGate is { IsSapB1: true } && PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice) &&
            invoice.NfeStatus != NfeStatus.Authorized && await issuanceGate.IsActiveAsync(invoice.BranchCode))
            throw new DefaultException(SapCounterNoteIssueFirstMessage);

        // GAC-1226 fatia 5: o mesmo vale para a devolução de compra cuja origem já está no SAP (consulta nova: tradução).
        if (issuanceGate is { IsSapB1: true } && PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice) &&
            invoice.NfeStatus != NfeStatus.Authorized && invoice.PurchaseInvoiceOriginKey is { } originKey &&
            await PurchaseInvoiceSapTracking.OriginInSapQuery(db.Context.PurchaseInvoices.AsNoTracking(), originKey)
                .AnyAsync() &&
            await issuanceGate.IsActiveAsync(invoice.BranchCode))
            throw new DefaultException(SapCounterNoteIssueFirstMessage);

        // Documento eletrônico de terceiro (spec terceiro-chave §7/§8): a chave é conferida de novo e, com a filial em
        // Produção, a NF-e do fornecedor precisa estar autorizada na SEFAZ. A recusa deixa o documento Pendente.
        // O CT-e é conferido em qualquer filial (a chave é obrigatória); a NF-e só com a regra ativa.
        var gateActive = await gate.IsActiveAsync(invoice.BranchCode);
        if (SupplierNfeKeyGuard.AppliesTo(invoice) && (invoice.TaxDocumentKind == TaxDocumentKind.Cte || gateActive))
        {
            SupplierNfeKeyGuard.Ensure(invoice, (await businessPartnerService.GetByIdAsync(invoice.CardCode))?.TaxId);
            // O CT-e não é consultado na SEFAZ (spec 2026-10-17): só a conferência local da chave.
            if (invoice.TaxDocumentKind == TaxDocumentKind.Nfe && gateActive)
                await supplierNfe.EnsureAuthorizedAsync(invoice);
        }

        // A escrituração/entrada de custódia precisa continuar batendo com o romaneio (spec 2026-10-12 §4.4).
        var lines = await db.Context.PurchaseInvoicesItems
            .Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync();

        // CT-e (spec 2026-10-17): as regras do documento valem de novo na confirmação.
        if (PurchaseInvoiceCteRules.IsCte(invoice))
            await PurchaseInvoiceCteRules.EnsureAsync(db.Context, invoice, lines);
        await StorageCustodyGuard.EnsurePurchaseAsync(db.Context, invoice, lines);

        // Amarração contábil exigida pela conta (flags do plano de contas): só ao confirmar.
        // Só na confirmação pedida pelo usuário: fluxos do sistema (NF-e autorizada, contra-nota, complemento) não travam.
        if (enforceAccountingAssignment && dimensionGuard is not null)
        {
            // Ordem estável (sem campo de ordem nas linhas): o rótulo da linha não muda entre chamadas.
            var ordered = lines.OrderBy(x => x.ItemCode).ThenBy(x => x.Key).ToList();
            await dimensionGuard.EnsureAsync(ordered, i => $"{i + 1} ({ordered[i].ItemCode})", FiscalStockPeriodGuard.StockDate(invoice));
        }

        // Spec 2026-10-17 §2: DIFAL sem a alíquota interna da UF não confirma; senão regrava o DIFAL (a UF pode ter sido cadastrada depois).
        await taxApply.RefreshDifalForConfirmAsync(invoice, lines);

        // Spec 2026-10-17: a regra do complemento de ICMS vale de novo na confirmação (a natureza ou a nota original podem
        // ter mudado desde a gravação). Não cria título (D5). O de valor revalida dentro do EnqueueForValueComplementAsync.
        if (invoice.InvoiceType == PurchaseInvoiceType.IcmsComplement)
            await taxApply.EnsureComplementAsync(invoice, lines);

        return (invoice, lines);
    }

    private async Task ConfirmCoreAsync(Guid key, string userName, bool enforceAccountingAssignment, bool adoptOnly,
        bool postsToErp)
    {
        var (invoice, lines) = await LoadForConfirmAsync(key, enforceAccountingAssignment);

        // Entrega futura (GAC-1226 parte B): a remessa precisa da NF mãe. Só na confirmação pedida pelo usuário: nenhuma
        // adoção (a da sincronização, adoptOnly, e a ConfirmAdoptedAsync) recusa por isso, porque a nota já está no SAP; e a
        // pós-NF-e não pode recusar o que a SEFAZ já autorizou.
        if (postsToErp && !adoptOnly && futureDelivery is not null)
            await futureDelivery.EnsureConfirmableAsync(invoice, lines);

        // GAC-1226 fatia 3 (spec §6.2): o documento acompanhado lança a nota no SAP. Regras do lançamento e duplicidade no
        // SAP DEPOIS das validações do Siagro e ANTES de qualquer efeito; a transação só existe para ele (o resto confirma
        // como sempre, num SaveChanges só).
        var posts = postsToErp && erp is not null && await erp.PostsOnConfirmAsync(invoice);
        // Só adoção sem lançamento no ERP (filial desligada, STANDALONE): confirmar sem a nota não é adotar.
        if (adoptOnly && !posts)
            throw new DefaultException(SapPurchaseInvoicePostService.AdoptOnlyNoLiveNoteMessage);
        if (!posts)
        {
            // P7: o aviso de nota viva de uma tentativa anterior (filial desligada depois, confirmação recusada) não vale
            // para o documento que o usuário confirma sem lançamento no ERP. Só os dois campos do aviso; no STANDALONE
            // eles são sempre nulos.
            if (SapPurchaseInvoiceSyncService.IsLiveNoteWarning(invoice.SapPendingReason))
                PurchaseInvoiceSapTracking.ClearPending(invoice);
            await ApplyEffectsAsync(invoice, lines, userName);
            await db.SaveChangesAsync();
            await RefreshInboxCoverageAsync(invoice);
            return;
        }

        await erp!.EnsureCanPostAsync(invoice, lines, adoptOnly);

        await db.BeginTransactionAsync();
        try
        {
            await ApplyEffectsAsync(invoice, lines, userName);

            // Por último: o SAP não desfaz a nota com o rollback do Siagro — nada do Siagro pode recusar depois dela.
            await erp.PostAsync(invoice, lines, userName, adoptOnly);

            await db.SaveChangesAsync();
            await db.CommitAsync();
        }
        catch (Exception e)
        {
            var posted = await erp.PostNotSavedAsync(invoice, e);
            try
            {
                await db.RollbackAsync();
            }
            catch (Exception rollback)
            {
                // A falha do rollback não esconde o erro original (nem a nota já lançada).
                logger?.LogError(rollback, "Rollback da confirmação do documento de entrada {Key} falhou.", invoice.Key);
            }

            // A nota já está no ERP e o Siagro não gravou: a mensagem de negócio (a próxima confirmação a adota). O erro
            // original foi registrado no log e no pedido por PostNotSavedAsync.
            if (posted)
                throw new DefaultException(SapPurchaseInvoicePostService.SaveFailedMessage);
            throw;
        }

        await erp.PostSavedAsync(invoice);
        await RefreshInboxCoverageAsync(invoice);
    }

    /// <summary>
    /// GAC-1226 parte B: a remessa confirmada consome a NF mãe, e a linha das duas na caixa de recebidas muda. Documento comum
    /// não consulta nada. Na adoção pela caixa (<see cref="ConfirmAdoptedAsync"/>) quem chama recalcula.
    /// </summary>
    private Task RefreshInboxCoverageAsync(PurchaseInvoice invoice) =>
        invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.None
            ? Task.CompletedTask
            : ReceivedDfeCoverageSituationCalculator.TryRefreshAndSaveAsync(db, invoice, logger);

    /// <summary>Os efeitos da confirmação no Siagro (títulos, situação, contabilidade), sem gravar.</summary>
    private async Task ApplyEffectsAsync(PurchaseInvoice invoice, List<PurchaseInvoiceItem> lines, string userName)
    {
        // Spec 2026-10-13 D11: o complemento de valor cria os títulos firmes aqui, no MESMO SaveChanges da confirmação.
        await firmSync.EnqueueForValueComplementAsync(invoice, lines, userName);

        // Spec 2026-10-17 §3: a "outra compra" cria as parcelas a pagar e os títulos de retenção, também no MESMO SaveChanges.
        // Qualquer recusa (retenção que consome a nota, credor ausente) sai antes de gravar: o documento segue Pendente.
        await otherPurchaseTitles.EnqueueAsync(invoice, lines, userName);

        invoice.InvoiceStatus = InvoiceStatus.Confirmed;
        invoice.ApprovedAt = DateTime.Now;
        invoice.ApprovedBy = userName;

        // Parte B §6.2: a mãe que volta a valer tira das remessas o aviso de NF mãe cancelada.
        if (futureDelivery is not null && invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
            await futureDelivery.ClearCancelledMotherWarningsAsync(invoice.Key);

        // GAC-1226 A1 (desenho §7.4): os vínculos de cobertura de compra Pending das linhas viram Active e pedem o firme, no
        // MESMO SaveChanges (e na transação do lançamento no SAP): recusa, falha do SAP ou da gravação desfazem junto.
        // Decide pelo dado: documento sem vínculo custa uma consulta e não muda nada.
        await PurchaseCoverageActivation.EnqueueAsync(db.Context, firmSync, invoice, lines, userName);

        // Contabilização on-line (650 itens / 660 total), no MESMO SaveChanges: LP com erro recusa a confirmação.
        if (accounting is not null)
        {
            var (itemsCtx, documentCtx) = await PurchaseInvoicePostingContext.BuildAsync(db, invoice, lines,
                PurchaseInvoicePostingContext.ConfirmEvent, FiscalStockPeriodGuard.StockDate(invoice) ?? DateTime.Today);
            await accounting.PostAsync("650", itemsCtx, userName);
            await accounting.PostAsync("660", documentCtx, userName);
        }
    }
}
