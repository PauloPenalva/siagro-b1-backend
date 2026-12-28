using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;
using R = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationRules;

namespace SiagroB1.Infra.Interceptors;

/// <summary>
/// Conciliação Fiscal de Compras (spec 2026-10-13 §4.2): a conciliação é posterior e NUNCA trava o fluxo. Num ponto só,
/// para todos os caminhos (6 serviços cancelam romaneio, cancelamento/exclusão da NF, SyncItems, PATCH direto):
/// <list type="bullet">
/// <item>romaneio cancelado/excluído, NF cancelada/excluída ou linha excluída → vínculos removidos e a confirmação manual
/// dos romaneios que ficaram é limpa;</item>
/// <item>documento de complemento de valor cancelado, excluído ou com a confirmação estornada → firmes das linhas cancelados ou recusa;</item>
/// <item>linha vinculada com quantidade reduzida abaixo do vinculado, UM sem conversão ou produto trocado → recusa;</item>
/// <item>linha vinculada com valor (total, frete, seguro, desconto, outras, complemento, Funrural) alterado → firme solto
/// recalculado com log, não-solto recusa; contrato trocado → recusa; natureza que deixa de gerar financeiro → firme solto
/// cancelado, não-solto recusa (revisão final C1);</item>
/// <item>documento com vínculo ativo e tipo ou emitente trocado → recusa.</item>
/// </list>
/// <paramref name="isStandalone"/> vem do modo do ERP (Program.cs): em SAPB1 a natureza (OUSG) não tem a flag
/// "gera financeiro" e conta como gera (D10). O interceptor não enxerga IUsage: lê USAGES direto, que é o que o
/// UsageService do STANDALONE lê.
/// As consultas são poucas e por chave; uma implementação síncrona atende os dois caminhos do SaveChanges.
/// <para>
/// GAC-1226 A1: com a cobertura fiscal de compra ligada (SAPB1, <see cref="PurchaseCoverageSettings"/>, lida uma vez por
/// gravação relevante), as regras acima olham os vínculos de compra (FISCAL_COVERAGE_LINKS) e a conciliação antiga não é
/// tocada: vínculo nunca é apagado — NF cancelada/excluída, romaneio cancelado e confirmação estornada ESTORNAM os vivos
/// (firme solto cancelado antes, composto recusa; a confirmação manual do romaneio é limpa); linha excluída com qualquer
/// vínculo recusa; troca de contrato da linha passa; a linha do produtor responde pelos vínculos da contranota. Ver
/// <c>ApplyCoverage</c>. Desligada (e sempre no STANDALONE), o caminho acima segue igual.
/// </para>
/// </summary>
public class PurchaseFiscalReconciliationCleanupInterceptor(bool isStandalone = true) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null) Apply(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) Apply(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Apply(DbContext context)
    {
        var cancelledTransactions = new HashSet<Guid>();
        var cancelledInvoices = new HashSet<Guid>();
        var deletedLines = new HashSet<Guid>();
        var changedLines = new List<EntityEntry<PurchaseInvoiceItem>>();
        // Spec 2026-10-13 D11: documento cujo firme de complemento de valor tem de morrer, com quem fez a operação.
        var undoneInvoices = new Dictionary<Guid, string>();
        // Revisão final (C1): cabeçalho com tipo ou emitente trocado.
        var headerChanged = new List<Guid>();
        // GAC-1226 A1 (só o caminho da chave ligada lê): quem cancelou/estornou, para o ReversedBy do vínculo.
        var coverage = new CoverageChanges();

        foreach (var entry in context.ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case StorageTransaction t when entry.State == EntityState.Deleted ||
                                               BecameCancelled(entry, nameof(StorageTransaction.TransactionStatus), StorageTransactionsStatus.Cancelled):
                    cancelledTransactions.Add(t.Key);
                    coverage.TransactionUsers[t.Key] = ModifiedUser(entry, nameof(StorageTransaction.CanceledBy));
                    break;
                case PurchaseInvoice i when entry.State == EntityState.Deleted ||
                                            BecameCancelled(entry, nameof(PurchaseInvoice.InvoiceStatus), InvoiceStatus.Cancelled):
                    cancelledInvoices.Add(i.Key);
                    undoneInvoices[i.Key] = i.CanceledBy ?? PurchaseFirmPayableRules.SystemUserName;
                    coverage.CancelledInvoiceUsers[i.Key] = ModifiedUser(entry, nameof(PurchaseInvoice.CanceledBy));
                    break;
                case PurchaseInvoice i when ConfirmationReversed(entry):
                    undoneInvoices[i.Key] = i.UpdatedBy ?? PurchaseFirmPayableRules.SystemUserName;
                    coverage.ConfirmationReversedUsers[i.Key] = ModifiedUser(entry, nameof(PurchaseInvoice.UpdatedBy));
                    if (HeaderChanged(entry)) headerChanged.Add(i.Key);
                    break;
                case PurchaseInvoice i when HeaderChanged(entry):
                    headerChanged.Add(i.Key);
                    break;
                case PurchaseInvoiceItem { Key: { } key } when entry.State == EntityState.Deleted:
                    deletedLines.Add(key);
                    break;
                case PurchaseInvoiceItem { Key: not null } item when entry.State == EntityState.Modified:
                    changedLines.Add(context.Entry(item));
                    break;
            }
        }

        if (cancelledTransactions.Count + cancelledInvoices.Count + deletedLines.Count + changedLines.Count +
            undoneInvoices.Count + headerChanged.Count == 0)
            return;

        // GAC-1226 A1 (desenho §15.3): a chave da cobertura de compra é lida uma vez, só quando há mudança que interessa.
        // Ligada, as regras olham os vínculos de compra (FISCAL_COVERAGE_LINKS) e a conciliação antiga não é tocada;
        // desligada (e sempre no STANDALONE), segue o caminho de antes, intocado.
        if (PurchaseCoverageSettings.TryRead(context, isSapB1: !isStandalone) is not null)
        {
            ApplyCoverage(context, coverage, cancelledTransactions, cancelledInvoices, deletedLines, changedLines,
                undoneInvoices, headerChanged);
            return;
        }

        var links = context.Set<PurchaseFiscalReconciliation>();

        foreach (var invoiceKey in headerChanged)
            EnsureHeaderEditKeepsLinks(links, invoiceKey);

        foreach (var line in changedLines)
            EnsureLineEditKeepsLinks(context, links, line);

        // Revisão final (C1): o firme acompanha a linha conciliada. Linha de NF que está sendo cancelada fica com a
        // limpeza abaixo; vínculo removido neste mesmo SaveChanges não conta.
        var removedLinks = context.ChangeTracker.Entries<PurchaseFiscalReconciliation>()
            .Where(e => e.State == EntityState.Deleted)
            .Select(e => e.Entity.Key)
            .ToHashSet();
        foreach (var line in changedLines.Where(l => l.Entity.PurchaseInvoiceKey is not { } k || !cancelledInvoices.Contains(k)))
            SyncFirmsWithLineEdit(context, links, line, removedLinks, cancelledTransactions);

        CancelValueComplementFirms(context, undoneInvoices);

        if (cancelledTransactions.Count + cancelledInvoices.Count + deletedLines.Count == 0)
            return;

        if (cancelledInvoices.Count > 0)
            deletedLines.UnionWith(context.Set<PurchaseInvoiceItem>().AsNoTracking()
                .Where(l => l.PurchaseInvoiceKey != null && cancelledInvoices.Contains(l.PurchaseInvoiceKey.Value))
                .Select(l => l.Key!.Value)
                .ToList());

        var doomed = links
            .Where(l => cancelledTransactions.Contains(l.StorageTransactionKey) || deletedLines.Contains(l.PurchaseInvoiceItemKey))
            .ToList();
        if (doomed.Count == 0)
            return;

        // Spec 2026-10-13 (títulos firmes, regra 7): o firme solto do vínculo é cancelado; o composto (ou com dação ou
        // encontro de contas) recusa a operação inteira — antes de remover qualquer vínculo.
        PurchaseFirmPayableRules.CancelLooseFirms(
            context, doomed.Select(l => l.Key).ToList(), PurchaseFirmPayableRules.SystemUserName);

        links.RemoveRange(doomed);

        var touched = doomed.Select(l => l.StorageTransactionKey).Where(k => !cancelledTransactions.Contains(k)).Distinct().ToList();
        ClearReconciledStamps(context, touched);
    }

    /// <summary>Limpa a confirmação manual da conciliação (FiscalReconciledAt/By) dos romaneios dados que a têm.</summary>
    private static void ClearReconciledStamps(DbContext context, List<Guid> transactionKeys) =>
        PurchaseReconciledStamp.Clear(context, transactionKeys);

    /// <summary>D11: o firme do complemento de valor segue o documento (cancelado, excluído ou com a confirmação estornada).</summary>
    private static void CancelValueComplementFirms(DbContext context, Dictionary<Guid, string> undoneInvoices)
    {
        if (undoneInvoices.Count == 0)
            return;

        var invoiceKeys = undoneInvoices.Keys.ToList();
        var linesByInvoice = context.Set<PurchaseInvoiceItem>().AsNoTracking()
            .Where(l => l.PurchaseInvoiceKey != null && invoiceKeys.Contains(l.PurchaseInvoiceKey.Value))
            .Select(l => new { InvoiceKey = l.PurchaseInvoiceKey!.Value, LineKey = l.Key!.Value })
            .ToList()
            .GroupBy(l => l.InvoiceKey);

        foreach (var group in linesByInvoice)
            PurchaseFirmPayableRules.CancelValueComplementFirms(
                context, group.Select(l => l.LineKey).ToList(), undoneInvoices[group.Key]);
    }

    // ---------- GAC-1226 A1: cobertura de compra ligada ----------

    /// <summary>Quem fez cada fato que estorna vínculos (vale só com a chave ligada).</summary>
    private sealed class CoverageChanges
    {
        public Dictionary<Guid, string> TransactionUsers { get; } = new();
        public Dictionary<Guid, string> CancelledInvoiceUsers { get; } = new();
        public Dictionary<Guid, string> ConfirmationReversedUsers { get; } = new();
    }

    /// <summary>Usuário carimbado nesta gravação (propriedade alterada e preenchida); senão "Sistema".</summary>
    private static string ModifiedUser(EntityEntry entry, string property)
    {
        if (entry.State != EntityState.Modified) return PurchaseFirmPayableRules.SystemUserName;
        var p = entry.Property(property);
        return p.IsModified && p.CurrentValue is string user && !string.IsNullOrWhiteSpace(user)
            ? user
            : PurchaseFirmPayableRules.SystemUserName;
    }

    /// <summary>
    /// Cobertura de compra ligada (GAC-1226 A1, desenho §7.2/§15.3). Vínculo nunca é apagado:
    /// <list type="bullet">
    /// <item>linha excluída com qualquer vínculo (mesmo estornado: a FK é Restrict) → recusa;</item>
    /// <item>documento cancelado/excluído → vínculos vivos estornados "NF cancelada"; romaneio cancelado/excluído →
    /// "Entrega cancelada"; confirmação estornada → "Confirmação estornada". O firme solto de cada um é cancelado antes;
    /// composto ou baixado recusa a gravação inteira;</item>
    /// <item>cabeçalho (tipo, emitente), produto, quantidade abaixo do vinculado ou unidade sem fator com vínculo vivo → recusa;
    /// contrato da linha trocado → passa (o contrato que vale é o do vínculo);</item>
    /// <item>natureza ou valor da linha → o firme de cada vínculo vivo segue a linha base (a do produtor, no vínculo da
    /// contranota), como no caminho antigo.</item>
    /// </list>
    /// Vínculos estornados aqui são gravados pelo mesmo SaveChanges (carregados rastreados neste contexto).
    /// </summary>
    private void ApplyCoverage(DbContext context, CoverageChanges coverage, HashSet<Guid> cancelledTransactions,
        HashSet<Guid> cancelledInvoices, HashSet<Guid> deletedLines, List<EntityEntry<PurchaseInvoiceItem>> changedLines,
        Dictionary<Guid, string> undoneInvoices, List<Guid> headerChanged)
    {
        EnsureDeletedLinesHaveNoLinks(context, deletedLines);

        var reversals = CoverageReversals(context, coverage, cancelledTransactions);
        // Fora das travas e do recálculo: os que esta gravação estorna e os já estornados em memória (outro caminho).
        var leaving = reversals.Keys
            .Concat(context.ChangeTracker.Entries<FiscalCoverageLink>()
                .Where(e => e.Entity.Status == FiscalCoverageStatus.Reversed)
                .Select(e => e.Entity.Key))
            .ToHashSet();

        foreach (var invoiceKey in headerChanged)
            EnsureHeaderEditKeepsCoverage(context, invoiceKey, leaving);

        foreach (var line in changedLines)
            EnsureLineEditKeepsCoverage(context, line, leaving);

        foreach (var line in changedLines.Where(l => l.Entity.PurchaseInvoiceKey is not { } k || !cancelledInvoices.Contains(k)))
            SyncCoverageFirmsWithLineEdit(context, line, leaving);

        CancelValueComplementFirms(context, undoneInvoices);

        DeletePlansOfCancelledInvoices(context, coverage.CancelledInvoiceUsers.Keys);

        if (reversals.Count == 0)
            return;

        // Regra 7: composto ou baixado recusa a gravação inteira, antes de qualquer firme ou vínculo mudar.
        foreach (var firm in PurchaseFirmPayableRules.ActiveFirmsOf(context, reversals.Keys.ToList()))
            PurchaseFirmPayableRules.EnsureLoose(context, firm);

        foreach (var group in reversals.Values.GroupBy(r => r.User))
            PurchaseFirmPayableRules.CancelLooseFirms(context, group.Select(r => r.Link.Key).ToList(), group.Key);

        var now = DateTime.Now;
        foreach (var (link, reason, user) in reversals.Values)
            PurchaseCoverageRules.Reverse(link, now, user, reason, manually: false);

        // Como no caminho antigo: o romaneio que perdeu cobertura perde a confirmação manual da conciliação; o que está
        // sendo cancelado nesta gravação fica como está.
        ClearReconciledStamps(context, reversals.Values
            .Select(r => r.Link.StorageTransactionKey)
            .OfType<Guid>()
            .Where(k => !cancelledTransactions.Contains(k))
            .Distinct()
            .ToList());
    }

    /// <summary>
    /// Revisão final I1: a NF do produtor cancelada (ou excluída) leva os planos de cobertura das linhas dela. Sem isso o
    /// plano ficaria para sempre, travando a exclusão do contrato e o desligamento da chave até alguém removê-lo à mão.
    /// </summary>
    private static void DeletePlansOfCancelledInvoices(DbContext context, IEnumerable<Guid> cancelledInvoices)
    {
        var invoiceKeys = cancelledInvoices.ToList();
        if (invoiceKeys.Count == 0)
            return;

        context.Set<PurchaseCoveragePlan>().RemoveRange(PlansOfInvoices(context, invoiceKeys).ToList());
    }

    /// <summary>Planos de cobertura da linha (sem rastreio). Só LINQ traduzível.</summary>
    internal static IQueryable<PurchaseCoveragePlan> PlansOfLine(DbContext context, Guid lineKey) =>
        context.Set<PurchaseCoveragePlan>().AsNoTracking().Where(p => p.PurchaseInvoiceItemKey == lineKey);

    /// <summary>Planos de cobertura das linhas dos documentos, RASTREADOS (para remover). Só LINQ traduzível.</summary>
    internal static IQueryable<PurchaseCoveragePlan> PlansOfInvoices(DbContext context, List<Guid> invoiceKeys) =>
        context.Set<PurchaseCoveragePlan>()
            .Where(p => p.PurchaseInvoiceItem!.PurchaseInvoiceKey != null &&
                        invoiceKeys.Contains(p.PurchaseInvoiceItem.PurchaseInvoiceKey.Value));

    /// <summary>Linha excluída com qualquer vínculo de compra, em qualquer situação: recusa.</summary>
    private static void EnsureDeletedLinesHaveNoLinks(DbContext context, HashSet<Guid> deletedLines)
    {
        if (deletedLines.Count == 0)
            return;

        var keys = deletedLines.Select(k => (Guid?)k).ToList();
        // Também a linha do produtor cuja contranota carrega o vínculo (mesmo predicado da guarda de serviço).
        var linked = context.Set<FiscalCoverageLink>().AsNoTracking()
            .Any(l => l.Side == FiscalCoverageSide.Purchase &&
                      (keys.Contains(l.PurchaseInvoiceItemKey) || keys.Contains(l.PurchaseInvoiceItem!.ProducerInvoiceItemKey)));
        if (linked)
            throw new DefaultException(PurchaseCoverageDeleteGuard.LineMessage);
    }

    /// <summary>
    /// Vínculos vivos a estornar, RASTREADOS, com motivo e usuário. Um vínculo atingido por mais de um fato fica com o
    /// primeiro: documento cancelado, depois confirmação estornada, depois romaneio cancelado.
    /// </summary>
    private static Dictionary<Guid, (FiscalCoverageLink Link, string Reason, string User)> CoverageReversals(
        DbContext context, CoverageChanges coverage, HashSet<Guid> cancelledTransactions)
    {
        var result = new Dictionary<Guid, (FiscalCoverageLink, string, string)>();

        void Add(IEnumerable<FiscalCoverageLink> links, string reason, Func<FiscalCoverageLink, string> user)
        {
            // O banco disse "vivo"; a cópia rastreada pode já ter sido estornada nesta gravação.
            foreach (var link in links.Where(l => l.Status != FiscalCoverageStatus.Reversed))
                result.TryAdd(link.Key, (link, reason, user(link)));
        }

        // Vínculos vivos das linhas dos documentos, rastreados (só o vínculo; a linha não entra no change tracker).
        void AddOfInvoices(Dictionary<Guid, string> users, string reason)
        {
            if (users.Count == 0)
                return;

            var invoiceKeys = users.Keys.ToList();
            var rows = PurchaseCoverageRules.Live(context)
                .Where(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey != null &&
                            invoiceKeys.Contains(l.PurchaseInvoiceItem.PurchaseInvoiceKey.Value))
                .Select(l => new { Link = l, InvoiceKey = l.PurchaseInvoiceItem!.PurchaseInvoiceKey!.Value })
                .ToList();
            var invoiceOf = rows.ToDictionary(r => r.Link.Key, r => r.InvoiceKey);
            Add(rows.Select(r => r.Link), reason, l => users[invoiceOf[l.Key]]);
        }

        AddOfInvoices(coverage.CancelledInvoiceUsers, FiscalCoverageRules.CancelledReason);
        AddOfInvoices(coverage.ConfirmationReversedUsers, FiscalCoverageRules.ConfirmationReversedReason);

        if (cancelledTransactions.Count > 0)
        {
            var transactionKeys = cancelledTransactions.ToList();
            var links = PurchaseCoverageRules.Live(context)
                .Where(l => l.StorageTransactionKey != null && transactionKeys.Contains(l.StorageTransactionKey.Value))
                .ToList();
            Add(links, FiscalCoverageRules.DeliveryCancelledReason,
                l => coverage.TransactionUsers[l.StorageTransactionKey!.Value]);
        }

        return result;
    }

    /// <summary>Kg cobertos por vínculos vivos e/ou planos de cobertura da linha (re-revisão: a linha pode ter só plano).</summary>
    private static string CoverageQuantityRefusal(decimal coveredKg) =>
        $"A linha da NF tem {coveredKg:N3} KG em vínculos ou planos de cobertura; estorne os vínculos ou remova os planos antes de reduzir a quantidade ou trocar a unidade.";

    /// <summary>
    /// R1: tipo ou emitente trocado com vínculo vivo numa linha do documento ou, sendo ele a NF do produtor, numa linha de
    /// contranota que aponta para uma linha dele (a base do firme desses vínculos é o produtor).
    /// </summary>
    private static void EnsureHeaderEditKeepsCoverage(DbContext context, Guid invoiceKey, HashSet<Guid> leaving)
    {
        var linked = PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey == invoiceKey ||
                        l.PurchaseInvoiceItem.ProducerInvoiceItem!.PurchaseInvoiceKey == invoiceKey)
            .Select(l => l.Key)
            .ToList()
            .Any(k => !leaving.Contains(k));
        if (linked)
            throw new DefaultException(
                "Documento com vínculo de cobertura fiscal: estorne os vínculos antes de alterar o tipo ou o emitente.");
    }

    /// <summary>
    /// R2/R3: produto trocado, quantidade abaixo do vinculado ou unidade sem fator com vínculo vivo na linha ou, sendo ela
    /// a linha do produtor, nas linhas de contranota que apontam para ela. Mesma ordem do caminho antigo.
    /// Revisão final I1: o plano de cobertura da linha do produtor conta no teto de kg junto dos vínculos vivos (o plano
    /// vira vínculo na contranota com o kg que tem); a troca de produto continua olhando só os vínculos.
    /// </summary>
    private static void EnsureLineEditKeepsCoverage(DbContext context, EntityEntry<PurchaseInvoiceItem> entry, HashSet<Guid> leaving)
    {
        if (!LineShapeModified(entry))
            return;

        var key = entry.Entity.Key!.Value;
        var live = PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => l.PurchaseInvoiceItemKey == key || l.PurchaseInvoiceItem!.ProducerInvoiceItemKey == key)
            .Select(l => new { l.Key, l.Quantity })
            .ToList()
            .Where(l => !leaving.Contains(l.Key))
            .ToList();
        // Os planos que esta mesma gravação apaga não contam.
        var removedPlans = context.ChangeTracker.Entries<PurchaseCoveragePlan>()
            .Where(e => e.State == EntityState.Deleted)
            .Select(e => e.Entity.Key)
            .ToHashSet();
        var planned = PlansOfLine(context, key)
            .Select(p => new { p.Key, p.Quantity })
            .ToList()
            .Where(p => !removedPlans.Contains(p.Key))
            .Sum(p => p.Quantity);
        if (live.Count == 0 && planned == 0m)
            return;

        if (live.Count > 0 && ProductChanged(entry))
            throw new DefaultException(
                "A linha da NF tem vínculo de cobertura fiscal; estorne os vínculos antes de trocar o produto.");

        var linked = live.Sum(l => l.Quantity) + planned;
        if (!CoversKg(KgFactorOf(context, entry.Entity), entry.Entity, linked))
            throw new DefaultException(CoverageQuantityRefusal(linked));
    }

    /// <summary>
    /// R5/R6: natureza ou valor da linha alterados. A linha é a BASE do firme dos vínculos dela (se não for contranota) e
    /// dos vínculos das linhas de contranota que apontam para ela (ProducerInvoiceItemKey, Tarefa 5). Natureza sem
    /// financeiro cancela o firme solto; valor recalcula o solto com log; não-solto recusa. Troca de contrato não recusa.
    /// Base sem fator de kg (ex.: complemento removido depois do vínculo) recusa com a mensagem da R3: o firme não fica velho.
    /// </summary>
    private void SyncCoverageFirmsWithLineEdit(DbContext context, EntityEntry<PurchaseInvoiceItem> entry, HashSet<Guid> leaving)
    {
        var usageChanged = UsageChanged(entry);
        var line = entry.Entity;
        var valueChanged = ValueChanged(entry);

        if (!usageChanged && !valueChanged)
            return;

        var key = line.Key!.Value;
        // Linha de contranota não é base de nada: o firme dos vínculos dela segue a linha do produtor.
        var isBaseOfOwnLinks = line.ProducerInvoiceItemKey == null;
        var based = LinksBasedOnLine(context, key, isBaseOfOwnLinks)
            .ToList()
            .Where(l => PurchaseFirmPayableRules.LinkCarriesFirm(l.Role, l.Kind, l.StorageTransactionKey != null) &&
                        !leaving.Contains(l.Key))
            .Select(l => (l.Key, l.Quantity))
            .ToList();
        if (based.Count == 0)
            return;

        var userName = UserOf(context, line.PurchaseInvoiceKey);

        if (CancelFirmsWhenNatureStopsFinancial(context, line, usageChanged, based.Select(l => l.Key).ToList(), userName))
            return;

        if (!valueChanged)
            return;

        var factor = KgFactorOf(context, line)
                     ?? throw new DefaultException(CoverageQuantityRefusal(based.Sum(l => l.Quantity)));
        RecalculateFirms(context, line, factor, based, userName);
    }

    /// <summary>Vínculo vigente cuja base de valor é a linha editada, com o que decide se ele tem firme.</summary>
    internal sealed record BasedLink(
        Guid Key, decimal Quantity, FiscalCoverageKind Kind, Guid? StorageTransactionKey, PurchaseFutureDeliveryRole Role);

    /// <summary>
    /// Vínculos vigentes que têm a linha como base: os das contranotas dela e, se <paramref name="ownLinks"/>, os próprios.
    /// O papel é o do documento da linha do vínculo. Só LINQ traduzível.
    /// </summary>
    internal static IQueryable<BasedLink> LinksBasedOnLine(DbContext context, Guid lineKey, bool ownLinks) =>
        PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => (ownLinks && l.PurchaseInvoiceItemKey == lineKey) ||
                        l.PurchaseInvoiceItem!.ProducerInvoiceItemKey == lineKey)
            .Select(l => new BasedLink(l.Key, l.Quantity, l.Kind, l.StorageTransactionKey,
                l.PurchaseInvoiceItem!.PurchaseInvoice!.FutureDeliveryRole));

    // ---------- blocos comuns aos dois caminhos (chave ligada e desligada) ----------

    /// <summary>Quantidade, produto ou unidade marcados como alterados: o gatilho das travas de linha.</summary>
    private static bool LineShapeModified(EntityEntry<PurchaseInvoiceItem> entry) =>
        entry.Property(x => x.Quantity).IsModified || entry.Property(x => x.ItemCode).IsModified ||
        entry.Property(x => x.UnitOfMeasureCode).IsModified;

    private static bool ProductChanged(EntityEntry<PurchaseInvoiceItem> entry)
    {
        var item = entry.Property(x => x.ItemCode);
        return item.IsModified && !string.Equals(item.OriginalValue, item.CurrentValue, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Fator de kg da unidade da linha pelo complemento do produto; null quando não há conversão.</summary>
    private static decimal? KgFactorOf(DbContext context, PurchaseInvoiceItem line)
    {
        var complement = context.Set<ItemComplement>().AsNoTracking().FirstOrDefault(c => c.ItemCode == line.ItemCode);
        return R.KgFactor(line.UnitOfMeasureCode, complement);
    }

    /// <summary>A linha, em kg, ainda cobre o vinculado (unidade sem fator nunca cobre).</summary>
    private static bool CoversKg(decimal? factor, PurchaseInvoiceItem line, decimal linkedKg) =>
        factor is { } f && line.Quantity * f >= linkedKg;

    private static bool UsageChanged(EntityEntry<PurchaseInvoiceItem> entry)
    {
        var usage = entry.Property(x => x.UsageCode);
        return usage.IsModified && usage.OriginalValue != usage.CurrentValue;
    }

    /// <summary>
    /// Valor que move o firme: total, Funrural, quantidade ou unidade. GrandTotal e FunruralValue são derivados (sem
    /// coluna): compara os da cópia com os valores originais.
    /// </summary>
    private static bool ValueChanged(EntityEntry<PurchaseInvoiceItem> entry)
    {
        var original = (PurchaseInvoiceItem)entry.OriginalValues.ToObject();
        var line = entry.Entity;
        return original.GrandTotal != line.GrandTotal || original.FunruralValue != line.FunruralValue ||
               original.Quantity != line.Quantity ||
               !string.Equals(original.UnitOfMeasureCode, line.UnitOfMeasureCode, StringComparison.Ordinal);
    }

    /// <summary>Natureza trocada que deixa de gerar financeiro: cancela o firme solto dos vínculos (não-solto recusa).</summary>
    private bool CancelFirmsWhenNatureStopsFinancial(
        DbContext context, PurchaseInvoiceItem line, bool usageChanged, List<Guid> linkKeys, string userName)
    {
        if (!usageChanged || CreatesFinancialDocument(context, line.UsageCode))
            return false;

        PurchaseFirmPayableRules.CancelLooseFirms(context, linkKeys, userName, PurchaseFirmPayableRules.NatureWithoutFinancialReason);
        return true;
    }

    /// <summary>Regra 4/6: recalcula o firme solto de cada vínculo sobre a linha base (log no NetAmount; não-solto recusa).</summary>
    private static void RecalculateFirms(DbContext context, PurchaseInvoiceItem line, decimal factor,
        IEnumerable<(Guid Key, decimal Quantity)> links, string userName)
    {
        var lineKg = line.Quantity * factor;
        foreach (var link in links)
        foreach (var firm in PurchaseFirmPayableRules.ActiveFirmsOf(context, [link.Key]))
        {
            var amount = PurchaseFirmPayableRules.Amount(link.Quantity, lineKg, line.GrandTotal, line.FunruralValue);
            PurchaseFirmPayableRules.RecalculateLooseFirm(context, firm, amount, userName);
        }
    }

    /// <summary>Estorno da confirmação: Confirmed → Pending (PurchaseInvoicesReverseConfirmService).</summary>
    private static bool ConfirmationReversed(EntityEntry entry)
    {
        if (entry.State != EntityState.Modified) return false;
        var p = entry.Property(nameof(PurchaseInvoice.InvoiceStatus));
        return p.IsModified && Equals(p.OriginalValue, InvoiceStatus.Confirmed) && Equals(p.CurrentValue, InvoiceStatus.Pending);
    }

    private static bool BecameCancelled<TStatus>(EntityEntry entry, string property, TStatus cancelled) where TStatus : struct, Enum
    {
        if (entry.State != EntityState.Modified) return false;
        var p = entry.Property(property);
        return p.IsModified && Equals(p.CurrentValue, cancelled) && !Equals(p.OriginalValue, cancelled);
    }

    /// <summary>Tipo ou emitente trocado: o sentido e o fornecedor dos vínculos deixariam de casar com os romaneios.</summary>
    private static bool HeaderChanged(EntityEntry entry)
    {
        if (entry.State != EntityState.Modified) return false;
        var type = entry.Property(nameof(PurchaseInvoice.InvoiceType));
        var card = entry.Property(nameof(PurchaseInvoice.CardCode));
        return (type.IsModified && !Equals(type.OriginalValue, type.CurrentValue)) ||
               (card.IsModified && !string.Equals((string?)card.OriginalValue, (string?)card.CurrentValue, StringComparison.Ordinal));
    }

    private static void EnsureHeaderEditKeepsLinks(DbSet<PurchaseFiscalReconciliation> links, Guid invoiceKey)
    {
        var linked = links.AsNoTracking().Any(l =>
            l.PurchaseInvoiceItem!.PurchaseInvoiceKey == invoiceKey &&
            l.StorageTransaction!.TransactionStatus != StorageTransactionsStatus.Cancelled);
        if (linked)
            throw new DefaultException(
                "Documento conciliado a romaneio: desfaça a conciliação antes de alterar o tipo ou o emitente.");
    }

    /// <summary>
    /// Revisão final (C1): linha vinculada editada depois do vínculo. Contrato trocado recusa sempre; natureza que deixa
    /// de gerar financeiro cancela o firme solto (não-solto recusa, S1/P1); valor alterado recalcula o firme solto pela
    /// regra 4, com log (não-solto recusa). Lê os valores finais da entidade: vale para qualquer caminho de gravação.
    /// </summary>
    private void SyncFirmsWithLineEdit(
        DbContext context, DbSet<PurchaseFiscalReconciliation> links, EntityEntry<PurchaseInvoiceItem> entry,
        HashSet<Guid> removedLinks, HashSet<Guid> cancelledTransactions)
    {
        var contract = entry.Property(x => x.PurchaseContractKey);
        var contractChanged = contract.IsModified && contract.OriginalValue != contract.CurrentValue;
        var usageChanged = UsageChanged(entry);
        var line = entry.Entity;
        var valueChanged = ValueChanged(entry);

        if (!contractChanged && !usageChanged && !valueChanged)
            return;

        var key = line.Key!.Value;
        var active = links.AsNoTracking()
            .Where(l => l.PurchaseInvoiceItemKey == key && l.StorageTransaction!.TransactionStatus != StorageTransactionsStatus.Cancelled)
            .Select(l => new { l.Key, l.Quantity, l.StorageTransactionKey })
            .ToList()
            .Where(l => !removedLinks.Contains(l.Key) && !cancelledTransactions.Contains(l.StorageTransactionKey))
            .ToList();
        if (active.Count == 0)
            return;

        if (contractChanged)
            throw new DefaultException("Linha conciliada a romaneio: desfaça a conciliação antes de trocar o contrato.");

        var userName = UserOf(context, line.PurchaseInvoiceKey);

        if (CancelFirmsWhenNatureStopsFinancial(context, line, usageChanged, active.Select(l => l.Key).ToList(), userName))
            return;

        if (!valueChanged)
            return;

        var factor = KgFactorOf(context, line);
        if (factor is null)
            return; // Só sem vínculo ativo chega aqui sem fator: EnsureLineEditKeepsLinks recusa a UM sem conversão.

        RecalculateFirms(context, line, factor.Value, active.Select(l => (l.Key, l.Quantity)), userName);
    }

    /// <summary>D10: "gera financeiro" da natureza; SAPB1 conta como gera; linha sem natureza não gera.</summary>
    private bool CreatesFinancialDocument(DbContext context, int? usageCode)
    {
        if (usageCode is not { } code) return false;
        if (!isStandalone) return true;
        return context.Set<Usage>().AsNoTracking()
            .Where(u => u.Code == code)
            .Select(u => u.CreatesFinancialDocument)
            .FirstOrDefault();
    }

    /// <summary>
    /// Quem alterou: o UpdatedBy do documento quando carimbado nesta gravação (PurchaseInvoicesUpdateService). A edição
    /// só da linha (PATCH em PurchaseInvoicesItems) não carimba o documento: fica "Sistema".
    /// </summary>
    private static string UserOf(DbContext context, Guid? invoiceKey)
    {
        var invoice = context.ChangeTracker.Entries<PurchaseInvoice>().FirstOrDefault(e => e.Entity.Key == invoiceKey);
        if (invoice is { State: EntityState.Modified } && invoice.Property(x => x.UpdatedBy).IsModified &&
            !string.IsNullOrWhiteSpace(invoice.Entity.UpdatedBy))
            return invoice.Entity.UpdatedBy!;
        return PurchaseFirmPayableRules.SystemUserName;
    }

    private static void EnsureLineEditKeepsLinks(DbContext context, DbSet<PurchaseFiscalReconciliation> links, EntityEntry<PurchaseInvoiceItem> entry)
    {
        if (!LineShapeModified(entry))
            return;

        var key = entry.Entity.Key!.Value;
        var linked = links.AsNoTracking()
            .Where(l => l.PurchaseInvoiceItemKey == key && l.StorageTransaction!.TransactionStatus != StorageTransactionsStatus.Cancelled)
            .Sum(l => (decimal?)l.Quantity) ?? 0m;
        if (linked == 0)
            return;

        if (ProductChanged(entry))
            throw new DefaultException(
                "A linha da NF está vinculada a romaneios na Conciliação Fiscal de Compras; desvincule antes de trocar o produto.");

        if (!CoversKg(KgFactorOf(context, entry.Entity), entry.Entity, linked))
            throw new DefaultException(
                $"A linha da NF tem {linked:N3} KG vinculados a romaneios; desvincule na Conciliação Fiscal de Compras antes de reduzir a quantidade ou trocar a unidade.");
    }
}
