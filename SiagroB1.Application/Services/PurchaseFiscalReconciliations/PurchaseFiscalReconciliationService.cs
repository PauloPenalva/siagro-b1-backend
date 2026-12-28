using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;
using R = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationRules;

namespace SiagroB1.Application.Services.PurchaseFiscalReconciliations;

/// <summary>
/// Conciliação Fiscal de Compras (spec 2026-10-13): vínculo linha de NF do fornecedor × romaneio de compra, N:N com
/// quantidade em KG, posterior e SEM efeito em saldo. As travas de §4 moram aqui (toda gravação passa por
/// <see cref="SaveAsync"/>); a limpeza automática é do <c>PurchaseFiscalReconciliationCleanupInterceptor</c>.
/// <para>
/// GAC-1226 A1 (desenho §9/§15.3): com a cobertura fiscal de compra ligada (<see cref="PurchaseCoverageSettings"/>, só
/// SAPB1), as mesmas rotas leem e gravam os vínculos de compra (FISCAL_COVERAGE_LINKS, Side = Purchase) COM romaneio:
/// gravar cria vínculo manual, quantidade diferente estorna ("Removido na conciliação") e recria com
/// <c>ReplacesLinkKey</c>, zero e remover estornam; tudo sob a trava dos documentos, relido depois dela, num único
/// <c>SaveChanges</c>. Desligada (sem configuração, chave desligada ou STANDALONE), o caminho de antes, na tabela antiga.
/// As dependências novas são opcionais só para os testes da chave desligada: ligada, faltar uma é erro de montagem.
/// </para>
/// </summary>
public class PurchaseFiscalReconciliationService(IUnitOfWork db, FinancialDocumentsFirmSyncService firmSync,
    IConfiguration? configuration = null, NfeNumberReservationService? reservation = null,
    PurchaseCoverageCarrierResolver? carriers = null)
{
    /// <summary>Cobertura de compra ligada? Sem configuração, desligada ou STANDALONE: não (e sem consulta no STANDALONE).</summary>
    public async Task<bool> CoverageEnabledAsync() => await CoverageAsync() is not null;

    private Task<PurchaseCoverageSettings?>? _coverage;

    /// <summary>
    /// A chave é lida uma vez por instância (scoped = uma por requisição): o controller pergunta antes da permissão e a
    /// gravação reusa a mesma leitura. Única leitora da chave na conciliação.
    /// </summary>
    private Task<PurchaseCoverageSettings?> CoverageAsync() =>
        _coverage ??= PurchaseCoverageSettings.TryReadAsync(db.Context, configuration);

    public async Task<List<FiscalReconciliationTransactionDto>> ListTransactionsAsync(FiscalReconciliationFilter filter)
    {
        EnsureFilter(filter);
        return await PurchaseFiscalReconciliationQuery.LoadTransactionsAsync(db.Context, filter, await CoverageEnabledAsync());
    }

    public async Task<List<FiscalReconciliationInvoiceLineDto>> ListInvoiceLinesAsync(FiscalReconciliationFilter filter)
    {
        EnsureFilter(filter);
        return await PurchaseFiscalReconciliationQuery.LoadInvoiceLinesAsync(db.Context, filter, await CoverageEnabledAsync());
    }

    public async Task<List<FiscalReconciliationLinkDto>> ListLinksAsync(Guid transactionKey) =>
        await PurchaseFiscalReconciliationQuery.LoadLinksAsync(db.Context, [transactionKey], await CoverageEnabledAsync());

    /// <summary>
    /// Kg vinculado de um par linha × romaneio (romaneio nulo: vínculo só de contrato, que consome a linha).
    /// <c>CoversDelivery</c> falso (NF mãe de entrega futura): consome a linha, mas não o saldo do romaneio.
    /// </summary>
    private sealed record LinkedQuantity(Guid PurchaseInvoiceItemKey, Guid? StorageTransactionKey, decimal Quantity, bool CoversDelivery = true);

    private async Task<List<LinkedQuantity>> LinkedQuantitiesAsync(IReadOnlyList<Guid> invoiceItemKeys, IReadOnlyList<Guid> transactionKeys)
    {
        if (!await CoverageEnabledAsync())
            return (await PurchaseFiscalReconciliationQuery.ActiveLinks(db.Context)
                    .Where(l => invoiceItemKeys.Contains(l.PurchaseInvoiceItemKey) || transactionKeys.Contains(l.StorageTransactionKey))
                    .ToListAsync())
                .Select(l => new LinkedQuantity(l.PurchaseInvoiceItemKey, l.StorageTransactionKey, l.Quantity))
                .ToList();

        var lineKeys = invoiceItemKeys.Select(k => (Guid?)k).ToList();
        var txKeys = transactionKeys.Select(k => (Guid?)k).ToList();
        return (await PurchaseCoverageRules.Live(db.Context).AsNoTracking()
                .Where(l => lineKeys.Contains(l.PurchaseInvoiceItemKey) ||
                            (l.StorageTransactionKey != null && txKeys.Contains(l.StorageTransactionKey)))
                .Select(l => new { Line = l.PurchaseInvoiceItemKey!.Value, l.StorageTransactionKey, l.Quantity, l.Kind })
                .ToListAsync())
            .Select(l => new LinkedQuantity(l.Line, l.StorageTransactionKey, l.Quantity,
                l.Kind == PurchaseCoverageRules.DeliveryCoverageKind))
            .ToList();
    }

    public async Task<List<FiscalReconciliationPairDto>> SuggestAsync(IReadOnlyList<Guid> invoiceItemKeys, IReadOnlyList<Guid> transactionKeys)
    {
        if (invoiceItemKeys.Count == 0 || transactionKeys.Count == 0)
            throw new DefaultException("Selecione ao menos uma linha de NF e um romaneio.");

        var lines = await LoadLinesAsync(invoiceItemKeys.Distinct().ToList());
        var transactions = await LoadTransactionsAsync(transactionKeys.Distinct().ToList());
        var links = await LinkedQuantitiesAsync(invoiceItemKeys, transactionKeys);

        var plannerLines = lines.Select(l => new PlannerLine(
            l.Key, l.InvoiceType, l.IssueDate, l.TaxDocument,
            QuantityKg(l) - links.Where(x => x.PurchaseInvoiceItemKey == l.Key).Sum(x => x.Quantity))).ToList();
        var changed = await PurchaseFiscalReconciliationQuery.ChangedQuantitiesAsync(db.Context, transactions.Select(t => t.Key).ToList());
        // O estorno da troca de fornecedor/armazém nunca recebe NF; o original só oferece o que sobrou da troca.
        var plannerTransactions = transactions.Where(t => !IsChangeReturn(t)).Select(t => new PlannerTransaction(
            t.Key, t.TransactionType, t.TransactionDate, t.Code ?? "",
            t.NetWeight - changed.GetValueOrDefault(t.Key)
                - links.Where(x => x.CoversDelivery && x.StorageTransactionKey == t.Key).Sum(x => x.Quantity))).ToList();

        var suggested = PurchaseFiscalReconciliationPlanner.Suggest(plannerLines, plannerTransactions)
            .ToDictionary(p => (p.LineKey, p.TransactionKey), p => p.Quantity);

        var result = new List<FiscalReconciliationPairDto>();
        foreach (var line in lines)
        foreach (var tx in transactions.Where(t => !IsChangeReturn(t) && R.SenseMatches(line.InvoiceType, t.TransactionType)))
        {
            var current = links.Where(x => x.PurchaseInvoiceItemKey == line.Key && x.StorageTransactionKey == tx.Key).Sum(x => x.Quantity);
            var extra = suggested.GetValueOrDefault((line.Key, tx.Key));
            if (current == 0 && extra == 0) continue;

            result.Add(new FiscalReconciliationPairDto
            {
                PurchaseInvoiceItemKey = line.Key, StorageTransactionKey = tx.Key, TaxDocument = line.TaxDocument,
                TransactionCode = tx.Code, CurrentQuantity = current, Quantity = current + extra,
            });
        }

        return result;
    }

    public async Task SaveAsync(IReadOnlyList<FiscalReconciliationPairDto> pairs, string userName)
    {
        if (pairs.Count == 0)
            throw new DefaultException("Nenhum vínculo para gravar.");

        if (pairs.Any(p => p.Quantity < 0))
            throw new DefaultException("A quantidade do vínculo não pode ser negativa.");

        if (pairs.GroupBy(p => (p.PurchaseInvoiceItemKey, p.StorageTransactionKey)).Any(g => g.Count() > 1))
            throw new DefaultException("O mesmo par NF × romaneio aparece mais de uma vez.");

        if (await CoverageAsync() is { } settings)
        {
            await SaveCoverageAsync(pairs, userName, settings);
            return;
        }

        var lineKeys = pairs.Select(p => p.PurchaseInvoiceItemKey).Distinct().ToList();
        var transactionKeys = pairs.Select(p => p.StorageTransactionKey).Distinct().ToList();
        var lines = (await LoadLinesAsync(lineKeys)).ToDictionary(l => l.Key);
        var transactions = (await LoadTransactionsAsync(transactionKeys)).ToDictionary(t => t.Key);
        var contractsByTransaction = (await db.Context.PurchaseContractsAllocations.AsNoTracking()
                .Where(a => transactionKeys.Contains(a.StorageTransactionKey))
                .Select(a => new { a.StorageTransactionKey, a.PurchaseContractKey })
                .ToListAsync())
            .ToLookup(a => a.StorageTransactionKey, a => a.PurchaseContractKey);

        foreach (var pair in pairs.Where(p => p.Quantity > 0))
            EnsurePair(lines[pair.PurchaseInvoiceItemKey], transactions[pair.StorageTransactionKey], contractsByTransaction);

        // Teto da NF (D7): o que a linha já tem em OUTROS romaneios + o que este pedido grava. Rastreada: o upsert
        // abaixo altera estas mesmas instâncias.
        var existing = await db.Context.PurchaseFiscalReconciliations
            .Where(l => lineKeys.Contains(l.PurchaseInvoiceItemKey) &&
                        l.StorageTransaction!.TransactionStatus != StorageTransactionsStatus.Cancelled)
            .ToListAsync();

        foreach (var line in lines.Values)
        {
            var requested = pairs.Where(p => p.PurchaseInvoiceItemKey == line.Key).ToList();
            var others = existing
                .Where(e => e.PurchaseInvoiceItemKey == line.Key && requested.All(r => r.StorageTransactionKey != e.StorageTransactionKey))
                .Sum(e => e.Quantity);
            var total = others + requested.Sum(r => r.Quantity);
            var limit = QuantityKg(line);
            if (total > limit)
                throw new DefaultException(
                    $"A quantidade vinculada da NF {line.TaxDocument} ({total:N3} KG) passa da quantidade da linha ({limit:N3} KG).");
        }

        var removedLinks = new List<Guid>();
        var syncedLinks = new List<PurchaseFiscalReconciliation>();

        foreach (var pair in pairs)
        {
            var link = existing.FirstOrDefault(e =>
                e.PurchaseInvoiceItemKey == pair.PurchaseInvoiceItemKey && e.StorageTransactionKey == pair.StorageTransactionKey);

            if (pair.Quantity == 0)
            {
                if (link != null)
                {
                    db.Context.PurchaseFiscalReconciliations.Remove(link);
                    removedLinks.Add(link.Key);
                }
                continue;
            }

            if (link != null)
            {
                link.Quantity = pair.Quantity;
                syncedLinks.Add(link);
            }
            else
            {
                // Chave explícita: o firme aponta para ela (OriginKey) antes do SaveChanges.
                var created = new PurchaseFiscalReconciliation
                {
                    Key = Guid.NewGuid(),
                    PurchaseInvoiceItemKey = pair.PurchaseInvoiceItemKey, StorageTransactionKey = pair.StorageTransactionKey,
                    Quantity = pair.Quantity, CreatedAt = DateTime.Now, CreatedBy = userName,
                };
                db.Context.PurchaseFiscalReconciliations.Add(created);
                syncedLinks.Add(created);
            }
        }

        // Spec 2026-10-13 (títulos firmes, regras 1–7): o firme acompanha o vínculo, no MESMO SaveChanges. Recusa
        // (firme composto ou com baixa) derruba a gravação inteira.
        foreach (var key in removedLinks)
            firmSync.EnqueueRemoval(key, userName);
        foreach (var link in syncedLinks)
            await firmSync.EnqueueSyncAsync(link, userName);

        await ClearConfirmationAsync(transactionKeys);
        await db.SaveChangesAsync();
    }

    public async Task RemoveAsync(Guid linkKey, string userName)
    {
        if (await CoverageEnabledAsync())
        {
            await RemoveCoverageAsync(linkKey, userName);
            return;
        }

        var link = await db.Context.PurchaseFiscalReconciliations.FirstOrDefaultAsync(l => l.Key == linkKey)
                   ?? throw new NotFoundException("Vínculo não encontrado.");

        db.Context.PurchaseFiscalReconciliations.Remove(link);
        firmSync.EnqueueRemoval(link.Key, userName);
        await ClearConfirmationAsync([link.StorageTransactionKey]);
        await db.SaveChangesAsync();
    }

    public async Task ConfirmAsync(Guid transactionKey, string userName)
    {
        var tx = await TrackedTransactionAsync(transactionKey);
        // GAC-1226 A1: com a cobertura de compra ligada, o vínculo que conta é o de compra vivo (a tabela antiga não recebe mais escrita).
        var linked = await CoverageEnabledAsync()
            ? await PurchaseFiscalReconciliationQuery.CoverageLinks(db.Context).AnyAsync(l => l.StorageTransactionKey == transactionKey)
            : await PurchaseFiscalReconciliationQuery.ActiveLinks(db.Context).AnyAsync(l => l.StorageTransactionKey == transactionKey);
        if (!linked)
            throw new DefaultException("Vincule ao menos uma NF antes de marcar o romaneio como conciliado.");

        tx.FiscalReconciledAt = DateTime.Now;
        tx.FiscalReconciledBy = userName;
        await db.SaveChangesAsync();
    }

    public async Task UnconfirmAsync(Guid transactionKey)
    {
        var tx = await TrackedTransactionAsync(transactionKey);
        tx.FiscalReconciledAt = null;
        tx.FiscalReconciledBy = null;
        await db.SaveChangesAsync();
    }

    // ---------- GAC-1226 A1: cobertura de compra ligada ----------

    private (NfeNumberReservationService Reservation, PurchaseCoverageCarrierResolver Carriers) CoverageDependencies() =>
        (reservation ?? throw new InvalidOperationException(
             "Cobertura de compra ligada sem a trava de emissão (NfeNumberReservationService): erro de montagem."),
         carriers ?? throw new InvalidOperationException(
             "Cobertura de compra ligada sem o PurchaseCoverageCarrierResolver: erro de montagem."));

    /// <summary>
    /// Gravar com a cobertura de compra ligada (desenho §9). Trava de emissão de TODOS os documentos das linhas (na ordem
    /// das chaves, sem espera) antes de qualquer leitura de validação; relê tudo depois dela. Por par: quantidade igual à
    /// dos vínculos vivos não toca; diferente estorna os vivos ("Removido na conciliação", manual) e cria um vínculo manual
    /// com <c>ReplacesLinkKey</c>; zero só estorna. Contrato pela regra de "Decisões"; R$ proporcional à linha; validação e
    /// teto por <see cref="PurchaseCoverageLinkRules.EnsureAsync"/> (ignorando os que esta gravação estorna) mais o teto
    /// conjunto da linha (vários pares na mesma linha). Firme de cada vínculo pelo sync da cobertura; um SaveChanges.
    /// </summary>
    private async Task SaveCoverageAsync(IReadOnlyList<FiscalReconciliationPairDto> pairs, string userName, PurchaseCoverageSettings settings)
    {
        var (lockService, resolver) = CoverageDependencies();
        var context = db.Context;
        var lineKeys = pairs.Select(p => p.PurchaseInvoiceItemKey).Distinct().ToList();
        var transactionKeys = pairs.Select(p => p.StorageTransactionKey).Distinct().ToList();

        var documentKeys = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => lineKeys.Contains(l.Key!.Value))
            .Select(l => l.PurchaseInvoiceKey)
            .ToListAsync();
        if (documentKeys.Count != lineKeys.Count || documentKeys.Any(k => k == null))
            throw new NotFoundException("Linha de documento de entrada não encontrada.");

        await using var documentLocks = await PurchaseCoverageDocumentLock.LockAsync(context, lockService,
            documentKeys.Select(k => k!.Value).Distinct().ToArray());

        // Daqui em diante, só o banco depois da trava.
        var lines = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => lineKeys.Contains(l.Key!.Value))
            .ToDictionaryAsync(l => l.Key!.Value);
        if (lines.Count != lineKeys.Count)
            throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoiceKeys = lines.Values.Select(l => l.PurchaseInvoiceKey!.Value).Distinct().ToList();
        var invoices = await context.PurchaseInvoices.AsNoTracking()
            .Where(i => invoiceKeys.Contains(i.Key))
            .ToDictionaryAsync(i => i.Key);
        var transactions = (await LoadTransactionsAsync(transactionKeys)).ToDictionary(t => t.Key);
        var allocations = (await context.PurchaseContractsAllocations.AsNoTracking()
                .Where(a => transactionKeys.Contains(a.StorageTransactionKey))
                .Select(a => new { a.StorageTransactionKey, a.PurchaseContractKey })
                .ToListAsync())
            .ToLookup(a => a.StorageTransactionKey, a => a.PurchaseContractKey);

        // Vivos dos pares (pode haver mais de um por par: a conversão rateou entre contratos), recarregados para gravar.
        var nullableLines = lineKeys.Select(k => (Guid?)k).ToList();
        var nullableTransactions = transactionKeys.Select(k => (Guid?)k).ToList();
        var liveKeys = await PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => nullableLines.Contains(l.PurchaseInvoiceItemKey) && nullableTransactions.Contains(l.StorageTransactionKey))
            .Select(l => l.Key)
            .ToListAsync();
        var live = new List<FiscalCoverageLink>();
        foreach (var key in liveKeys)
            if (await FiscalCoverageManualGuard.FreshLinkAsync(context, key) is { Status: not FiscalCoverageStatus.Reversed } fresh)
                live.Add(fresh);

        var now = DateTime.Now;
        var reversed = new List<FiscalCoverageLink>();
        var created = new List<FiscalCoverageLink>();
        var resolved = new HashSet<Guid>();

        foreach (var pair in pairs)
        {
            var current = live
                .Where(l => l.PurchaseInvoiceItemKey == pair.PurchaseInvoiceItemKey && l.StorageTransactionKey == pair.StorageTransactionKey)
                .ToList();
            var quantity = decimal.Round(pair.Quantity, 3, MidpointRounding.ToEven);
            if (quantity == current.Sum(l => l.Quantity))
                continue;

            reversed.AddRange(current);
            if (quantity == 0m)
                continue;

            var line = lines[pair.PurchaseInvoiceItemKey];
            var invoice = invoices[line.PurchaseInvoiceKey!.Value];
            if (resolved.Add(invoice.Key))
            {
                PurchaseCoverageCreateLinkService.EnsureCarriesItself(await resolver.ResolveAsync(invoice));
                // Antes do contrato do romaneio: sem isso a NF mãe pediria uma alocação que não resolveria nada.
                PurchaseCoverageLinkRules.EnsureRoleAcceptsLink(invoice, withDelivery: true);
            }

            var tx = transactions[pair.StorageTransactionKey];
            var (state, _) = PurchaseCoverageRules.StateOf(invoice);
            created.Add(new FiscalCoverageLink
            {
                Key = Guid.NewGuid(),
                Side = FiscalCoverageSide.Purchase,
                PurchaseInvoiceItemKey = line.Key,
                PurchaseContractKey = ContractOf(line, tx, allocations[tx.Key]),
                StorageTransactionKey = tx.Key,
                Quantity = quantity,
                Kind = PurchaseCoverageLinkRules.KindOf(invoice),
                Origin = FiscalCoverageOrigin.Manual,
                Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
                ReplacesLinkKey = current.OrderByDescending(l => l.Quantity).FirstOrDefault()?.Key,
                CreatedAt = now,
                CreatedBy = userName,
            });
        }

        var reversedKeys = reversed.Select(l => l.Key).ToList();
        foreach (var group in created.GroupBy(l => l.PurchaseInvoiceItemKey!.Value))
            await PriceAndEnsureAsync(lines[group.Key], invoices[lines[group.Key].PurchaseInvoiceKey!.Value], group.ToList(),
                reversedKeys, settings);

        foreach (var link in reversed)
            PurchaseCoverageRules.Reverse(link, now, userName, PurchaseCoverageRules.RemovedInReconciliationReason, manually: true);
        context.FiscalCoverageLinks.AddRange(created);

        // O firme segue o vínculo, no mesmo SaveChanges: o estornado cancela o solto (composto/baixado recusa tudo).
        foreach (var link in reversed.Concat(created))
            await firmSync.EnqueueCoverageSyncAsync(link, userName);

        // Como no caminho de antes: gravar limpa a marca de conciliado dos romaneios do pedido.
        await ClearConfirmationAsync(transactionKeys);
        await SaveCoverageChangesAsync();
    }

    /// <summary>
    /// R$ de cada vínculo novo da linha pelo MESMO cálculo que o validador confere
    /// (<see cref="FiscalCoverageRules.ProportionalAmount"/>: saldo R$ × kg ÷ saldo kg; o que completa a linha leva o saldo
    /// inteiro), sobre o que a linha já cobre no banco (sem os vínculos que esta gravação estorna) mais o que esta gravação já
    /// pôs na linha. Regras e teto de cada um por <see cref="PurchaseCoverageLinkRules.EnsureAsync"/> e o teto conjunto da linha.
    /// Preço próprio (proporcional à linha inteira) divergiria do validador quando um vínculo vivo não é exatamente
    /// proporcional (resíduo da conversão, preço alterado depois) e recusaria "O valor informado…" sem o usuário digitar valor.
    /// O validador recebe o que esta gravação já pôs na linha (<c>staged</c>): sem isso conferiria contra o banco sozinho e,
    /// com muitos pares numa linha, o arredondamento encadeado passaria de 1 centavo. Linha sem saldo em R$ (vínculos
    /// anteriores levaram mais que a proporção) recusa: vínculo com R$ zero ou negativo não existe.
    /// </summary>
    private async Task PriceAndEnsureAsync(PurchaseInvoiceItem line, PurchaseInvoice invoice, List<FiscalCoverageLink> links,
        IReadOnlyCollection<Guid> reversedKeys, PurchaseCoverageSettings settings)
    {
        var context = db.Context;
        var lineKey = line.Key!.Value;
        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == line.ItemCode);
        var lineKg = PurchaseCoverageRules.LineKg(line, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(line.ItemCode ?? "", line.UnitOfMeasureCode ?? ""));
        var lineAmount = PurchaseCoverageRules.LineAmount(line);
        var (usedKg, usedAmount) = await PurchaseCoverageLinkRules.UsedAsync(context, lineKey, ignoreLinkKeys: reversedKeys);

        decimal kgSoFar = usedKg, amountSoFar = usedAmount;
        foreach (var link in links)
        {
            link.Amount = FiscalCoverageRules.ProportionalAmount(lineKg, lineAmount, kgSoFar, amountSoFar, link.Quantity);
            if (link.Amount <= 0m)
                throw new DefaultException(NoAmountBalanceMessage(invoice, link.Quantity, amountSoFar, lineAmount));

            await PurchaseCoverageLinkRules.EnsureAsync(context, invoice, line,
                new PurchaseCoverageLinkRequest(lineKey, link.PurchaseContractKey!.Value, link.StorageTransactionKey, link.Quantity, link.Amount),
                settings, ignoreLinkKeys: reversedKeys, staged: (kgSoFar - usedKg, amountSoFar - usedAmount));

            kgSoFar += link.Quantity;
            amountSoFar += link.Amount;
        }

        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, usedKg, usedAmount, kgSoFar - usedKg, amountSoFar - usedAmount);
    }

    private static readonly System.Globalization.CultureInfo PtBr = new("pt-BR");

    internal static string NoAmountBalanceMessage(PurchaseInvoice invoice, decimal kg, decimal covered, decimal lineAmount) =>
        $"Não há saldo em R$ na linha da NF " +
        $"{PurchaseFiscalReconciliationRules.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber)} " +
        $"para vincular {kg.ToString("#,##0.###", PtBr)} kg: os vínculos atuais já cobrem R$ {covered.ToString("N2", PtBr)} " +
        $"de R$ {lineAmount.ToString("N2", PtBr)}. Corrija os vínculos da linha pelo Documento de Entrada.";

    /// <summary>
    /// Contrato do vínculo (plano, "Decisões"): o da linha se o romaneio está alocado nele; senão a única alocação do
    /// romaneio; com mais de uma, recusa. Sem alocação, o da linha (a validação recusa) ou recusa.
    /// </summary>
    private static Guid ContractOf(PurchaseInvoiceItem line, StorageTransaction tx, IEnumerable<Guid> allocated)
    {
        var contracts = allocated.Distinct().ToList();
        if (line.PurchaseContractKey is { } lineContract && (contracts.Contains(lineContract) || contracts.Count == 0))
            return lineContract;

        return contracts.Count switch
        {
            1 => contracts[0],
            0 => throw new DefaultException($"O romaneio {tx.Code} não está alocado em nenhum contrato."),
            _ => throw new DefaultException(
                $"O romaneio {tx.Code} está alocado em mais de um contrato: vincule pelo Documento de Entrada, escolhendo o contrato."),
        };
    }

    /// <summary>
    /// Remover com a cobertura de compra ligada: estorna o vínculo vivo COM romaneio ("Removido na conciliação", manual),
    /// cancela o firme solto e limpa a marca de conciliado do romaneio, sob a trava do documento. Vínculo só de contrato
    /// não é desta tela: não encontrado.
    /// </summary>
    private async Task RemoveCoverageAsync(Guid linkKey, string userName)
    {
        var (lockService, _) = CoverageDependencies();
        var invoiceKey = await PurchaseFiscalReconciliationQuery.CoverageLinks(db.Context)
                             .Where(l => l.Key == linkKey)
                             .Select(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey)
                             .FirstOrDefaultAsync()
                         ?? throw new NotFoundException("Vínculo não encontrado.");

        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(lockService, invoiceKey);

        var link = await FiscalCoverageManualGuard.FreshLinkAsync(db.Context, linkKey);
        if (link is not { Side: FiscalCoverageSide.Purchase, StorageTransactionKey: { } transactionKey } ||
            link.Status == FiscalCoverageStatus.Reversed)
            throw new NotFoundException("Vínculo não encontrado.");

        PurchaseCoverageRules.Reverse(link, DateTime.Now, userName, PurchaseCoverageRules.RemovedInReconciliationReason, manually: true);
        await firmSync.EnqueueCoverageSyncAsync(link, userName);
        await ClearConfirmationAsync([transactionKey]);
        await SaveCoverageChangesAsync();
    }

    private async Task SaveCoverageChangesAsync()
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        }
    }

    private sealed record LineData(
        Guid Key, string ItemCode, string? Unit, decimal Quantity, Guid? ContractKey, string? ContractCode,
        PurchaseInvoiceType InvoiceType, InvoiceStatus InvoiceStatus, bool IsCounterNote, bool IsCustodyNote, DateTime? IssueDate,
        string TaxDocument, DocumentIssuerType IssuerType, ItemComplement? Complement);

    private async Task<List<LineData>> LoadLinesAsync(IReadOnlyCollection<Guid> keys)
    {
        var rows = await db.Context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => keys.Contains(l.Key!.Value))
            .Select(l => new
            {
                Key = l.Key!.Value, l.ItemCode, l.UnitOfMeasureCode, l.Quantity, l.PurchaseContractKey,
                ContractCode = l.PurchaseContract!.Code, l.PurchaseInvoice!.InvoiceType, l.PurchaseInvoice.InvoiceStatus,
                l.PurchaseInvoice.ProducerInvoiceKey, l.PurchaseInvoice.CustodyStorageTransactionKey, l.PurchaseInvoice.IssueDate, l.PurchaseInvoice.TaxDocumentNumber,
                l.PurchaseInvoice.TaxDocumentSeries, l.PurchaseInvoice.InvoiceNumber, l.PurchaseInvoice.IssuerType,
            })
            .ToListAsync();

        if (rows.Count != keys.Count)
            throw new NotFoundException("Linha de documento de entrada não encontrada.");

        var itemCodes = rows.Where(r => r.ItemCode != null).Select(r => r.ItemCode!).Distinct().ToList();
        var complements = await db.Context.ItemComplements.AsNoTracking()
            .Where(c => itemCodes.Contains(c.ItemCode)).ToDictionaryAsync(c => c.ItemCode);

        return rows.Select(r => new LineData(
            r.Key, r.ItemCode ?? "", r.UnitOfMeasureCode, r.Quantity, r.PurchaseContractKey, r.ContractCode,
            r.InvoiceType, r.InvoiceStatus, r.ProducerInvoiceKey != null, r.CustodyStorageTransactionKey != null, r.IssueDate,
            R.TaxDocument(r.TaxDocumentNumber, r.TaxDocumentSeries, r.InvoiceNumber), r.IssuerType,
            r.ItemCode == null ? null : complements.GetValueOrDefault(r.ItemCode))).ToList();
    }

    private async Task<List<StorageTransaction>> LoadTransactionsAsync(IReadOnlyCollection<Guid> keys)
    {
        var rows = await db.Context.StorageTransactions.AsNoTracking().Where(t => keys.Contains(t.Key)).ToListAsync();
        if (rows.Count != keys.Count)
            throw new NotFoundException("Romaneio não encontrado.");
        return rows;
    }

    private static decimal QuantityKg(LineData line) =>
        R.KgFactor(line.Unit, line.Complement) is { } factor
            ? line.Quantity * factor
            : throw new DefaultException(
                $"Cadastre o fator da unidade {line.Unit} no Complemento do Produto {line.ItemCode} para vincular a NF {line.TaxDocument}.");

    private static bool IsChangeReturn(StorageTransaction tx) => R.IsChangeReturn(tx);

    private static void EnsurePair(LineData line, StorageTransaction tx, ILookup<Guid, Guid> contractsByTransaction)
    {
        R.EnsureDocumentLinkable(line.InvoiceStatus, line.InvoiceType, line.TaxDocument);

        if (line.IssuerType == DocumentIssuerType.Own && line.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(
                $"O documento {line.TaxDocument} é de emissão própria e ainda não foi confirmado: emita/confirme antes de conciliar.");

        if (line.IsCounterNote)
            throw new DefaultException($"A NF {line.TaxDocument} é contra-nota: vincule a escrituração da NF do produtor.");

        R.EnsureNotCustodyNote(line.IsCustodyNote, line.TaxDocument);

        R.EnsureTransactionLinkable(tx, line.InvoiceType, line.TaxDocument, line.ItemCode);

        if (line.ContractKey is { } contractKey && !contractsByTransaction[tx.Key].Contains(contractKey))
            throw new DefaultException(
                $"O romaneio {tx.Code} não está alocado no contrato {line.ContractCode} da linha da NF {line.TaxDocument}.");

        _ = QuantityKg(line);
    }

    private Task ClearConfirmationAsync(IReadOnlyCollection<Guid> transactionKeys) =>
        PurchaseReconciledStamp.ClearAsync(db.Context, transactionKeys);

    private async Task<StorageTransaction> TrackedTransactionAsync(Guid key) =>
        await db.Context.StorageTransactions.FirstOrDefaultAsync(t => t.Key == key)
        ?? throw new NotFoundException("Romaneio não encontrado.");

    private static void EnsureFilter(FiscalReconciliationFilter filter)
    {
        if (string.IsNullOrWhiteSpace(filter.CardCode) || string.IsNullOrWhiteSpace(filter.ItemCode))
            throw new DefaultException("Informe o fornecedor e o produto.");
    }
}
