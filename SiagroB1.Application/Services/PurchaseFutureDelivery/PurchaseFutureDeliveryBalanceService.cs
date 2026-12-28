using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// Saldo e situação da NF mãe de entrega futura (GAC-1226 parte B, spec §8). Só lê; nada disso é gravado.
/// <list type="bullet">
/// <item>Remetido = linhas de remessa Confirmada e não cancelada que apontam a linha da mãe
/// (<see cref="PurchaseInvoiceItem.PurchaseInvoiceItemOriginKey"/>), tenham ou não vínculo com entrega.</item>
/// <item>Kg e R$ da linha são os da cobertura (<see cref="PurchaseCoverageRules"/>). O fator de kg e o arredondamento do total
/// não traduzem para SQL: lê só as colunas da conta e soma em memória.</item>
/// <item>Número fixo de consultas, seja qual for a quantidade de mães, linhas ou remessas.</item>
/// </list>
/// Os membros estáticos servem a quem já conferiu a chave da cobertura de compra ou não depende dela.
/// </summary>
public class PurchaseFutureDeliveryBalanceService(AppDbContext context, IConfiguration configuration)
{
    /// <summary>Diferença de kg, para mais ou para menos, que ainda conta como fechada.</summary>
    public const decimal KgTolerance = 0.001m;

    /// <summary>Diferença de R$, para mais ou para menos, que ainda conta como fechada.</summary>
    public const decimal AmountTolerance = 0.01m;

    public const string NotAMotherMessage = "Este documento não é uma NF mãe de entrega futura.";

    /// <summary>Saldo da NF mãe; nulo com a cobertura de compra desligada (ou em STANDALONE).</summary>
    public async Task<PurchaseFutureDeliveryBalance?> ForMotherAsync(Guid motherKey)
    {
        if (!await IsEnabledAsync())
            return null;

        if ((await BalancesAsync(context, [motherKey])).SingleOrDefault() is { } balance)
            return balance;

        throw await context.PurchaseInvoices.AsNoTracking().AnyAsync(i => i.Key == motherKey)
            ? new DefaultException(NotAMotherMessage)
            : new NotFoundException("Documento de entrada não encontrado.");
    }

    /// <summary>Saldo de cada NF mãe com vínculo vigente no contrato; vazio com a cobertura de compra desligada.</summary>
    public async Task<IReadOnlyList<PurchaseFutureDeliveryBalance>> ForContractAsync(Guid contractKey) =>
        await IsEnabledAsync() ? await ContractBalancesAsync(context, contractKey) : [];

    /// <summary>Saldo por linha das mães dadas, pela chave da linha da mãe. Não confere a chave da cobertura.</summary>
    public Task<IReadOnlyDictionary<Guid, PurchaseFutureDeliveryLineBalance>> LinesAsync(IReadOnlyCollection<Guid> motherKeys) =>
        LinesAsync(context, motherKeys);

    private async Task<bool> IsEnabledAsync() =>
        await PurchaseCoverageSettings.TryReadAsync(context, configuration) is not null;

    // ---------- leitura em lote ----------

    /// <summary>Linha da mãe já somada. <see cref="KgKnown"/> falso: a unidade dela ou de alguma remessa não tem fator de kg.</summary>
    internal sealed record LineState(Guid MotherKey, PurchaseFutureDeliveryLineBalance Balance, bool KgKnown);

    /// <summary>Linha de remessa, em qualquer situação, com os kg e R$ já calculados.</summary>
    private sealed record RemittedLine(RemittanceLineRow Row, decimal? Kg, decimal Amount);

    /// <param name="exceptRemittance">Remessa que não conta: a que está escolhendo a linha da mãe não disputa consigo mesma.</param>
    internal static async Task<IReadOnlyDictionary<Guid, PurchaseFutureDeliveryLineBalance>> LinesAsync(AppDbContext context,
        IReadOnlyCollection<Guid> motherKeys, Guid? exceptRemittance = null) =>
        (await ReadAsync(context, motherKeys, exceptRemittance: exceptRemittance)).Lines
        .ToDictionary(l => l.Balance.ItemKey, l => l.Balance);

    internal static async Task<List<LineState>> LineStatesAsync(AppDbContext context, IReadOnlyCollection<Guid> motherKeys,
        CancellationToken ct = default) =>
        (await ReadAsync(context, motherKeys, ct)).Lines;

    internal static async Task<IReadOnlyList<PurchaseFutureDeliveryBalance>> ContractBalancesAsync(AppDbContext context,
        Guid contractKey) =>
        await BalancesAsync(context, await MotherKeysOfContract(context, contractKey).ToListAsync());

    /// <summary>Saldo das mães dadas, da mais antiga para a mais nova. Chave que não é de NF mãe não volta.</summary>
    internal static async Task<IReadOnlyList<PurchaseFutureDeliveryBalance>> BalancesAsync(AppDbContext context,
        IReadOnlyCollection<Guid> motherKeys)
    {
        if (motherKeys.Count == 0)
            return [];

        var mothers = await Mothers(context, motherKeys).ToListAsync();
        if (mothers.Count == 0)
            return [];

        var keys = mothers.Select(m => m.Key).ToList();
        var (lines, remitted) = await ReadAsync(context, keys);
        var contracts = (await CoveredContractStatuses(context, keys).ToListAsync()).ToLookup(c => c.MotherKey, c => c.Status);
        var remittances = (await Remittances(context, keys).ToListAsync()).ToLookup(r => r.MotherKey);
        var linesByMother = lines.ToLookup(l => l.MotherKey);
        var remittedByDocument = remitted.ToLookup(l => (l.Row.MotherKey, l.Row.InvoiceKey));

        return mothers.OrderBy(m => m.IssueDate).ThenBy(m => m.InvoiceNumber, StringComparer.Ordinal).Select(m =>
        {
            var ofMother = linesByMother[m.Key].ToList();
            var closed = IsClosed(m, contracts[m.Key].ToList());

            return new PurchaseFutureDeliveryBalance(m.Key,
                PurchaseFutureDeliveryRules.NumberOf(m.TaxDocumentNumber, m.InvoiceNumber), SituationOf(ofMother, closed),
                m.ClosedAt is not null, m.ClosedAt, m.ClosedBy, m.ClosedReason,
                ofMother.Select(l => l.Balance).ToList(),
                remittances[m.Key].OrderBy(r => r.IssueDate).ThenBy(r => r.InvoiceNumber, StringComparer.Ordinal)
                    .Select(r => new PurchaseFutureDeliveryRemittance(r.Key,
                        PurchaseFutureDeliveryRules.NumberOf(r.TaxDocumentNumber, r.InvoiceNumber), r.IssueDate, r.Status,
                        remittedByDocument[(m.Key, r.Key)].Sum(l => l.Kg ?? 0m),
                        remittedByDocument[(m.Key, r.Key)].Sum(l => l.Amount)))
                    .ToList());
        }).ToList();
    }

    /// <summary>
    /// Não vem mais remessa: encerradas à mão, ou todos os contratos com vínculo vigente da mãe terminados. O cancelado conta como
    /// o encerrado: cancelar o contrato não estorna o vínculo. Mãe sem contrato coberto só encerra à mão.
    /// </summary>
    private static bool IsClosed(MotherRow mother, IReadOnlyCollection<ContractStatus?> coveredContracts) =>
        mother.ClosedAt is not null
        || (coveredContracts.Count > 0
            && coveredContracts.All(s => s is ContractStatus.Finished or ContractStatus.Canceled));

    /// <summary>
    /// Situação do documento pela pior linha, nesta ordem: sobra → fechada → falta com a mãe encerrada (<paramref name="closed"/>,
    /// ver <see cref="IsClosed"/>), mesmo sem nada remetido → sem remessa → em andamento.
    /// </summary>
    internal static PurchaseFutureDeliverySituation SituationOf(IReadOnlyCollection<LineState> lines, bool closed)
    {
        if (lines.Any(l => l.Balance.BalanceKg < -KgTolerance || l.Balance.BalanceAmount < -AmountTolerance))
            return PurchaseFutureDeliverySituation.PendingComplement;
        // Passada a sobra, basta não faltar além da tolerância. Sem o kg de tudo não há como dizer que fechou.
        if (lines.Count > 0 && lines.All(l =>
                l.KgKnown && l.Balance.BalanceKg <= KgTolerance && l.Balance.BalanceAmount <= AmountTolerance))
            return PurchaseFutureDeliverySituation.Complete;
        if (closed && lines.Count > 0)
            return PurchaseFutureDeliverySituation.PendingReturn;

        return lines.All(l => l.Balance is { RemittedKg: 0m, RemittedAmount: 0m })
            ? PurchaseFutureDeliverySituation.NoRemittance
            : PurchaseFutureDeliverySituation.InProgress;
    }

    private static async Task<(List<LineState> Lines, List<RemittedLine> Remitted)> ReadAsync(AppDbContext context,
        IReadOnlyCollection<Guid> motherKeys, CancellationToken ct = default, Guid? exceptRemittance = null)
    {
        if (motherKeys.Count == 0)
            return ([], []);

        var motherRows = await MotherLines(context, motherKeys).ToListAsync(ct);
        var remittanceRows = await RemittanceLines(context, motherKeys).ToListAsync(ct);
        var factors = await FiscalCoverageSummaryService.KgFactorsAsync(context,
            motherRows.Select(l => l.Value).Concat(remittanceRows.Select(l => l.Value)).Select(Unit));

        decimal? Kg(LineValue line) => PurchaseCoverageRules.LineKg(line.Quantity, factors[Unit(line)]);

        var remitted = remittanceRows.Select(r => new RemittedLine(r, Kg(r.Value), Amount(r.Value))).ToList();
        var counted = remitted.Where(l => Counts(l.Row) && l.Row.InvoiceKey != exceptRemittance).ToLookup(l => l.Row.MotherLineKey);

        var lines = motherRows
            .OrderBy(l => l.Value.ItemCode, StringComparer.Ordinal).ThenBy(l => l.Key)
            .Select(l =>
            {
                var ofLine = counted[l.Key].ToList();
                var kg = Kg(l.Value);
                var kgKnown = kg is not null && ofLine.All(r => r.Kg is not null);
                var (invoicedAmount, remittedKg, remittedAmount) =
                    (Amount(l.Value), ofLine.Sum(r => r.Kg ?? 0m), ofLine.Sum(r => r.Amount));

                return new LineState(l.MotherKey, new PurchaseFutureDeliveryLineBalance(l.Key, l.Value.ItemCode ?? string.Empty,
                    kg ?? 0m, invoicedAmount, remittedKg, remittedAmount,
                    kgKnown ? kg!.Value - remittedKg : 0m, invoicedAmount - remittedAmount), kgKnown);
            }).ToList();

        return (lines, remitted);
    }

    /// <summary>Só a remessa Confirmada consome a mãe; a NF-e que morreu na SEFAZ não, mesmo antes de o documento cancelar.</summary>
    private static bool Counts(RemittanceLineRow line) =>
        line is { Status: InvoiceStatus.Confirmed, NfeStatus: not (NfeStatus.Cancelled or NfeStatus.Denied or NfeStatus.Voided) };

    private static (string, string) Unit(LineValue line) => (line.ItemCode ?? string.Empty, line.Unit ?? string.Empty);

    /// <summary>R$ da linha pela regra da cobertura.</summary>
    private static decimal Amount(LineValue line) => PurchaseCoverageRules.LineAmount(new PurchaseInvoiceItem
    {
        Quantity = line.Quantity, UnitPrice = line.UnitPrice, ComplementAmount = line.ComplementAmount,
    });

    // ---------- consultas (estáticas para o teste de tradução) ----------

    /// <summary>O que a conta de kg e R$ de uma linha usa.</summary>
    internal sealed record LineValue(string? ItemCode, string? Unit, decimal Quantity, decimal UnitPrice, decimal ComplementAmount);

    internal sealed record MotherRow(Guid Key, string? TaxDocumentNumber, string? InvoiceNumber, DateTime? IssueDate,
        DateTime? ClosedAt, string? ClosedBy, string? ClosedReason);

    internal sealed record MotherLineRow(Guid Key, Guid MotherKey, LineValue Value);

    internal sealed record RemittanceLineRow(Guid InvoiceKey, Guid MotherKey, Guid MotherLineKey, InvoiceStatus Status,
        NfeStatus NfeStatus, LineValue Value);

    internal sealed record RemittanceRow(Guid Key, Guid MotherKey, string? TaxDocumentNumber, string? InvoiceNumber,
        DateTime? IssueDate, InvoiceStatus Status);

    internal sealed record CoveredContractRow(Guid MotherKey, ContractStatus? Status);

    internal static IQueryable<MotherRow> Mothers(AppDbContext context, IReadOnlyCollection<Guid> motherKeys) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => motherKeys.Contains(i.Key) && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
            .Select(i => new MotherRow(i.Key, i.TaxDocumentNumber, i.InvoiceNumber, i.IssueDate, i.FutureDeliveryClosedAt,
                i.FutureDeliveryClosedBy, i.FutureDeliveryClosedReason));

    internal static IQueryable<MotherLineRow> MotherLines(AppDbContext context, IReadOnlyCollection<Guid> motherKeys) =>
        context.PurchaseInvoicesItems.AsNoTracking()
            .Where(l => l.PurchaseInvoiceKey != null && motherKeys.Contains(l.PurchaseInvoiceKey.Value))
            .Select(l => new MotherLineRow(l.Key!.Value, l.PurchaseInvoiceKey!.Value,
                new LineValue(l.ItemCode, l.UnitOfMeasureCode, l.Quantity, l.UnitPrice, l.ComplementAmount)));

    /// <summary>
    /// Linhas de remessa que apontam linhas das mães, em qualquer situação: a lista de remessas mostra todas, e
    /// <see cref="Counts"/> separa as que consomem a mãe.
    /// </summary>
    internal static IQueryable<RemittanceLineRow> RemittanceLines(AppDbContext context, IReadOnlyCollection<Guid> motherKeys) =>
        from line in context.PurchaseInvoicesItems.AsNoTracking()
        join motherLine in context.PurchaseInvoicesItems on line.PurchaseInvoiceItemOriginKey equals motherLine.Key
        join invoice in context.PurchaseInvoices on line.PurchaseInvoiceKey equals (Guid?)invoice.Key
        where invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance
              && motherLine.PurchaseInvoiceKey != null && motherKeys.Contains(motherLine.PurchaseInvoiceKey.Value)
        select new RemittanceLineRow(invoice.Key, motherLine.PurchaseInvoiceKey!.Value, motherLine.Key!.Value,
            invoice.InvoiceStatus, invoice.NfeStatus,
            new LineValue(line.ItemCode, line.UnitOfMeasureCode, line.Quantity, line.UnitPrice, line.ComplementAmount));

    /// <summary>Remessas, de qualquer situação, cujo cabeçalho aponta as mães.</summary>
    internal static IQueryable<RemittanceRow> Remittances(AppDbContext context, IReadOnlyCollection<Guid> motherKeys) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.PurchaseInvoiceOriginKey != null && motherKeys.Contains(i.PurchaseInvoiceOriginKey.Value)
                        && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance)
            .Select(i => new RemittanceRow(i.Key, i.PurchaseInvoiceOriginKey!.Value, i.TaxDocumentNumber, i.InvoiceNumber,
                i.IssueDate, i.InvoiceStatus));

    /// <summary>Vínculos vigentes de NF mãe com contrato.</summary>
    private static IQueryable<FiscalCoverageLink> LiveMotherLinks(AppDbContext context) =>
        PurchaseCoverageRules.Live(context).AsNoTracking()
            .Where(l => l.Kind == FiscalCoverageKind.FutureDeliveryInvoice && l.PurchaseContractKey != null
                        && l.PurchaseInvoiceItem!.PurchaseInvoiceKey != null);

    /// <summary>As situações, sem repetição, dos contratos que cada mãe cobre.</summary>
    internal static IQueryable<CoveredContractRow> CoveredContractStatuses(AppDbContext context, IReadOnlyCollection<Guid> motherKeys) =>
        LiveMotherLinks(context)
            .Where(l => motherKeys.Contains(l.PurchaseInvoiceItem!.PurchaseInvoiceKey!.Value))
            .Select(l => new { MotherKey = l.PurchaseInvoiceItem!.PurchaseInvoiceKey!.Value, l.PurchaseContract!.Status })
            .Distinct()
            .Select(c => new CoveredContractRow(c.MotherKey, c.Status));

    internal static IQueryable<Guid> MotherKeysOfContract(AppDbContext context, Guid contractKey) =>
        LiveMotherLinks(context)
            .Where(l => l.PurchaseContractKey == contractKey)
            .Select(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey!.Value)
            .Distinct();
}
