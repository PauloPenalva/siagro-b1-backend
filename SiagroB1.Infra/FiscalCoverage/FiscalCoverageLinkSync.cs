using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Infra.FiscalCoverage;

/// <summary>
/// Vínculos automáticos da cobertura fiscal (GAC-1226 §5.3): compara, por documento de saída, os vínculos vigentes com
/// os esperados e grava a diferença no change tracker de quem está gravando. Não chama SaveChanges. Idempotente.
/// <list type="bullet">
/// <item>Documento morto (cancelado, nota cancelada no SAP, confirmação estornada) ou que virou "Sem NF": estorna todos os
/// vigentes da tabela de vínculos — as alocações já foram ou estão sendo apagadas, não servem de base.</item>
/// <item>Documento vivo: <c>Pending → Active</c> quando a NF existe; nunca volta — exceto a nota de venda cuja chave informada
/// à mão mudou nesta gravação (conferência limpa) (<see cref="FiscalCoverageRules.KeyChangedReason"/>): o vínculo é estornado e refeito Pending. Cria só para o item sem vínculo vigente
/// nem estornado à mão: o kg da linha (pelo fator da conciliação de compras) e o <c>Total</c> repartidos pelo volume
/// líquido das alocações por contrato. Devolução cria <c>Return</c> negativo apontando a entrega de origem.</item>
/// <item>Entrega movida de contrato (linhas com <c>ReallocationGroupKey</c> criadas ou apagadas nesta gravação): estorna os
/// vínculos <c>Invoice</c> vigentes da entrega nos contratos que perderam volume e os recria nas novas proporções
/// (<see cref="Move"/>).</item>
/// <item>Ajuste contábil (sem linha de NF, parte B): segue a entrega. Entrega cancelada ou com a confirmação estornada →
/// estornado com <see cref="FiscalCoverageRules.DeliveryCancelledReason"/>; par entrega+contrato que perdeu ou ganhou volume
/// na realocação → estornado com <see cref="FiscalCoverageRules.DeliveryReallocatedReason"/>, sem recriar. Gravar a NF de novo
/// não o toca.</item>
/// </list>
/// A leitura mescla banco e change tracker (valores correntes, linhas adicionadas e apagadas), para valer no meio de
/// qualquer gravação. Consultas só por chave.
/// </summary>
public static class FiscalCoverageLinkSync
{
    public const string SystemUserName = PurchaseFirmPayableRules.SystemUserName;

    /// <param name="sweep">
    /// Varredura: o documento vem do banco já cancelado (sem situação original para comparar), e os vínculos de outras NFs
    /// das entregas dele são estornados mesmo assim. Na gravação, só quando a situação muda nela.
    /// </param>
    /// <param name="onMissingKgFactor">
    /// Recuperação dos documentos antigos (<c>FiscalCoverageBackfillService</c>): o documento com alguma linha sem fator de kg
    /// não ganha vínculo novo e é avisado aqui (chave do documento, mensagem), em vez de derrubar a gravação. Nulo = recusa,
    /// como na confirmação.
    /// </param>
    public static void Apply(DbContext context, IReadOnlyCollection<Guid> invoiceKeys, DateTime startDate, string userName,
        bool sweep = false, Action<Guid, string>? onMissingKgFactor = null)
    {
        if (invoiceKeys.Count == 0)
            return;

        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        // Quem chama de fora do interceptor pode ter mudanças ainda não detectadas; daqui em diante a leitura do tracker
        // não precisa detectar de novo (o interceptor já detectou ao percorrer as entradas).
        if (autoDetect) tracker.DetectChanges();
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            Run(context, invoiceKeys.Distinct().ToList(), startDate, string.IsNullOrWhiteSpace(userName) ? SystemUserName : userName,
                sweep, onMissingKgFactor);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    /// <summary>Sem detectar mudanças: o interceptor já percorreu o tracker nesta gravação.</summary>
    internal static void ApplyDetected(DbContext context, IReadOnlyCollection<Guid> invoiceKeys, DateTime startDate, string userName)
    {
        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            Run(context, invoiceKeys.Distinct().ToList(), startDate, userName, sweep: false, onMissingKgFactor: null);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private static void Run(DbContext context, List<Guid> invoiceKeys, DateTime startDate, string userName, bool sweep,
        Action<Guid, string>? onMissingKgFactor)
    {
        var invoices = LoadInvoices(context, invoiceKeys);
        if (invoices.Count == 0)
            return;

        var now = DateTime.Now;
        var states = invoices.ToDictionary(i => i.Key, i => FiscalCoverageRules.StateOf(i, startDate));
        var moving = MovedDeliveries(context, invoices);
        var relevant = invoices
            .Where(i => states[i.Key].State != CoverageDocumentState.None || FiscalCoverageRules.ReversesLinks(states[i.Key]))
            .ToList();
        var creating = relevant.Count > 0
            ? SyncDocuments(context, relevant, states, now, userName)
            : [];

        // Só o documento que deixa de estar confirmado NESTA gravação (situação original Confirmed/Returned): o rascunho
        // salvo de novo e o já cancelado não consultam nada. A varredura pega o que escapou.
        var undelivered = invoices.Where(i => IsUndelivered(i) && (sweep || WasDelivered(context, i.Key))).Select(i => i.Key).ToList();
        if (undelivered.Count > 0)
            ReverseOtherNotesOfDeliveries(context, undelivered, now, userName);

        // A movimentação vem antes da criação: o item sem vínculo vigente não tem o que mover e é criado pela regra normal,
        // já nas proporções novas; o item com vínculo vigente não entra na criação.
        if (moving.Count > 0)
            Move(context, moving, now, userName);

        if (creating.Count > 0)
            Create(context, creating, now, userName, onMissingKgFactor);
    }

    /// <summary>
    /// Entregas movidas de contrato nesta gravação: itens de documento Normal com linhas de <c>ReallocationGroupKey</c>
    /// criadas ou apagadas, qualquer que seja a situação do documento da entrega na cobertura. A NF que cobre pode ser
    /// outra (vínculo manual, §5.4): a entrega "Sem NF" ou anterior ao início também leva os vínculos dela.
    /// </summary>
    private static List<Guid> MovedDeliveries(DbContext context, List<SalesInvoice> invoices)
    {
        var movedItemKeys = context.ChangeTracker.Entries<SalesContractAllocation>()
            .Where(e => e.State is EntityState.Added or EntityState.Deleted && e.Entity.ReallocationGroupKey != null)
            .Select(e => e.Entity.SalesInvoiceItemKey)
            .ToHashSet();
        if (movedItemKeys.Count == 0)
            return [];

        var normal = invoices.Where(i => i.InvoiceType == SalesInvoiceType.Normal).Select(i => i.Key).ToList();
        if (normal.Count == 0)
            return [];

        return LoadItems(context, normal).Select(i => i.Key!.Value).Where(movedItemKeys.Contains).ToList();
    }

    /// <summary>
    /// Documento Normal que deixou de estar confirmado (cancelado, confirmação estornada): as entregas dele não existem mais.
    /// Os vínculos de OUTRAS NFs que as cobrem ficam sem o que cobrir. Não vale para a nota da entrega cancelada no SAP com o
    /// documento confirmado nem para o "Sem NF": a mercadoria foi entregue.
    /// </summary>
    public static bool IsUndelivered(SalesInvoice invoice) =>
        invoice.InvoiceType == SalesInvoiceType.Normal
        && invoice.InvoiceStatus is (null or InvoiceStatus.Pending or InvoiceStatus.Cancelled);

    /// <summary>
    /// Estorna, com <see cref="FiscalCoverageRules.DeliveryCancelledReason"/>, os vínculos <c>Invoice</c> vigentes cujas
    /// entregas são linhas destes documentos e cuja linha que cobre é de outro documento (os do próprio documento seguem
    /// <see cref="SyncDocuments"/>, com os motivos de sempre). A NF que cobre recupera o saldo. Não é estorno à mão.
    /// </summary>
    private static bool WasDelivered(DbContext context, Guid invoiceKey) =>
        context.ChangeTracker.Entries<SalesInvoice>().FirstOrDefault(e => e.Entity.Key == invoiceKey) is { State: EntityState.Modified } entry
        && entry.Property(nameof(SalesInvoice.InvoiceStatus)).OriginalValue is InvoiceStatus.Confirmed or InvoiceStatus.Returned;

    private static void ReverseOtherNotesOfDeliveries(DbContext context, List<Guid> keys, DateTime now, string userName)
    {
        // Linhas de banco (as apagadas nesta gravação também foram entregas).
        var nullableKeys = keys.Select(k => (Guid?)k).ToList();
        var items = context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => nullableKeys.Contains(i.SalesInvoiceKey))
            .Select(i => i.Key!.Value)
            .ToList();
        if (items.Count == 0)
            return;

        var own = items.ToHashSet();
        foreach (var link in LoadDeliveryLinks(context, items).Where(l => l.SalesInvoiceItemKey is { } itemKey && !own.Contains(itemKey)))
            Reverse(context, link, now, userName, FiscalCoverageRules.DeliveryCancelledReason);

        // Ajuste contábil (parte B): sem linha de NF, segue a entrega que ajusta.
        foreach (var link in LoadAccountingAdjustments(context, items))
            Reverse(context, link, now, userName, FiscalCoverageRules.DeliveryCancelledReason);
    }

    /// <summary>Estorna os vínculos do documento morto ou "Sem NF", ativa os pendentes e devolve os itens a criar.</summary>
    private static List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State)> SyncDocuments(
        DbContext context, List<SalesInvoice> relevant,
        Dictionary<Guid, (CoverageDocumentState State, string? Reason)> states, DateTime now, string userName)
    {
        var creating = new List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State)>();
        var items = LoadItems(context, relevant.Select(i => i.Key).ToList());
        if (items.Count == 0)
            return creating;

        var links = LoadLinks(context, items.Select(i => i.Key!.Value).ToList());
        foreach (var invoice in relevant)
        {
            var (state, reason) = states[invoice.Key];
            var invoiceItems = items.Where(i => i.SalesInvoiceKey == invoice.Key).ToList();
            var invoiceLinks = links.Where(l => invoiceItems.Any(i => i.Key == l.SalesInvoiceItemKey)).ToList();

            if (FiscalCoverageRules.ReversesLinks(states[invoice.Key]))
            {
                foreach (var link in invoiceLinks.Where(l => l.Status != FiscalCoverageStatus.Reversed))
                    Reverse(context, link, now, userName, reason!);
                continue;
            }

            if (state == CoverageDocumentState.Active)
                foreach (var link in invoiceLinks.Where(l => l.Status == FiscalCoverageStatus.Pending))
                {
                    link.Status = FiscalCoverageStatus.Active;
                    context.Entry(link).DetectChanges();
                }

            // Vínculo nunca volta a Pending: a nota de venda cuja chave informada à mão mudou (a conferência no TaxPlus foi
            // limpa) e não tem outro motivo para valer deixa de contar. O vínculo vigente é estornado e refeito Pending,
            // igual, apontando o estornado; o TaxPlus precisa confirmar a chave nova.
            var reopened = new HashSet<Guid>();
            if (state == CoverageDocumentState.Pending && invoice.InvoiceType == SalesInvoiceType.Normal
                && KeyVerificationCleared(context, invoice.Key))
                foreach (var link in invoiceLinks.Where(l => l.Status == FiscalCoverageStatus.Active))
                {
                    if (link.SalesInvoiceItemKey is { } reopenedKey)
                        reopened.Add(reopenedKey);
                    Reverse(context, link, now, userName, FiscalCoverageRules.KeyChangedReason);
                    context.Set<FiscalCoverageLink>().Add(new FiscalCoverageLink
                    {
                        Key = Guid.NewGuid(),
                        SalesInvoiceItemKey = link.SalesInvoiceItemKey,
                        SalesContractKey = link.SalesContractKey,
                        DeliveryItemKey = link.DeliveryItemKey,
                        ShipmentLoadKey = link.ShipmentLoadKey,
                        Quantity = link.Quantity,
                        Amount = link.Amount,
                        Kind = link.Kind,
                        Origin = link.Origin,
                        Status = FiscalCoverageStatus.Pending,
                        CreatedAt = now,
                        CreatedBy = userName,
                        ReplacesLinkKey = link.Key,
                    });
                }

            if (invoice.InvoiceType is not (SalesInvoiceType.Normal or SalesInvoiceType.Return))
                continue;

            foreach (var item in invoiceItems.Where(i => !reopened.Contains(i.Key!.Value)))
            {
                var itemLinks = invoiceLinks.Where(l => l.SalesInvoiceItemKey == item.Key).ToList();
                // Vínculo estornado à mão continua fora enquanto a NF viver, mesmo depois de estornar e refazer a
                // confirmação: quem refaz é o usuário, pelo "Vincular saldo".
                if (itemLinks.Any(l => l.Status != FiscalCoverageStatus.Reversed || l.ReversedManually))
                {
                    AlignToSapAmount(context, invoice, item, itemLinks, now, userName);
                    continue;
                }
                creating.Add((invoice, item, state));
            }
        }

        return creating;
    }

    /// <summary>
    /// "Fiscal = valor das NFs" (GAC-1226, conferência real de 21/12/2026): a nota do SAP apareceu (ou foi lida) depois do
    /// vínculo, e o total da linha dela (<see cref="SalesInvoiceItem.SapLineTotal"/>) difere do R$ do Siagro em centavos (o
    /// SAP grava o preço com 6 casas). Só os vínculos do sistema que cobrem a linha INTEIRA pelo valor do Siagro são
    /// refeitos: estornados com <see cref="FiscalCoverageRules.SapAmountReason"/> e recriados com o mesmo kg, contrato,
    /// entrega, carga e situação, o R$ da nota do SAP repartido pelo kg. Já no valor do SAP, nada (sem estorno à toa). Com
    /// vínculo manual vigente na linha, ou com parte da linha estornada à mão, fica como está: quem decide é o usuário.
    /// </summary>
    private static void AlignToSapAmount(DbContext context, SalesInvoice invoice, SalesInvoiceItem item,
        List<FiscalCoverageLink> itemLinks, DateTime now, string userName)
    {
        if (item.SapLineTotal is not { } sapTotal)
            return;
        var live = itemLinks.Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        if (live.Count == 0 || live.Any(l => l.Origin != FiscalCoverageOrigin.System))
            return;

        var sign = invoice.InvoiceType == SalesInvoiceType.Return ? -1m : 1m;
        var current = live.Sum(l => l.Amount);
        if (current == sign * sapTotal || current != sign * item.Total)
            return;

        var weights = live.Select((l, i) => (Key: i, Weight: Math.Abs(l.Quantity))).ToList();
        if (weights.Sum(w => w.Weight) == 0)
            return;

        var parts = FiscalCoverageRules.Split(weights.Sum(w => w.Weight), sapTotal, weights);
        for (var i = 0; i < live.Count; i++)
        {
            var link = live[i];
            var status = link.Status; // lida antes do estorno
            Reverse(context, link, now, userName, FiscalCoverageRules.SapAmountReason);
            context.Set<FiscalCoverageLink>().Add(new FiscalCoverageLink
            {
                Key = Guid.NewGuid(),
                SalesInvoiceItemKey = link.SalesInvoiceItemKey,
                SalesContractKey = link.SalesContractKey,
                DeliveryItemKey = link.DeliveryItemKey,
                ShipmentLoadKey = link.ShipmentLoadKey,
                Quantity = link.Quantity,
                Amount = sign * parts[i].Amount,
                Kind = link.Kind,
                Origin = link.Origin,
                Status = status,
                CreatedAt = now,
                CreatedBy = userName,
                ReplacesLinkKey = link.Key,
            });
        }
    }

    /// <summary>A conferência da chave foi limpa NESTA gravação (a chave informada à mão mudou), não a nota que nunca foi conferida.</summary>
    private static bool KeyVerificationCleared(DbContext context, Guid invoiceKey) =>
        context.ChangeTracker.Entries<SalesInvoice>().FirstOrDefault(e => e.Entity.Key == invoiceKey) is { State: EntityState.Modified } entry
        && entry.Property(nameof(SalesInvoice.FiscalKeyVerifiedAt)) is { IsModified: true, OriginalValue: not null, CurrentValue: null };

    private static void Reverse(DbContext context, FiscalCoverageLink link, DateTime now, string userName, string reason)
    {
        link.Status = FiscalCoverageStatus.Reversed;
        link.ReversedAt = now;
        link.ReversedBy = userName;
        link.ReversalReason = reason;
        context.Entry(link).DetectChanges();
    }

    /// <summary>
    /// Entrega movida de contrato, ou a movimentação estornada (§5.3, RS5). Para cada entrega D: <c>antes(c)</c> é o volume
    /// líquido das alocações do próprio item D por contrato no banco; <c>depois(c)</c>, o mesmo com o change tracker. A
    /// devolução tem a alocação no item dela, então o que já voltou não entra em nenhum dos dois: a fração movida é a do que
    /// D ainda consome. Contrato que perde: <c>f = (antes − depois) / antes</c>; cada vínculo <c>Invoice</c> vigente da
    /// entrega nele é estornado e repartido pelo <see cref="FiscalCoverageRules.Split{TKey}"/>: <c>1 − f</c> fica, <c>f</c>
    /// vai para os contratos que ganharam, na proporção do ganho. Partes do mesmo (linha, entrega, contrato, carga, origem)
    /// viram um vínculo só; a parte do sistema soma também o vínculo do sistema vigente da mesma combinação (estornado
    /// junto: vínculo é imutável e o índice único só admite um). Sinal, origem e situação se mantêm; <c>ReplacesLinkKey</c>
    /// aponta o estornado de maior quantidade. <c>Return</c> não se move: segue a alocação do próprio item. Os vínculos à mão de
    /// ajuste fiscal (<c>Complement</c>, <c>FiscalReturn</c>) se movem como os <c>Invoice</c>, com o sinal e o tipo mantidos
    /// (a devolução fiscal segue negativa); o estornado à mão não está vigente e não volta.
    /// </summary>
    private static void Move(DbContext context, List<Guid> deliveryKeys, DateTime now, string userName)
    {
        var before = context.Set<SalesContractAllocation>().AsNoTracking()
            .Where(a => deliveryKeys.Contains(a.SalesInvoiceItemKey))
            .GroupBy(a => new { a.SalesInvoiceItemKey, a.SalesContractKey })
            .Select(g => new { g.Key.SalesInvoiceItemKey, g.Key.SalesContractKey, Volume = g.Sum(a => a.Volume) })
            .ToList();
        var after = LoadAllocations(context, deliveryKeys);
        var deliveryLinks = LoadDeliveryLinks(context, deliveryKeys);
        var accountingAdjustments = LoadAccountingAdjustments(context, deliveryKeys);

        foreach (var deliveryKey in deliveryKeys.Distinct())
        {
            // Nota avulsa de ajuste não é entrega: não tem vínculo do sistema para mover.
            if (after.Any(a => a.SalesInvoiceItemKey == deliveryKey && IsFiscalAdjustment(a)))
                continue;

            var was = before.Where(b => b.SalesInvoiceItemKey == deliveryKey)
                .ToDictionary(b => b.SalesContractKey, b => b.Volume);
            var current = after.Where(a => a.SalesInvoiceItemKey == deliveryKey)
                .GroupBy(a => a.SalesContractKey)
                .ToDictionary(g => g.Key, g => g.Sum(a => a.Volume));
            var contracts = was.Keys.Union(current.Keys).OrderBy(k => k).ToList();

            var losers = new Dictionary<Guid, decimal>();
            var gainers = new List<(Guid Contract, decimal Gain)>();
            foreach (var contract in contracts)
            {
                var b = was.GetValueOrDefault(contract);
                var a = current.GetValueOrDefault(contract);
                if (b > 0 && a < b) losers[contract] = Math.Min(1m, (b - a) / b);
                else if (a > b) gainers.Add((contract, a - b));
            }
            if (losers.Count == 0 || gainers.Count == 0)
                continue;

            // Ajuste contábil (parte B): vale pelo par entrega+contrato que apurou. O par que perdeu OU ganhou volume tem a
            // apuração mudada (o saldo dele se desloca, inclusive por vínculos fora da proporção): estornado, não se recria.
            // Só o par cujo volume não mudou fica.
            var changed = losers.Keys.Concat(gainers.Select(g => g.Contract)).ToHashSet();
            foreach (var adjustment in accountingAdjustments.Where(l => l.DeliveryItemKey == deliveryKey
                                                                         && l.Status != FiscalCoverageStatus.Reversed
                                                                         && changed.Contains(l.SalesContractKey!.Value)))
                Reverse(context, adjustment, now, userName, FiscalCoverageRules.DeliveryReallocatedReason);

            var live = deliveryLinks.Where(l => l.DeliveryItemKey == deliveryKey && l.Status != FiscalCoverageStatus.Reversed).ToList();
            var reversing = live.Where(l => losers.ContainsKey(l.SalesContractKey!.Value)).ToList();
            if (reversing.Count == 0)
                continue;

            var codes = ContractCodes(context, losers.Keys.Concat(gainers.Select(g => g.Contract)).ToList());
            var reason = FiscalCoverageRules.MovedReason(
                string.Join(", ", losers.Keys.Select(k => codes.GetValueOrDefault(k, k.ToString())).Order(StringComparer.Ordinal)),
                string.Join(", ", gainers.Select(g => codes.GetValueOrDefault(g.Contract, g.Contract.ToString())).Order(StringComparer.Ordinal)));
            var totalGain = gainers.Sum(g => g.Gain);

            // A situação de cada parte é a do vínculo de origem, lida antes do estorno.
            var parts = new List<(FiscalCoverageLink Source, FiscalCoverageStatus Status, Guid Contract, decimal Quantity, decimal Amount)>();
            foreach (var link in reversing)
            {
                var f = losers[link.SalesContractKey!.Value];
                var weights = new List<(Guid Key, decimal Weight)> { (link.SalesContractKey!.Value, 1m - f) };
                weights.AddRange(gainers.Select(g => (g.Contract, f * g.Gain / totalGain)));
                foreach (var (contract, quantity, amount) in FiscalCoverageRules.Split(link.Quantity, link.Amount, weights))
                    if (quantity != 0 || amount != 0)
                        parts.Add((link, link.Status, contract, quantity, amount));
                Reverse(context, link, now, userName, reason);
            }

            foreach (var group in parts.GroupBy(p => (p.Source.SalesInvoiceItemKey, p.Source.DeliveryItemKey, p.Contract,
                         p.Source.ShipmentLoadKey, p.Source.Origin, p.Source.Kind)))
            {
                var members = group.ToList();
                if (group.Key.Origin == FiscalCoverageOrigin.System
                    && live.FirstOrDefault(l => l.Status != FiscalCoverageStatus.Reversed
                                                && l.Origin == FiscalCoverageOrigin.System
                                                && l.Kind == group.Key.Kind
                                                && l.SalesInvoiceItemKey == group.Key.SalesInvoiceItemKey
                                                && l.SalesContractKey == group.Key.Contract
                                                && l.ShipmentLoadKey == group.Key.ShipmentLoadKey) is { } existing)
                {
                    members.Add((existing, existing.Status, existing.SalesContractKey!.Value, existing.Quantity, existing.Amount));
                    Reverse(context, existing, now, userName, reason);
                }

                // Estornar e recriar a mesma combinação na mesma gravação depende de o EF mandar o UPDATE antes do INSERT
                // (o índice único filtrado só admite um vigente do sistema). Conferido no SQL Server (GAC-1226 tarefa 4).

                var largest = members.MaxBy(m => Math.Abs(m.Source.Quantity));
                context.Set<FiscalCoverageLink>().Add(new FiscalCoverageLink
                {
                    Key = Guid.NewGuid(),
                    SalesInvoiceItemKey = group.Key.SalesInvoiceItemKey,
                    SalesContractKey = group.Key.Contract,
                    DeliveryItemKey = group.Key.DeliveryItemKey,
                    ShipmentLoadKey = group.Key.ShipmentLoadKey,
                    Quantity = members.Sum(m => m.Quantity),
                    Amount = members.Sum(m => m.Amount),
                    Kind = group.Key.Kind,
                    Origin = group.Key.Origin,
                    Status = largest.Status,
                    CreatedAt = now,
                    CreatedBy = userName,
                    ReplacesLinkKey = largest.Source.Key,
                });
            }
        }
    }

    private static void Create(DbContext context,
        List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State)> creating, DateTime now, string userName,
        Action<Guid, string>? onMissingKgFactor)
    {
        var allocations = LoadAllocations(context, creating.Select(c => c.Item.Key!.Value).ToList());

        var planned = new List<(SalesInvoice Invoice, SalesInvoiceItem Item, CoverageDocumentState State, List<(Guid Contract, decimal Weight)> Weights)>();
        foreach (var (invoice, item, state) in creating)
        {
            // Nota avulsa com efeito no contrato (natureza de operação) não é entrega: o que ela cobre é do projeto 2.
            if (allocations.Any(a => a.SalesInvoiceItemKey == item.Key && IsFiscalAdjustment(a)))
                continue;

            var isReturn = invoice.InvoiceType == SalesInvoiceType.Return;
            // Volume líquido por contrato: a NF normal cobre o que consome (+); a devolução, o que restaura (−).
            var weights = allocations
                .Where(a => a.SalesInvoiceItemKey == item.Key)
                .GroupBy(a => a.SalesContractKey)
                .Select(g => (Contract: g.Key, Weight: isReturn ? -g.Sum(a => a.Volume) : g.Sum(a => a.Volume)))
                .Where(w => w.Weight > 0)
                .OrderBy(w => w.Contract)
                .ToList();
            if (weights.Count == 0)
                continue;
            if (isReturn && item.SalesInvoiceItemOriginKey is null)
                continue;
            planned.Add((invoice, item, state, weights));
        }

        if (planned.Count == 0)
            return;

        var itemCodes = planned.Select(p => p.Item.ItemCode).Distinct().ToList();
        var complements = context.Set<ItemComplement>().AsNoTracking()
            .Where(c => itemCodes.Contains(c.ItemCode))
            .ToList()
            .ToDictionary(c => c.ItemCode, StringComparer.OrdinalIgnoreCase);

        var originLoads = LoadOriginLoads(context, planned
            .Where(p => p.Invoice.InvoiceType == SalesInvoiceType.Return)
            .Select(p => p.Item.SalesInvoiceItemOriginKey!.Value)
            .Distinct()
            .ToList());

        decimal? FactorOf(SalesInvoiceItem item) =>
            PurchaseFiscalReconciliationRules.KgFactor(item.UnitOfMeasureCode, complements.GetValueOrDefault(item.ItemCode));

        if (onMissingKgFactor is not null)
        {
            // O documento inteiro fica de fora: vínculo de metade das linhas mostraria uma cobertura parcial como se fosse a toda.
            var skipped = new HashSet<Guid>();
            foreach (var (invoice, item, _, _) in planned.Where(p => FactorOf(p.Item) is null))
                if (skipped.Add(invoice.Key))
                    onMissingKgFactor(invoice.Key, FiscalCoverageRules.MissingKgFactorMessage(item.ItemCode, item.UnitOfMeasureCode));
            planned = planned.Where(p => !skipped.Contains(p.Invoice.Key)).ToList();
        }

        foreach (var (invoice, item, state, weights) in planned)
        {
            var factor = FactorOf(item)
                         ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(item.ItemCode, item.UnitOfMeasureCode));

            var isReturn = invoice.InvoiceType == SalesInvoiceType.Return;
            var sign = isReturn ? -1m : 1m;
            var lineKg = Math.Round(item.Quantity * factor, 3, MidpointRounding.ToEven);
            var deliveryKey = isReturn ? item.SalesInvoiceItemOriginKey!.Value : item.Key!.Value;
            var loadKey = isReturn ? originLoads.GetValueOrDefault(deliveryKey) : invoice.ShipmentLoadKey;

            // R$ da nota do SAP quando ela já foi lida; senão o do Siagro (FiscalCoverageRules.LineAmount).
            foreach (var (contractKey, quantity, amount) in FiscalCoverageRules.Split(lineKg, FiscalCoverageRules.LineAmount(item), weights))
            {
                context.Set<FiscalCoverageLink>().Add(new FiscalCoverageLink
                {
                    Key = Guid.NewGuid(),
                    SalesInvoiceItemKey = item.Key!.Value,
                    SalesContractKey = contractKey,
                    DeliveryItemKey = deliveryKey,
                    ShipmentLoadKey = loadKey,
                    Quantity = sign * quantity,
                    Amount = sign * amount,
                    Kind = isReturn ? FiscalCoverageKind.Return : FiscalCoverageKind.Invoice,
                    Origin = FiscalCoverageOrigin.System,
                    Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
                    CreatedAt = now,
                    CreatedBy = userName,
                });
            }
        }
    }

    /// <summary>Documentos com os valores correntes: o rastreado vence o banco; o apagado sai.</summary>
    private static List<SalesInvoice> LoadInvoices(DbContext context, List<Guid> keys)
    {
        var tracked = context.ChangeTracker.Entries<SalesInvoice>()
            .Where(e => keys.Contains(e.Entity.Key))
            .ToList();
        var result = tracked.Where(e => e.State != EntityState.Deleted).Select(e => e.Entity).ToList();

        var missing = keys.Except(tracked.Select(e => e.Entity.Key)).ToList();
        if (missing.Count > 0)
            result.AddRange(context.Set<SalesInvoice>().AsNoTracking().Where(i => missing.Contains(i.Key)).ToList());
        return result;
    }

    /// <summary>Linhas dos documentos: banco + rastreadas (correntes), sem as apagadas.</summary>
    private static List<SalesInvoiceItem> LoadItems(DbContext context, List<Guid> invoiceKeys)
    {
        var nullableKeys = invoiceKeys.Select(k => (Guid?)k).ToList();
        var byKey = context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => nullableKeys.Contains(i.SalesInvoiceKey))
            .ToList()
            .Where(i => i.Key != null)
            .ToDictionary(i => i.Key!.Value);

        foreach (var entry in context.ChangeTracker.Entries<SalesInvoiceItem>())
        {
            if (entry.Entity.Key is not { } key)
                continue;
            if (entry.State == EntityState.Deleted)
                byKey.Remove(key);
            else if (entry.Entity.SalesInvoiceKey is { } owner && invoiceKeys.Contains(owner))
                byKey[key] = entry.Entity;
            else
                byKey.Remove(key);
        }

        return byKey.Values.ToList();
    }

    /// <summary>Vínculos das linhas, rastreados (a sincronização muda a situação deles) + os adicionados nesta gravação.</summary>
    private static List<FiscalCoverageLink> LoadLinks(DbContext context, List<Guid> itemKeys)
    {
        var nullableKeys = itemKeys.Select(k => (Guid?)k).ToList();
        var links = context.Set<FiscalCoverageLink>()
            .Where(l => l.Side == FiscalCoverageSide.Sale && nullableKeys.Contains(l.SalesInvoiceItemKey))
            .ToList();

        var known = links.Select(l => l.Key).ToHashSet();
        foreach (var entry in context.ChangeTracker.Entries<FiscalCoverageLink>())
            if (entry.State == EntityState.Added && entry.Entity.Side == FiscalCoverageSide.Sale
                && nullableKeys.Contains(entry.Entity.SalesInvoiceItemKey) && known.Add(entry.Entity.Key))
                links.Add(entry.Entity);

        return links;
    }

    /// <summary>Vínculos <c>Invoice</c> das entregas e os de ajuste fiscal à mão (<c>Complement</c>, <c>FiscalReturn</c>: seguem a
    /// entrega que cobrem, GAC-1226 §5.2); <c>Return</c> fica de fora. Rastreados + os adicionados nesta gravação; o filtro de situação é refeito
    /// sobre os valores correntes.</summary>
    private static List<FiscalCoverageLink> LoadDeliveryLinks(DbContext context, List<Guid> deliveryKeys)
    {
        var nullableKeys = deliveryKeys.Select(k => (Guid?)k).ToList();
        var links = context.Set<FiscalCoverageLink>()
            .Where(l => l.Side == FiscalCoverageSide.Sale && nullableKeys.Contains(l.DeliveryItemKey)
                        && (l.Kind == FiscalCoverageKind.Invoice || l.Kind == FiscalCoverageKind.Complement
                            || l.Kind == FiscalCoverageKind.FiscalReturn)
                        && l.Status != FiscalCoverageStatus.Reversed)
            .ToList();

        var known = links.Select(l => l.Key).ToHashSet();
        foreach (var entry in context.ChangeTracker.Entries<FiscalCoverageLink>())
            if (entry.State == EntityState.Added && entry.Entity.Side == FiscalCoverageSide.Sale
                && nullableKeys.Contains(entry.Entity.DeliveryItemKey)
                && entry.Entity.Kind is FiscalCoverageKind.Invoice or FiscalCoverageKind.Complement or FiscalCoverageKind.FiscalReturn
                && known.Add(entry.Entity.Key))
                links.Add(entry.Entity);

        return links.Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
    }

    /// <summary>
    /// Ajustes contábeis vigentes das entregas (GAC-1226 parte B, §5.3): só pelo tipo e pela entrega, sem navegar para a linha
    /// de NF (não há). Rastreados + os adicionados nesta gravação; o filtro de situação é refeito sobre os valores correntes.
    /// </summary>
    private static List<FiscalCoverageLink> LoadAccountingAdjustments(DbContext context, List<Guid> deliveryKeys)
    {
        var nullableKeys = deliveryKeys.Select(k => (Guid?)k).ToList();
        var links = context.Set<FiscalCoverageLink>()
            .Where(l => l.Side == FiscalCoverageSide.Sale && nullableKeys.Contains(l.DeliveryItemKey)
                        && l.Kind == FiscalCoverageKind.AccountingAdjustment
                        && l.Status != FiscalCoverageStatus.Reversed)
            .ToList();

        var known = links.Select(l => l.Key).ToHashSet();
        foreach (var entry in context.ChangeTracker.Entries<FiscalCoverageLink>())
            if (entry.State == EntityState.Added && entry.Entity.Side == FiscalCoverageSide.Sale
                && nullableKeys.Contains(entry.Entity.DeliveryItemKey)
                && entry.Entity.Kind == FiscalCoverageKind.AccountingAdjustment
                && known.Add(entry.Entity.Key))
                links.Add(entry.Entity);

        return links.Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
    }

    /// <summary>Código dos contratos, para o motivo do estorno.</summary>
    private static Dictionary<Guid, string> ContractCodes(DbContext context, List<Guid> keys) =>
        context.Set<SalesContract>().AsNoTracking()
            .Where(c => keys.Contains(c.Key))
            .Select(c => new { c.Key, c.Code })
            .ToList()
            .ToDictionary(c => c.Key, c => c.Code ?? c.Key.ToString());

    /// <summary>Linha do ledger gravada pela natureza de operação de uma nota avulsa (não é entrega).</summary>
    public static bool IsFiscalAdjustment(SalesContractAllocation allocation) =>
        allocation.Origin == SalesContractAllocationOrigin.FiscalAdjustment;

    /// <summary>Alocações dos itens: banco + rastreadas (correntes), sem as apagadas.</summary>
    private static List<SalesContractAllocation> LoadAllocations(DbContext context, List<Guid> itemKeys)
    {
        var byKey = context.Set<SalesContractAllocation>().AsNoTracking()
            .Where(a => itemKeys.Contains(a.SalesInvoiceItemKey))
            .ToList()
            .ToDictionary(a => a.Key);

        foreach (var entry in context.ChangeTracker.Entries<SalesContractAllocation>())
        {
            if (entry.State == EntityState.Deleted || !itemKeys.Contains(entry.Entity.SalesInvoiceItemKey))
                byKey.Remove(entry.Entity.Key);
            else
                byKey[entry.Entity.Key] = entry.Entity;
        }

        return byKey.Values.ToList();
    }

    /// <summary>Carga do documento de origem de cada entrega devolvida.</summary>
    private static Dictionary<Guid, Guid?> LoadOriginLoads(DbContext context, List<Guid> originItemKeys)
    {
        if (originItemKeys.Count == 0)
            return [];

        var nullableKeys = originItemKeys.Select(k => (Guid?)k).ToList();
        return context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => nullableKeys.Contains(i.Key))
            .Select(i => new { Key = i.Key!.Value, i.SalesInvoice!.ShipmentLoadKey })
            .ToList()
            .ToDictionary(i => i.Key, i => i.ShipmentLoadKey);
    }
}
