using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// Leitura da cobertura fiscal da compra (GAC-1226 A1, Tarefa 15): a seção "Cobertura fiscal" do Documento de Entrada, os
/// contratos e as entregas que uma linha pode cobrir e a visão do contrato (§12). Só lê, nunca grava.
/// <list type="bullet">
/// <item>Com a chave desligada (ou em STANDALONE) nada além da configuração é consultado: <c>Enabled = false</c>, listas vazias.</item>
/// <item>Número fixo de consultas por chamada, todas agrupadas por chave (sem consulta por linha, vínculo ou entrega). O que o
/// SQL Server não traduz — <see cref="PurchaseInvoiceItem.Total"/>, o fator de kg, o sinal pelo tipo da NF, as listas de
/// números — é calculado em memória depois de materializar.</item>
/// <item>Kg e R$ dos vínculos são sempre positivos; o sinal (devolução negativa) só aparece na visão do contrato.</item>
/// <item>O que é oferecido espelha o que <see cref="PurchaseCoverageLinkRules.EnsureAsync"/> aceita: fornecedor, aprovado, produto,
/// alocação no contrato, sentido e tipo do romaneio.</item>
/// <item>Coberto, pendente e saldo (contrato e entregas) contam só <see cref="PurchaseCoverageRules.DeliveryCoverageKind"/>; o
/// disponível da linha conta todos os vínculos, e as listas mostram todos, com o <c>Kind</c>.</item>
/// </list>
/// </summary>
public class PurchaseCoverageSummaryService(AppDbContext context, IConfiguration configuration, PurchaseCoverageCarrierResolver carriers)
{
    public const string CarrierNone = "None";

    // ---------------------------------------------------------------- consultas (internas: o teste de SQL as traduz)

    /// <summary>Vínculo de compra como a tela mostra, com os dados do documento e do contrato que o SQL já traz.</summary>
    internal sealed class LinkRow
    {
        public Guid Key { get; init; }
        public Guid? PurchaseInvoiceItemKey { get; init; }
        public Guid? PurchaseInvoiceKey { get; init; }
        public string? InvoiceNumber { get; init; }
        public string? TaxDocumentNumber { get; init; }
        public string? TaxDocumentSeries { get; init; }
        public PurchaseInvoiceType? InvoiceType { get; init; }
        public Guid? PurchaseContractKey { get; init; }
        public string? ContractCode { get; init; }
        public Guid? StorageTransactionKey { get; init; }
        public string? StorageTransactionCode { get; init; }
        public decimal Quantity { get; init; }
        public decimal Amount { get; init; }
        public FiscalCoverageKind Kind { get; init; }
        public FiscalCoverageStatus Status { get; init; }
        public FiscalCoverageOrigin Origin { get; init; }
        public DateTime CreatedAt { get; init; }
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime? ReversedAt { get; init; }
        public string? ReversedBy { get; init; }
        public string? ReversalReason { get; init; }
        public Guid? ReplacesLinkKey { get; init; }

        /// <summary>Devolução cobre no sentido contrário: kg e R$ saem do contrato.</summary>
        public decimal Sign => InvoiceType == PurchaseInvoiceType.Return ? -1m : 1m;
    }

    internal sealed class PlanRow
    {
        public Guid Key { get; init; }
        public Guid PurchaseInvoiceItemKey { get; init; }
        public Guid PurchaseContractKey { get; init; }
        public string? ContractCode { get; init; }
        public Guid? StorageTransactionKey { get; init; }
        public string? StorageTransactionCode { get; init; }
        public decimal Quantity { get; init; }
        public decimal Amount { get; init; }
        public DateTime CreatedAt { get; init; }
        public string CreatedBy { get; init; } = string.Empty;
    }

    /// <summary>Soma de kg e R$ por linha da NF.</summary>
    internal sealed class LineTotals
    {
        public Guid LineKey { get; init; }
        public decimal Quantity { get; init; }
        public decimal Amount { get; init; }
    }

    internal sealed class FirmRow
    {
        public Guid LinkKey { get; init; }
        public string Code { get; init; } = string.Empty;
        public DateTime? CreatedAt { get; init; }
    }

    internal sealed class ContractOptionRow
    {
        public Guid Key { get; init; }
        public string Code { get; init; } = string.Empty;
        public string ItemCode { get; init; } = string.Empty;
    }

    internal sealed class AllocationRow
    {
        public Guid StorageTransactionKey { get; init; }
        public string? Code { get; init; }
        public DateTime? Date { get; init; }
        public StorageTransactionType Type { get; init; }
        public decimal Volume { get; init; }
    }

    /// <summary>Vínculos do lado da compra (inclusive os estornados), sem rastreamento.</summary>
    internal static IQueryable<FiscalCoverageLink> PurchaseLinks(AppDbContext c) =>
        c.FiscalCoverageLinks.AsNoTracking().Where(l => l.Side == FiscalCoverageSide.Purchase);

    internal static IQueryable<LinkRow> LinkRows(IQueryable<FiscalCoverageLink> links) =>
        links.Select(l => new LinkRow
        {
            Key = l.Key,
            PurchaseInvoiceItemKey = l.PurchaseInvoiceItemKey,
            PurchaseInvoiceKey = l.PurchaseInvoiceItem!.PurchaseInvoiceKey,
            InvoiceNumber = l.PurchaseInvoiceItem!.PurchaseInvoice!.InvoiceNumber,
            TaxDocumentNumber = l.PurchaseInvoiceItem!.PurchaseInvoice!.TaxDocumentNumber,
            TaxDocumentSeries = l.PurchaseInvoiceItem!.PurchaseInvoice!.TaxDocumentSeries,
            InvoiceType = l.PurchaseInvoiceItem!.PurchaseInvoice!.InvoiceType,
            PurchaseContractKey = l.PurchaseContractKey,
            ContractCode = l.PurchaseContract!.Code,
            StorageTransactionKey = l.StorageTransactionKey,
            StorageTransactionCode = l.StorageTransaction!.Code,
            Quantity = l.Quantity,
            Amount = l.Amount,
            Kind = l.Kind,
            Status = l.Status,
            Origin = l.Origin,
            CreatedAt = l.CreatedAt,
            CreatedBy = l.CreatedBy,
            ReversedAt = l.ReversedAt,
            ReversedBy = l.ReversedBy,
            ReversalReason = l.ReversalReason,
            ReplacesLinkKey = l.ReplacesLinkKey,
        });

    internal static IQueryable<LinkRow> LinksOfLines(AppDbContext c, IReadOnlyCollection<Guid> lineKeys) =>
        LinkRows(PurchaseLinks(c).Where(l => l.PurchaseInvoiceItemKey != null && lineKeys.Contains(l.PurchaseInvoiceItemKey.Value)));

    internal static IQueryable<LinkRow> LinksOfContract(AppDbContext c, Guid contractKey) =>
        LinkRows(PurchaseLinks(c).Where(l => l.PurchaseContractKey == contractKey));

    /// <summary>Vínculos vivos (ativos e pendentes) do contrato que cobrem as entregas dadas.</summary>
    internal static IQueryable<LinkRow> LiveLinksOfDeliveries(AppDbContext c, Guid contractKey, IReadOnlyCollection<Guid> transactionKeys) =>
        LinkRows(PurchaseCoverageRules.LiveDeliveryCoverage(c).AsNoTracking()
            .Where(l => l.PurchaseContractKey == contractKey
                        && l.StorageTransactionKey != null && transactionKeys.Contains(l.StorageTransactionKey.Value)));

    /// <summary>Kg e R$ vivos (ativos e pendentes) por linha, de qualquer natureza: o mesmo recorte de <see cref="PurchaseCoverageLinkRules.UsedAsync"/>.</summary>
    internal static IQueryable<LineTotals> LinkedByLine(AppDbContext c, IReadOnlyCollection<Guid> lineKeys) =>
        PurchaseCoverageRules.Live(c).AsNoTracking()
            .Where(l => l.PurchaseInvoiceItemKey != null && lineKeys.Contains(l.PurchaseInvoiceItemKey.Value))
            .GroupBy(l => l.PurchaseInvoiceItemKey!.Value)
            .Select(g => new LineTotals { LineKey = g.Key, Quantity = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) });

    internal static IQueryable<LineTotals> PlannedByLine(AppDbContext c, IReadOnlyCollection<Guid> lineKeys) =>
        c.PurchaseCoveragePlans.AsNoTracking()
            .Where(p => lineKeys.Contains(p.PurchaseInvoiceItemKey))
            .GroupBy(p => p.PurchaseInvoiceItemKey)
            .Select(g => new LineTotals { LineKey = g.Key, Quantity = g.Sum(p => p.Quantity), Amount = g.Sum(p => p.Amount) });

    internal static IQueryable<PlanRow> PlansOfLines(AppDbContext c, IReadOnlyCollection<Guid> lineKeys) =>
        c.PurchaseCoveragePlans.AsNoTracking()
            .Where(p => lineKeys.Contains(p.PurchaseInvoiceItemKey))
            .Select(p => new PlanRow
            {
                Key = p.Key,
                PurchaseInvoiceItemKey = p.PurchaseInvoiceItemKey,
                PurchaseContractKey = p.PurchaseContractKey,
                ContractCode = p.PurchaseContract!.Code,
                StorageTransactionKey = p.StorageTransactionKey,
                StorageTransactionCode = p.StorageTransaction!.Code,
                Quantity = p.Quantity,
                Amount = p.Amount,
                CreatedAt = p.CreatedAt,
                CreatedBy = p.CreatedBy,
            });

    /// <summary>Título firme não cancelado gerado por cada vínculo (a chave de origem do firme é a do vínculo).</summary>
    internal static IQueryable<FirmRow> FirmsOfLinks(AppDbContext c, IReadOnlyCollection<Guid> linkKeys) =>
        c.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation && d.OriginKey != null
                        && linkKeys.Contains(d.OriginKey.Value) && d.Status != FinancialDocumentStatus.Canceled)
            .Select(d => new FirmRow { LinkKey = d.OriginKey!.Value, Code = d.Code, CreatedAt = d.CreatedAt });

    /// <summary>Contratos que <see cref="PurchaseCoverageLinkRules.EnsureAsync"/> aceita: do fornecedor (ou do mesmo dono), aprovados e, se a configuração exige, do mesmo produto.</summary>
    internal static IQueryable<ContractOptionRow> OfferedContracts(AppDbContext c, IReadOnlyCollection<string> owners, string? itemCode, bool requireSameItem)
    {
        var contracts = c.PurchaseContracts.AsNoTracking()
            .Where(k => owners.Contains(k.CardCode) && k.Status == ContractStatus.Approved);
        if (requireSameItem)
            contracts = contracts.Where(k => k.ItemCode == itemCode);
        return contracts.Select(k => new ContractOptionRow { Key = k.Key, Code = k.Code, ItemCode = k.ItemCode });
    }

    /// <summary>
    /// Alocações do contrato. Com <paramref name="types"/>, só as que o vínculo aceita (tipo e sentido, não cancelado, não
    /// estorno de troca, mesmo produto); sem, todas (visão do contrato).
    /// </summary>
    internal static IQueryable<AllocationRow> AllocationRows(AppDbContext c, Guid contractKey,
        IReadOnlyCollection<StorageTransactionType>? types = null, string? itemCode = null)
    {
        var allocations = c.PurchaseContractsAllocations.AsNoTracking().Where(a => a.PurchaseContractKey == contractKey);
        if (types is not null)
            allocations = allocations.Where(a =>
                types.Contains(a.StorageTransaction!.TransactionType)
                && a.StorageTransaction.TransactionStatus != StorageTransactionsStatus.Cancelled
                && !(a.StorageTransaction.TransactionType == StorageTransactionType.PurchaseReturn
                     && a.StorageTransaction.PurchaseTransactionChangeKey != null)
                && a.StorageTransaction.ItemCode == itemCode);

        return allocations.Select(a => new AllocationRow
        {
            StorageTransactionKey = a.StorageTransactionKey,
            Code = a.StorageTransaction!.Code,
            Date = a.StorageTransaction.TransactionDate,
            Type = a.StorageTransaction.TransactionType,
            Volume = a.Volume,
        });
    }

    // ---------------------------------------------------------------- Documento de Entrada

    /// <summary>
    /// A seção do documento. Quem carrega a cobertura define as linhas: a própria NF (<c>Self</c> e <c>Plan</c>) ou a contranota
    /// (<c>CounterNote</c>, só leitura). Documento que nunca carrega cobertura (cancelado, complemento, custódia) volta
    /// <c>Carrier = None</c> com a recusa em <c>Refusal</c>, nunca erro.
    /// </summary>
    public async Task<PurchaseCoverageInvoiceDto> ForInvoiceAsync(Guid invoiceKey)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(context, configuration) is null)
            return new PurchaseCoverageInvoiceDto();

        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");

        // Antes de quem carrega: a NF mãe cancelada não carrega cobertura, mas o saldo dela continua à vista.
        var futureDelivery = await FutureDeliveryOfAsync(invoice);

        PurchaseCoverageCarrier carrier;
        try
        {
            carrier = await carriers.ResolveAsync(invoice);
        }
        catch (DefaultException e)
        {
            return new PurchaseCoverageInvoiceDto { Enabled = true, Carrier = CarrierNone, Refusal = e.Message, FutureDelivery = futureDelivery };
        }

        var carrierKey = carrier.CounterNoteKey ?? invoice.Key;
        var lines = await context.PurchaseInvoicesItems.AsNoTracking()
            .Where(i => i.PurchaseInvoiceKey == carrierKey)
            .OrderBy(i => i.NfeItemNumber).ThenBy(i => i.ItemName)
            .ToListAsync();
        var lineKeys = lines.Select(l => l.Key!.Value).ToList();

        var itemCodes = lines.Where(l => l.ItemCode != null).Select(l => l.ItemCode!).Distinct().ToList();
        var complements = await context.ItemComplements.AsNoTracking().Where(c => itemCodes.Contains(c.ItemCode)).ToListAsync();
        var contractKeys = lines.Where(l => l.PurchaseContractKey != null).Select(l => l.PurchaseContractKey!.Value).Distinct().ToList();
        var contractCodes = await context.PurchaseContracts.AsNoTracking()
            .Where(k => contractKeys.Contains(k.Key))
            .Select(k => new { k.Key, k.Code })
            .ToDictionaryAsync(k => k.Key, k => k.Code);

        var linked = (await LinkedByLine(context, lineKeys).ToListAsync()).ToDictionary(t => t.LineKey);
        var planned = (await PlannedByLine(context, lineKeys).ToListAsync()).ToDictionary(t => t.LineKey);
        var links = await LinksOfLines(context, lineKeys).ToListAsync();
        var plans = await PlansOfLines(context, lineKeys).ToListAsync();
        var firms = await FirmCodesAsync(links.Select(l => l.Key).ToList());

        var dto = new PurchaseCoverageInvoiceDto
        {
            Enabled = true,
            Carrier = carrier.Kind.ToString(),
            CounterNoteKey = carrier.CounterNoteKey,
            CounterNoteNumber = carrier.CounterNoteNumber,
            FutureDelivery = futureDelivery,
        };

        foreach (var line in lines)
        {
            var kg = PurchaseCoverageRules.LineKg(line, complements.FirstOrDefault(c => c.ItemCode == line.ItemCode));
            var amount = PurchaseCoverageRules.LineAmount(line);
            var (linkedKg, linkedAmount) = (
                (linked.GetValueOrDefault(line.Key!.Value)?.Quantity ?? 0m) + (planned.GetValueOrDefault(line.Key!.Value)?.Quantity ?? 0m),
                (linked.GetValueOrDefault(line.Key!.Value)?.Amount ?? 0m) + (planned.GetValueOrDefault(line.Key!.Value)?.Amount ?? 0m));

            dto.Lines.Add(new PurchaseCoverageLineDto
            {
                PurchaseInvoiceItemKey = line.Key!.Value,
                ItemCode = line.ItemCode ?? string.Empty,
                ItemName = line.ItemName ?? string.Empty,
                UnitOfMeasureCode = line.UnitOfMeasureCode ?? string.Empty,
                QuantityKg = kg,
                Amount = amount,
                LinkedQuantity = linkedKg,
                LinkedAmount = linkedAmount,
                // Sem fator de kg a linha não recebe vínculo: nada disponível.
                AvailableQuantity = kg is { } lineKg ? Math.Max(0m, lineKg - linkedKg) : 0m,
                AvailableAmount = kg is null ? 0m : Math.Max(0m, amount - linkedAmount),
                PurchaseContractKey = line.PurchaseContractKey,
                ContractCode = line.PurchaseContractKey is { } contractKey ? contractCodes.GetValueOrDefault(contractKey) : null,
            });
        }

        dto.Links = links.OrderBy(l => l.CreatedAt).Select(l => ToDto(l, firms.GetValueOrDefault(l.Key))).ToList();
        dto.Plans = plans.OrderBy(p => p.CreatedAt).Select(p => new PurchaseCoveragePlanDto
        {
            Key = p.Key,
            PurchaseInvoiceItemKey = p.PurchaseInvoiceItemKey,
            PurchaseContractKey = p.PurchaseContractKey,
            ContractCode = p.ContractCode ?? string.Empty,
            StorageTransactionKey = p.StorageTransactionKey,
            StorageTransactionCode = p.StorageTransactionCode,
            Quantity = p.Quantity,
            Amount = p.Amount,
            CreatedAt = p.CreatedAt,
            CreatedBy = p.CreatedBy,
        }).ToList();

        return dto;
    }

    // ---------------------------------------------------------------- o que a linha pode cobrir

    /// <summary>Contratos que a linha pode cobrir. Vazio com a chave desligada ou quando a NF não recebe vínculo direto (recusada ou na contranota).</summary>
    public async Task<List<PurchaseCoverageContractOptionDto>> LinkableContractsAsync(Guid lineKey)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(context, configuration) is not { } settings)
            return [];

        var (invoice, line) = await LineWithInvoiceAsync(lineKey);
        if (!await CanCarryAsync(invoice))
            return [];

        var owners = await PurchaseFiscalReconciliationQuery.OwnerCardCodesAsync(context, invoice.CardCode);
        var contracts = await OfferedContracts(context, owners.ToList(), line.ItemCode, settings.RequireSameItem).ToListAsync();

        return contracts
            .Select(k => new PurchaseCoverageContractOptionDto
            {
                PurchaseContractKey = k.Key,
                Code = k.Code,
                ItemCode = k.ItemCode,
                IsLineContract = line.PurchaseContractKey == k.Key,
            })
            .OrderByDescending(k => k.IsLineContract).ThenBy(k => k.Code, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Romaneios alocados no contrato que a linha pode cobrir (tipo, sentido e produto), com alocado, coberto e saldo. Vazio quando
    /// o contrato seria recusado (outro fornecedor, não aprovado, outro produto) ou o documento não recebe vínculo direto.
    /// </summary>
    public async Task<List<PurchaseCoverageDeliveryDto>> LinkableDeliveriesAsync(Guid lineKey, Guid purchaseContractKey)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(context, configuration) is not { } settings)
            return [];

        var (invoice, line) = await LineWithInvoiceAsync(lineKey);
        if (!await CanCarryAsync(invoice))
            return [];

        var contract = await context.PurchaseContracts.AsNoTracking().FirstOrDefaultAsync(k => k.Key == purchaseContractKey);
        if (contract is null || contract.Status != ContractStatus.Approved)
            return [];

        var owners = await PurchaseFiscalReconciliationQuery.OwnerCardCodesAsync(context, invoice.CardCode);
        if (!owners.Contains(contract.CardCode)
            || (settings.RequireSameItem && !string.Equals(contract.ItemCode, line.ItemCode, StringComparison.OrdinalIgnoreCase)))
            return [];

        var types = PurchaseFiscalReconciliationRules.LinkableTypes
            .Where(t => PurchaseFiscalReconciliationRules.SenseMatches(invoice.InvoiceType, t)).ToList();
        if (types.Count == 0)
            return [];

        var allocations = await AllocationRows(context, purchaseContractKey, types, line.ItemCode).ToListAsync();
        var transactionKeys = allocations.Select(a => a.StorageTransactionKey).Distinct().ToList();
        var links = transactionKeys.Count == 0 ? [] : await LiveLinksOfDeliveries(context, purchaseContractKey, transactionKeys).ToListAsync();

        return Deliveries(allocations, links, await KgFactorAsync(contract));
    }

    // ---------------------------------------------------------------- visão do contrato (§12)

    /// <summary>
    /// Contratado, entregue, coberto, pendente e saldo do contrato, em kg e R$. Entregue = soma das alocações (com o sinal delas);
    /// coberto e pendente = vínculos vivos <c>Active</c> e <c>Pending</c> do contrato, negativos quando a NF é de devolução, sem
    /// os da NF mãe de entrega futura (as remessas dela cobrem as mesmas mercadorias; ela só aparece na lista de vínculos);
    /// saldo = entregue − coberto. Quantidades do contrato em unidade comercial passam a kg pelo fator do produto; R$ só com
    /// contrato em R$, preço padrão e fator conhecidos (senão, saldo só em kg). Com a chave desligada: tudo zerado e sem listas.
    /// </summary>
    public async Task<PurchaseCoverageContractDto> ForContractAsync(Guid purchaseContractKey)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(context, configuration) is null)
            return new PurchaseCoverageContractDto { PurchaseContractKey = purchaseContractKey };

        var contract = await context.PurchaseContracts.AsNoTracking().FirstOrDefaultAsync(k => k.Key == purchaseContractKey)
                       ?? throw new NotFoundException("Contrato de compra não encontrado.");
        var factor = await KgFactorAsync(contract);

        var allocations = await AllocationRows(context, purchaseContractKey).ToListAsync();
        var links = await LinksOfContract(context, purchaseContractKey).ToListAsync();
        var firms = await FirmCodesAsync(links.Select(l => l.Key).ToList());

        var covering = links
            .Where(l => l.Status != FiscalCoverageStatus.Reversed && l.Kind == PurchaseCoverageRules.DeliveryCoverageKind)
            .ToList();
        decimal Qty(FiscalCoverageStatus status) => covering.Where(l => l.Status == status).Sum(l => l.Sign * l.Quantity);
        decimal Amt(FiscalCoverageStatus status) => covering.Where(l => l.Status == status).Sum(l => l.Sign * l.Amount);

        var delivered = Kg(allocations.Sum(a => a.Volume), factor);
        var covered = Qty(FiscalCoverageStatus.Active);
        var coveredAmount = Amt(FiscalCoverageStatus.Active);

        // R$ do entregue = kg × preço por kg; multiplica antes de dividir para não perder casas no preço por kg.
        var priced = contract is { StandardCurrency: CurrencyType.Brl, StandardPrice: > 0m } && factor is > 0m;
        decimal? deliveredAmount = priced
            ? decimal.Round(delivered * contract.StandardPrice / factor!.Value, 2, MidpointRounding.ToEven)
            : null;

        return new PurchaseCoverageContractDto
        {
            PurchaseContractKey = purchaseContractKey,
            ContractedQuantity = Kg(contract.TotalVolume, factor),
            DeliveredQuantity = delivered,
            CoveredQuantity = covered,
            PendingQuantity = Qty(FiscalCoverageStatus.Pending),
            BalanceQuantity = delivered - covered,
            ContractOnlyQuantity = covering.Where(l => l.StorageTransactionKey == null).Sum(l => l.Sign * l.Quantity),
            PricePerKg = priced ? decimal.Round(contract.StandardPrice / factor!.Value, 6, MidpointRounding.ToEven) : null,
            DeliveredAmount = deliveredAmount,
            CoveredAmount = coveredAmount,
            PendingAmount = Amt(FiscalCoverageStatus.Pending),
            BalanceAmount = deliveredAmount - coveredAmount,
            Deliveries = Deliveries(allocations, covering, factor),
            Links = links.OrderBy(l => l.CreatedAt).Select(l => ToDto(l, firms.GetValueOrDefault(l.Key))).ToList(),
            FutureDelivery = await PurchaseFutureDeliveryBalanceService.ContractBalancesAsync(context, purchaseContractKey),
        };
    }

    // ---------------------------------------------------------------- apoio

    /// <summary>Na NF mãe, o saldo dela; na remessa, o da NF mãe que ela aponta. Nos outros documentos não consulta nada.</summary>
    private async Task<PurchaseFutureDeliveryBalance?> FutureDeliveryOfAsync(PurchaseInvoice invoice)
    {
        Guid? motherKey = invoice.FutureDeliveryRole switch
        {
            PurchaseFutureDeliveryRole.Mother => invoice.Key,
            PurchaseFutureDeliveryRole.Remittance => invoice.PurchaseInvoiceOriginKey,
            _ => null,
        };
        return motherKey is { } key
            ? (await PurchaseFutureDeliveryBalanceService.BalancesAsync(context, [key])).SingleOrDefault()
            : null;
    }

    /// <summary>Kg do contrato: a quantidade na unidade dele vezes o fator. Sem fator, a quantidade fica como está.</summary>
    private static decimal Kg(decimal quantity, decimal? factor) =>
        factor is { } f ? decimal.Round(quantity * f, 3, MidpointRounding.ToEven) : quantity;

    private async Task<decimal?> KgFactorAsync(PurchaseContract contract)
    {
        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == contract.ItemCode);
        return PurchaseFiscalReconciliationRules.KgFactor(contract.UnitOfMeasureCode, complement);
    }

    private async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> LineWithInvoiceAsync(Guid lineKey)
    {
        var line = await context.PurchaseInvoicesItems.AsNoTracking().FirstOrDefaultAsync(i => i.Key == lineKey)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == line.PurchaseInvoiceKey)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");
        return (invoice, line);
    }

    /// <summary>A linha pode receber vínculo direto ou plano: carrega a si mesma ou é de NF de produtor sem contranota.</summary>
    private async Task<bool> CanCarryAsync(PurchaseInvoice invoice)
    {
        try
        {
            return (await carriers.ResolveAsync(invoice)).Kind != PurchaseCoverageCarrierKind.CounterNote;
        }
        catch (DefaultException)
        {
            return false;
        }
    }

    /// <summary>Código do firme (não cancelado) de cada vínculo; havendo mais de um, o mais antigo.</summary>
    private async Task<Dictionary<Guid, string>> FirmCodesAsync(IReadOnlyCollection<Guid> linkKeys)
    {
        if (linkKeys.Count == 0)
            return [];

        return (await FirmsOfLinks(context, linkKeys).ToListAsync())
            .GroupBy(f => f.LinkKey)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.CreatedAt).First().Code);
    }

    /// <summary>
    /// Uma linha por romaneio alocado: kg alocado (com o sinal da alocação), coberto e pendente (vínculos vivos, negativos na
    /// NF de devolução), saldo = alocado − coberto e as NFs que o cobrem, sem repetição.
    /// </summary>
    private static List<PurchaseCoverageDeliveryDto> Deliveries(IReadOnlyList<AllocationRow> allocations,
        IReadOnlyList<LinkRow> coveringLinks, decimal? factor) =>
        allocations
            .GroupBy(a => a.StorageTransactionKey)
            .Select(g =>
            {
                var first = g.First();
                var own = coveringLinks.Where(l => l.StorageTransactionKey == g.Key).ToList();
                var allocated = Kg(g.Sum(a => a.Volume), factor);
                var covered = own.Where(l => l.Status == FiscalCoverageStatus.Active).Sum(l => l.Sign * l.Quantity);
                return new PurchaseCoverageDeliveryDto
                {
                    StorageTransactionKey = g.Key,
                    Code = first.Code ?? string.Empty,
                    Date = first.Date,
                    TypeName = PurchaseFiscalReconciliationRules.TypeName(first.Type),
                    AllocatedQuantity = allocated,
                    CoveredQuantity = covered,
                    PendingQuantity = own.Where(l => l.Status == FiscalCoverageStatus.Pending).Sum(l => l.Sign * l.Quantity),
                    BalanceQuantity = allocated - covered,
                    InvoiceNumbers = string.Join(", ", own.Select(TaxDocument).Distinct().Order(StringComparer.Ordinal)),
                };
            })
            .OrderBy(d => d.Date).ThenBy(d => d.Code, StringComparer.Ordinal)
            .ToList();

    private static string TaxDocument(LinkRow link) =>
        PurchaseFiscalReconciliationRules.TaxDocument(link.TaxDocumentNumber, link.TaxDocumentSeries, link.InvoiceNumber);

    private static PurchaseCoverageLinkDto ToDto(LinkRow link, string? firmDocumentCode) => new()
    {
        Key = link.Key,
        PurchaseInvoiceItemKey = link.PurchaseInvoiceItemKey ?? Guid.Empty,
        PurchaseInvoiceKey = link.PurchaseInvoiceKey ?? Guid.Empty,
        InvoiceNumber = link.InvoiceNumber ?? string.Empty,
        TaxDocument = TaxDocument(link),
        InvoiceType = link.InvoiceType?.ToString() ?? string.Empty,
        PurchaseContractKey = link.PurchaseContractKey ?? Guid.Empty,
        ContractCode = link.ContractCode ?? string.Empty,
        StorageTransactionKey = link.StorageTransactionKey,
        StorageTransactionCode = link.StorageTransactionCode,
        Quantity = link.Quantity,
        Amount = link.Amount,
        Kind = link.Kind,
        Status = link.Status,
        Origin = link.Origin,
        CreatedAt = link.CreatedAt,
        CreatedBy = link.CreatedBy,
        ReversedAt = link.ReversedAt,
        ReversedBy = link.ReversedBy,
        ReversalReason = link.ReversalReason,
        ReplacesLinkKey = link.ReplacesLinkKey,
        FirmDocumentCode = firmDocumentCode,
    };
}
