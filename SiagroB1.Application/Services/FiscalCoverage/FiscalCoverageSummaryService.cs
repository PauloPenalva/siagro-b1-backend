using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Real, Fiscal e Saldo da cobertura fiscal (GAC-1226 §6), calculados na leitura e nunca gravados, por carga, contrato
/// e documento de saída.
/// <list type="bullet">
/// <item><b>Real</b> por entrega e contrato: o consumo das linhas do ledger da entrega e das devoluções dela pela mesma
/// regra do saldo do contrato (<see cref="SalesContractsRecalculateBalanceService.EffectiveVolume"/>: só a linha dona
/// desconta a quebra). Entrega só com ticket: a linha dona desconta a quebra provisória (faturado − devolvido − ticket).
/// R$ = esse volume × preço confirmado do contrato que recebeu a entrega.</item>
/// <item><b>Fiscal</b>: vínculos <c>Active</c> cuja NF não está morta nem "Sem NF" (segunda defesa contra vínculo que a
/// varredura ainda não estornou).</item>
/// <item><b>Ajuste contábil</b> (parte B, §5.3): vínculo sem NF, <c>Active</c>, numa soma própria; Saldo = Real − Fiscal −
/// ajuste contábil. O Fiscal e o faturado não o somam.</item>
/// <item>Entrega sem apuração fica fora dos dois lados do Saldo; entrega de documento anterior ao início fica fora de tudo.</item>
/// </list>
/// Em STANDALONE nada é consultado; com a cobertura desligada, só a configuração. Número fixo de consultas por chamada,
/// sem consulta por linha, e nenhuma navegação para entidade do SAP.
/// </summary>
public class FiscalCoverageSummaryService(
    AppDbContext context,
    SalesContractsFixedVolumeService fixedVolume,
    IConfiguration configuration,
    IUserPermissions permissions)
{
    private const int SettingsKey = 1;

    private sealed record Coverage(DateTime StartDate, bool AdvanceBillingEnabled, decimal ToleranceQuantity, decimal ToleranceAmount,
        bool RequireSameItem, bool AdjustmentsEnabled);

    private sealed record LoadInfo(Guid Key, string? Code, decimal TotalQuantity, decimal InvoiceExcessQuantity);

    private sealed class DeliveryRow
    {
        public Guid Key { get; init; }
        public Guid InvoiceKey { get; init; }
        public string? InvoiceNumber { get; init; }
        public string? TaxDocumentNumber { get; init; }
        public DateTime? InvoiceDate { get; init; }
        public Guid? ShipmentLoadKey { get; init; }
        public string? LoadCode { get; init; }
        public required string ItemCode { get; init; }
        public required string UnitOfMeasureCode { get; init; }
        public decimal Quantity { get; init; }
        public decimal ReturnedQuantity { get; init; }
        public decimal DeliveredQuantity { get; init; }
        public decimal QuantityLoss { get; init; }
        public decimal TicketDeliveredQuantity { get; init; }
        public SalesInvoiceDeliveryStatus DeliveryStatus { get; init; }
    }

    /// <summary>Linhas do ledger somadas por item, contrato e dona, com o que <see cref="SalesContractsRecalculateBalanceService.EffectiveVolume"/> lê do item.</summary>
    private sealed class AllocationGroup
    {
        public Guid ItemKey { get; init; }
        public Guid DeliveryKey { get; init; }
        public Guid ContractKey { get; init; }
        public string? ContractCode { get; init; }
        public bool Owns { get; init; }
        public required string ItemCode { get; init; }
        public required string UnitOfMeasureCode { get; init; }
        public decimal Quantity { get; init; }
        public decimal ReturnedQuantityAtDelivery { get; init; }
        public decimal DeliveredQuantity { get; init; }
        public decimal QuantityLoss { get; init; }
        public SalesInvoiceDeliveryStatus DeliveryStatus { get; init; }
        public decimal Volume { get; init; }
    }

    private sealed class LinkRow
    {
        public required FiscalCoverageLink Link { get; init; }
        public Guid InvoiceKey { get; init; }

        // Os vínculos lidos aqui são sempre de venda (Side = Sale, com as duas chaves preenchidas): Guid.Empty nunca ocorre.
        public Guid DeliveryKey => Link.DeliveryItemKey ?? Guid.Empty;
        public Guid ContractKey => Link.SalesContractKey ?? Guid.Empty;
        public string? ContractCode { get; init; }
        public string? LoadCode { get; init; }

        // Campos da NF que cobre, para FiscalCoverageRules.StateOf.
        public string? InvoiceNumber { get; init; }
        public string? TaxDocumentNumber { get; init; }
        public string? AccessKey { get; init; }
        public DateTime? InvoiceDate { get; init; }
        public SalesInvoiceType InvoiceType { get; init; }
        public InvoiceStatus? InvoiceStatus { get; init; }
        public NfeStatus NfeStatus { get; init; }
        public DateTime? SapNoteCancelledAt { get; init; }
        public DateTime? FiscalKeyVerifiedAt { get; init; }
        public bool WithoutTaxDocument { get; init; }
        public TaxDocumentKind TaxDocumentKind { get; init; }
        public bool TaxDocumentIssuedByThirdParty { get; init; }
    }

    public async Task<FiscalCoverageOptionsDto> OptionsAsync(string userName)
    {
        var coverage = await CoverageAsync();

        // A compra tem a própria chave e data de início: o flag vem só de PurchaseCoverageSettings (a mesma leitura que o serviço
        // de vínculo usa), não da cobertura de venda. STANDALONE devolve nulo sem consulta.
        var purchase = await PurchaseCoverageSettings.TryReadAsync(context, configuration);
        var purchaseEnabled = purchase is not null;
        if (coverage is null)
            // As ações da compra usam a mesma permissão da venda: sem a venda ligada, só a compra mostra os botões.
            return purchaseEnabled
                ? new FiscalCoverageOptionsDto
                {
                    PurchaseEnabled = true, CanManage = await CanManageAsync(userName),
                    FutureDeliveryMotherUsageCode = purchase!.MotherUsageCode,
                    FutureDeliveryRemittanceUsageCode = purchase.RemittanceUsageCode,
                }
                : new FiscalCoverageOptionsDto();

        var canManage = await CanManageAsync(userName);

        return new FiscalCoverageOptionsDto
        {
            Enabled = true,
            AdvanceBillingEnabled = coverage.AdvanceBillingEnabled,
            StartDate = coverage.StartDate,
            CanManage = canManage,
            AdjustmentsEnabled = coverage.AdjustmentsEnabled,
            CanManageAdjustments = await CanManageAdjustmentsAsync(userName),
            PurchaseEnabled = purchaseEnabled,
            FutureDeliveryMotherUsageCode = purchase?.MotherUsageCode,
            FutureDeliveryRemittanceUsageCode = purchase?.RemittanceUsageCode,
        };
    }

    /// <summary>Pode estornar e vincular à mão: FISCAL_COVERAGE_MANAGE ou o papel ADMIN (via perfil, não a flag IsAdmin).</summary>
    public async Task<bool> CanManageAsync(string userName) =>
        await permissions.HasAsync(userName, PermissionCodes.FiscalCoverageManage)
        || await permissions.HasRoleAsync(userName, Domain.Constants.Roles.Admin);

    /// <summary>Pode ratear depois e estornar ajustes fiscais: FISCAL_ADJUSTMENT_MANAGE ou o papel ADMIN.</summary>
    public async Task<bool> CanManageAdjustmentsAsync(string userName) =>
        await permissions.HasAsync(userName, PermissionCodes.FiscalAdjustmentManage)
        || await permissions.HasRoleAsync(userName, Domain.Constants.Roles.Admin);

    /// <summary>
    /// Criar ajuste fiscal: pela carga basta estar autenticado (como o "Faturar" da carga); sem carga (tela avulsa) exige
    /// FISCAL_ADJUSTMENT_MANAGE ou ADMIN.
    /// </summary>
    public async Task<bool> CanCreateAdjustmentAsync(string userName, bool fromLoad) =>
        fromLoad || await CanManageAdjustmentsAsync(userName);

    /// <summary>
    /// Estornar vínculo: de complemento, devolução fiscal ou ajuste contábil exige FISCAL_ADJUSTMENT_MANAGE; os demais (e vínculo
    /// inexistente, que o serviço recusa com 404) seguem FISCAL_COVERAGE_MANAGE como no projeto 1.
    /// </summary>
    public async Task<bool> CanReverseLinkAsync(Guid linkKey, string userName) =>
        (await AuthorizeReverseAsync(linkKey, userName)).Allowed;

    /// <summary>Como <see cref="CanReverseLinkAsync"/>, dizendo também se o vínculo é de ajuste (a mensagem do 403 muda).</summary>
    public async Task<(bool Allowed, bool Adjustment)> AuthorizeReverseAsync(Guid linkKey, string userName)
    {
        var kind = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Key == linkKey)
            .Select(l => (FiscalCoverageKind?)l.Kind)
            .FirstOrDefaultAsync();
        var adjustment = kind is FiscalCoverageKind.Complement or FiscalCoverageKind.FiscalReturn or FiscalCoverageKind.AccountingAdjustment;
        return (adjustment ? await CanManageAdjustmentsAsync(userName) : await CanManageAsync(userName), adjustment);
    }

    /// <summary>
    /// Entregas que a linha da NF pode cobrir no "Vincular saldo" (§5.4), por contrato, com Real, Fiscal e Saldo: linhas de
    /// documento Normal confirmado do mesmo cliente, a partir do início, com volume no contrato, que não sejam nota avulsa
    /// de ajuste; com <c>RequireSameItem</c>, do mesmo produto. Vazia em STANDALONE, com a cobertura desligada ou quando a
    /// linha não pode cobrir (devolução, NF morta, "Sem NF", anterior ao início). Regras compartilhadas com a criação
    /// (<see cref="FiscalCoverageManualGuard"/>), que confere tudo de novo, com a trava.
    /// </summary>
    public async Task<List<FiscalCoverageDeliveryDto>> LinkableDeliveriesAsync(Guid salesInvoiceItemKey)
    {
        if (await CoverageAsync() is not { } coverage)
            return [];

        var line = await context.SalesInvoicesItems.AsNoTracking()
                       .Where(i => i.Key == salesInvoiceItemKey && i.SalesInvoiceKey != null)
                       .Select(i => new { i.ItemCode, InvoiceKey = i.SalesInvoiceKey!.Value })
                       .FirstOrDefaultAsync()
                   ?? throw new NotFoundException("Linha da NF não encontrada.");
        var note = await context.SalesInvoices.AsNoTracking().FirstAsync(i => i.Key == line.InvoiceKey);

        // As mesmas regras da criação (FiscalCoverageManualGuard): linha que não pode cobrir não oferece nada.
        var rules = new FiscalCoverageManualGuard.Settings(coverage.StartDate, coverage.RequireSameItem);
        if (FiscalCoverageManualGuard.CoveringNote(note, rules).Refusal is not null)
            return [];

        var candidates = context.SalesInvoices.AsNoTracking()
            .Where(FiscalCoverageManualGuard.DeliveryDocument(coverage.StartDate))
            .Where(d => d.CardCode == note.CardCode)
            .SelectMany(d => d.Items)
            .Where(i => !context.SalesContractsAllocations.Any(a => a.SalesInvoiceItemKey == i.Key!.Value
                                                                    && a.Origin == SalesContractAllocationOrigin.FiscalAdjustment));
        if (coverage.RequireSameItem)
            candidates = candidates.Where(i => i.ItemCode == line.ItemCode);
        var deliveryKeys = await candidates.Select(i => i.Key!.Value).ToListAsync();
        if (deliveryKeys.Count == 0)
            return [];

        // Só o par entrega × contrato com volume no ledger da própria entrega: é o que a criação aceita.
        var withVolume = (await context.SalesContractsAllocations.AsNoTracking()
                .Where(a => deliveryKeys.Contains(a.SalesInvoiceItemKey))
                .GroupBy(a => new { a.SalesInvoiceItemKey, a.SalesContractKey })
                .Where(g => g.Sum(a => a.Volume) > 0m)
                .Select(g => new { g.Key.SalesInvoiceItemKey, g.Key.SalesContractKey })
                .ToListAsync())
            .Select(p => (p.SalesInvoiceItemKey, p.SalesContractKey))
            .ToHashSet();

        // Quanto ainda há a recompor em cada entrega × contrato desta linha da NF (conferência real de 21/12/2026, revisão I2):
        // kg e R$ dos vínculos DO SISTEMA estornados à mão, menos os vínculos manuais vigentes criados depois do primeiro
        // desses estornos; nunca negativo. Só o do sistema conta como "estornado": o manual que recompôs e foi estornado de
        // novo não soma duas vezes. Enquanto sobra algo, a tela usa como teto o maior entre a falta da entrega e isso.
        var pairLinks = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Side == FiscalCoverageSide.Sale && l.SalesInvoiceItemKey == salesInvoiceItemKey
                        && ((l.Origin == FiscalCoverageOrigin.System && l.ReversedManually)
                            || (l.Origin == FiscalCoverageOrigin.Manual && l.Status != FiscalCoverageStatus.Reversed)))
            .Select(l => new { l.DeliveryItemKey, l.SalesContractKey, l.Origin, l.Quantity, l.Amount, l.CreatedAt, l.ReversedAt })
            .ToListAsync();
        var restorable = pairLinks
            .GroupBy(l => (l.DeliveryItemKey, l.SalesContractKey))
            .Select(g =>
            {
                var reversed = g.Where(l => l.Origin == FiscalCoverageOrigin.System).ToList();
                if (reversed.Count == 0)
                    return (g.Key, Quantity: 0m, Amount: 0m);
                var since = reversed.Min(l => l.ReversedAt ?? DateTime.MinValue);
                var restored = g.Where(l => l.Origin == FiscalCoverageOrigin.Manual && l.CreatedAt >= since).ToList();
                return (g.Key,
                    Quantity: Math.Max(0m, reversed.Sum(l => Math.Abs(l.Quantity)) - restored.Sum(l => Math.Abs(l.Quantity))),
                    Amount: Math.Max(0m, reversed.Sum(l => Math.Abs(l.Amount)) - restored.Sum(l => Math.Abs(l.Amount))));
            })
            .ToDictionary(r => r.Key, r => (r.Quantity, r.Amount));

        var summary = await SummarizeAsync(coverage, deliveryKeys, contractKey: null, coveringInvoiceKey: null, load: null);
        var offered = summary.Deliveries.Where(d => withVolume.Contains((d.DeliveryItemKey, d.SalesContractKey))).ToList();
        foreach (var delivery in offered)
        {
            var (quantity, amount) = restorable.GetValueOrDefault((delivery.DeliveryItemKey, delivery.SalesContractKey));
            delivery.RestorableQuantity = quantity;
            delivery.RestorableAmount = amount;
            delivery.RestoresReversedLink = quantity > FiscalCoverageRules.QuantityTolerance;
        }
        return offered;
    }

    /// <summary>Filtros opcionais da busca de entregas do rateio (sobre a entrega e o contrato dela).</summary>
    internal sealed record DeliverySearchFilter(Guid? SalesContractKey, string? CustomerContractNumber, string? InvoiceNumber,
        string? TaxDocumentNumber, string? LoadCode);

    /// <summary>Páginas (de <c>limit</c> linhas) que <c>OnlyFinalWithBalance</c> varre à procura de entrega definitiva com saldo.</summary>
    private const int MaxBalancePages = 10;

    /// <summary>
    /// Entregas que um documento de ajuste do cliente (e produto) dados pode ratear, por contrato, com Real, Fiscal e Saldo —
    /// as mesmas aceitas por <see cref="FiscalCoverageManualGuard.EnsureDeliveryAsync"/>. <paramref name="itemCode"/> nulo =
    /// qualquer produto do cliente (devolução do cliente sem NF citada). <paramref name="onlyFinalWithBalance"/> deixa só as
    /// entregas definitivas (<c>Closed</c>) com saldo (kg acima da tolerância de 0,001 ou R$ ≠ 0, já líquido do ajuste
    /// contábil): o ajuste contábil só serve a elas. Mais recentes primeiro, até <paramref name="limit"/> entregas. Vazia em
    /// STANDALONE ou com a cobertura desligada. <paramref name="alwaysFilterByItem"/>: aplica <paramref name="itemCode"/> também com
    /// "mesmo produto" desligado (a busca por cliente).
    /// </summary>
    internal async Task<List<FiscalCoverageDeliveryDto>> SearchAdjustmentDeliveriesAsync(string cardCode, string? itemCode,
        DeliverySearchFilter filter, int limit, bool onlyFinalWithBalance = false, int maxPages = MaxBalancePages,
        bool alwaysFilterByItem = false)
    {
        if (await CoverageAsync() is not { } coverage)
            return [];

        var candidates = context.SalesInvoices.AsNoTracking()
            .Where(FiscalCoverageManualGuard.DeliveryDocument(coverage.StartDate))
            .Where(d => d.CardCode == cardCode);
        if (!string.IsNullOrWhiteSpace(filter.InvoiceNumber))
            candidates = candidates.Where(d => d.InvoiceNumber!.Contains(filter.InvoiceNumber.Trim()));
        if (!string.IsNullOrWhiteSpace(filter.TaxDocumentNumber))
            candidates = candidates.Where(d => d.TaxDocumentNumber!.Contains(filter.TaxDocumentNumber.Trim()));
        if (!string.IsNullOrWhiteSpace(filter.LoadCode))
            candidates = candidates.Where(d => d.ShipmentLoad!.Code!.Contains(filter.LoadCode.Trim()));

        var lines = candidates.SelectMany(d => d.Items)
            .Where(i => !context.SalesContractsAllocations.Any(a => a.SalesInvoiceItemKey == i.Key!.Value
                                                                    && a.Origin == SalesContractAllocationOrigin.FiscalAdjustment));
        // Busca por cliente: o produto informado vale mesmo com "mesmo produto" desligado (alwaysFilterByItem).
        if ((coverage.RequireSameItem || alwaysFilterByItem) && itemCode is not null)
            lines = lines.Where(i => i.ItemCode == itemCode);
        if (onlyFinalWithBalance)
            lines = lines.Where(i => i.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed); // Final = Closed (AssessmentOf)
        if (filter.SalesContractKey is { } contractKey)
            lines = lines.Where(i => context.SalesContractsAllocations.Any(a => a.SalesInvoiceItemKey == i.Key!.Value
                                                                               && a.SalesContractKey == contractKey));
        if (!string.IsNullOrWhiteSpace(filter.CustomerContractNumber))
        {
            var text = filter.CustomerContractNumber.Trim();
            lines = lines.Where(i => context.SalesContractsAllocations.Any(a => a.SalesInvoiceItemKey == i.Key!.Value
                                                                               && a.SalesContract!.Complement!.Contains(text)));
        }

        var orderedLines = lines
            .OrderByDescending(i => i.SalesInvoice!.InvoiceDate).ThenByDescending(i => i.SalesInvoice!.InvoiceNumber).ThenBy(i => i.Key)
            .Select(i => i.Key!.Value);
        var customerText = filter.CustomerContractNumber?.Trim();
        var contractComplements = string.IsNullOrWhiteSpace(customerText)
            ? null
            : (await context.SalesContracts.AsNoTracking().Where(c => c.Complement!.Contains(customerText)).Select(c => c.Key).ToListAsync())
            .ToHashSet();

        // Sem o filtro de saldo basta uma página. Com ele, o saldo só se sabe depois do resumo: varre páginas (as mais recentes
        // primeiro) até juntar `limit` entregas ou acabar as linhas, no máximo `maxPages` páginas. Parar no teto com a última
        // página cheia e menos de `limit` achadas pode esconder entrega antiga com saldo: recusa, nunca corta em silêncio.
        var result = new List<FiscalCoverageDeliveryDto>();
        var endOfData = false;
        for (var page = 0; page < (onlyFinalWithBalance ? maxPages : 1) && result.Count < limit; page++)
        {
            var ordered = await orderedLines.Skip(page * limit).Take(limit).ToListAsync();
            if (ordered.Count == 0)
            {
                endOfData = true;
                break;
            }

            // Só o par entrega × contrato com volume no ledger da própria entrega: é o que o rateio aceita.
            var withVolume = (await context.SalesContractsAllocations.AsNoTracking()
                    .Where(a => ordered.Contains(a.SalesInvoiceItemKey))
                    .GroupBy(a => new { a.SalesInvoiceItemKey, a.SalesContractKey })
                    .Where(g => g.Sum(a => a.Volume) > 0m)
                    .Select(g => new { g.Key.SalesInvoiceItemKey, g.Key.SalesContractKey })
                    .ToListAsync())
                .Select(p => (p.SalesInvoiceItemKey, p.SalesContractKey))
                .ToHashSet();

            var summary = await SummarizeAsync(coverage, ordered, contractKey: null, coveringInvoiceKey: null, load: null);
            var rank = ordered.Select((key, index) => (key, index)).ToDictionary(p => p.key, p => p.index);
            result.AddRange(summary.Deliveries
                .Where(d => withVolume.Contains((d.DeliveryItemKey, d.SalesContractKey)))
                .Where(d => filter.SalesContractKey is null || d.SalesContractKey == filter.SalesContractKey)
                .Where(d => contractComplements is null || contractComplements.Contains(d.SalesContractKey))
                .Where(d => !onlyFinalWithBalance || HasFinalBalance(d))
                .OrderBy(d => rank[d.DeliveryItemKey]).ThenBy(d => d.ContractCode, StringComparer.Ordinal));
            if (ordered.Count < limit)
            {
                endOfData = true;
                break;
            }
        }

        if (onlyFinalWithBalance && !endOfData && result.Count < limit)
            throw new DefaultException(
                "Há entregas definitivas demais deste cliente para listar: informe o produto ou o número do contrato para refinar a busca.");
        return result.Take(limit).ToList();
    }

    /// <summary>Entrega definitiva com saldo: kg acima da tolerância ou R$ diferente de zero (saldo já líquido do ajuste contábil).</summary>
    private static bool HasFinalBalance(FiscalCoverageDeliveryDto delivery) =>
        delivery.Assessment == CoverageAssessment.Final
        && ((delivery.BalanceQuantity is { } kg && Math.Abs(kg) > FiscalCoverageRules.QuantityTolerance)
            || (delivery.BalanceAmount is { } amount && amount != 0m));

    public async Task<FiscalCoverageSummaryDto> ForLoadAsync(Guid loadKey)
    {
        if (await CoverageAsync() is not { } coverage)
            return new FiscalCoverageSummaryDto();

        var load = await LoadAsync(loadKey) ?? throw new NotFoundException("Carga não encontrada.");

        var deliveryKeys = await context.SalesInvoicesItems
            .Where(i => i.SalesInvoice!.ShipmentLoadKey == loadKey && i.SalesInvoice.InvoiceType == SalesInvoiceType.Normal)
            .Select(i => i.Key!.Value)
            .Union(context.FiscalCoverageLinks
                .Where(l => l.Side == FiscalCoverageSide.Sale && l.ShipmentLoadKey == loadKey && l.DeliveryItemKey != null)
                .Select(l => l.DeliveryItemKey!.Value))
            .ToListAsync();

        return await SummarizeAsync(coverage, deliveryKeys, contractKey: null, coveringInvoiceKey: null, load);
    }

    public async Task<FiscalCoverageSummaryDto> ForContractAsync(Guid contractKey)
    {
        if (await CoverageAsync() is not { } coverage)
            return new FiscalCoverageSummaryDto();

        if (!await context.SalesContracts.AnyAsync(c => c.Key == contractKey))
            throw new NotFoundException("Contrato não encontrado.");

        // Entregas com linha no ledger do contrato (a devolução conta para a entrega de origem) ou com vínculo nele.
        var deliveryKeys = await context.SalesContractsAllocations
            .Where(a => a.SalesContractKey == contractKey)
            .Select(a => a.SalesInvoiceItem!.SalesInvoice!.InvoiceType == SalesInvoiceType.Return
                         && a.SalesInvoiceItem.SalesInvoiceItemOriginKey != null
                ? a.SalesInvoiceItem.SalesInvoiceItemOriginKey.Value
                : a.SalesInvoiceItemKey)
            .Union(context.FiscalCoverageLinks
                .Where(l => l.Side == FiscalCoverageSide.Sale && l.SalesContractKey == contractKey && l.DeliveryItemKey != null)
                .Select(l => l.DeliveryItemKey!.Value))
            .ToListAsync();

        // O expedido é da carga, não do contrato: fica 0 aqui (§9 mostra no contrato só Real, Fiscal e Saldo).
        return await SummarizeAsync(coverage, deliveryKeys, contractKey, coveringInvoiceKey: null, load: null);
    }

    /// <summary>
    /// A linha do resumo do par entrega × contrato (Real, Fiscal, ajuste contábil, Saldo e apuração), pela mesma conta das
    /// linhas da carga e do contrato. Nula em STANDALONE, com a cobertura desligada, com a entrega fora da cobertura
    /// (anterior ao início, documento só fiscal, nota avulsa) ou quando o par não existe.
    /// </summary>
    internal async Task<FiscalCoverageDeliveryDto?> PairAsync(Guid deliveryItemKey, Guid salesContractKey)
    {
        if (await CoverageAsync() is not { } coverage)
            return null;

        var summary = await SummarizeAsync(coverage, [deliveryItemKey], salesContractKey, coveringInvoiceKey: null, load: null);
        return summary.Deliveries.FirstOrDefault(d => d.DeliveryItemKey == deliveryItemKey && d.SalesContractKey == salesContractKey);
    }

    public async Task<FiscalCoverageSummaryDto> ForInvoiceAsync(Guid invoiceKey)
    {
        if (await CoverageAsync() is not { } coverage)
            return new FiscalCoverageSummaryDto();

        var invoice = await context.SalesInvoices.AsNoTracking()
                          .Where(i => i.Key == invoiceKey)
                          .Select(i => new
                          {
                              i.ShipmentLoadKey, i.InvoiceType, i.InvoiceDate, i.InvoiceStatus, i.NfeStatus, i.SapNoteCancelledAt,
                              i.FiscalKeyVerifiedAt, i.WithoutTaxDocument, i.TaxDocumentKind, i.TaxDocumentIssuedByThirdParty,
                              i.TaxDocumentNumber,
                          })
                          .FirstOrDefaultAsync()
                      ?? throw new NotFoundException("Documento de saída não encontrado.");
        var isAdjustment = invoice.InvoiceType is SalesInvoiceType.Complement or SalesInvoiceType.FiscalReturn;

        // As entregas que as linhas do documento cobrem, mais as do próprio documento (a de origem, na devolução). O
        // documento de ajuste não entrega nada: só as entregas que ele cobre.
        var deliveryKeys = await context.FiscalCoverageLinks
            .Where(l => l.Side == FiscalCoverageSide.Sale && l.SalesInvoiceItem!.SalesInvoiceKey == invoiceKey && l.DeliveryItemKey != null)
            .Select(l => l.DeliveryItemKey!.Value)
            .ToListAsync();
        if (!isAdjustment)
            deliveryKeys = deliveryKeys.Union(await context.SalesInvoicesItems
                    .Where(i => i.SalesInvoiceKey == invoiceKey)
                    .Select(i => i.SalesInvoice!.InvoiceType == SalesInvoiceType.Return && i.SalesInvoiceItemOriginKey != null
                        ? i.SalesInvoiceItemOriginKey.Value
                        : i.Key!.Value)
                    .ToListAsync())
                .ToList();

        var load = invoice.ShipmentLoadKey is { } loadKey ? await LoadAsync(loadKey) : null;
        var summary = await SummarizeAsync(coverage, deliveryKeys, contractKey: null, invoiceKey, load);
        var document = new SalesInvoice
        {
            Key = invoiceKey, CardCode = string.Empty, InvoiceDate = invoice.InvoiceDate, InvoiceType = invoice.InvoiceType,
            InvoiceStatus = invoice.InvoiceStatus, NfeStatus = invoice.NfeStatus, SapNoteCancelledAt = invoice.SapNoteCancelledAt,
            FiscalKeyVerifiedAt = invoice.FiscalKeyVerifiedAt, WithoutTaxDocument = invoice.WithoutTaxDocument,
            TaxDocumentKind = invoice.TaxDocumentKind, TaxDocumentIssuedByThirdParty = invoice.TaxDocumentIssuedByThirdParty,
            TaxDocumentNumber = invoice.TaxDocumentNumber,
        };
        summary.IsAdjustment = isAdjustment;
        summary.AdjustmentKind = isAdjustment ? invoice.InvoiceType.ToString() : null;
        summary.IssuedByCustomer = FiscalCoverageRules.IsCustomerReturn(document);
        // Documento morto (cancelado ou confirmação estornada) não tem nada a ratear.
        var dead = FiscalCoverageRules.ReversesLinks(FiscalCoverageRules.StateOf(document, coverage.StartDate));
        summary.LineBalances = await LineBalancesAsync(invoiceKey, invoice.InvoiceType, dead, summary.IssuedByCustomer);
        return summary;
    }

    /// <summary>
    /// Saldo de cada linha do documento para o "Vincular saldo": kg e R$ da linha e o vinculado (vínculos não estornados),
    /// a mesma conta que <see cref="FiscalCoverageRules.EnsureWithinLine"/> faz na criação. Devolução, negativa. Linha sem
    /// fator de kg (a confirmação já recusa): kg da linha 0, sem saldo a vincular. Devolução do cliente
    /// (<paramref name="customerReturn"/>): vínculos com sinais mistos, a ratear pela soma com sinal.
    /// </summary>
    private async Task<List<FiscalCoverageLineBalanceDto>> LineBalancesAsync(Guid invoiceKey, SalesInvoiceType type, bool dead,
        bool customerReturn)
    {
        var lines = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.SalesInvoiceKey == invoiceKey)
            .OrderBy(i => i.ItemCode)
            .Select(i => new
            {
                Key = i.Key!.Value, i.ItemCode, i.ItemName, i.UnitOfMeasureCode, i.Quantity, i.UnitPrice, i.SapLineTotal,
                i.ValueOnly,
            })
            .ToListAsync();
        if (lines.Count == 0)
            return [];

        var keys = lines.Select(l => (Guid?)l.Key).ToList();
        var linked = (await context.FiscalCoverageLinks.AsNoTracking()
                .Where(l => keys.Contains(l.SalesInvoiceItemKey) && l.Status != FiscalCoverageStatus.Reversed)
                .Select(l => new { l.SalesInvoiceItemKey, l.Quantity, l.Amount })
                .ToListAsync())
            .Where(l => l.SalesInvoiceItemKey != null)
            .GroupBy(l => l.SalesInvoiceItemKey!.Value)
            .ToDictionary(g => g.Key, g => (Quantity: g.Sum(l => l.Quantity), Amount: g.Sum(l => l.Amount)));
        var factors = await KgFactorsAsync(lines.Where(l => !l.ValueOnly).Select(l => (l.ItemCode, l.UnitOfMeasureCode)));
        var adjustment = type is SalesInvoiceType.Complement or SalesInvoiceType.FiscalReturn;

        return lines.Select(l =>
        {
            var sign = type is SalesInvoiceType.Return or SalesInvoiceType.FiscalReturn ? -1m : 1m;
            var factor = l.ValueOnly ? null : factors.GetValueOrDefault((l.ItemCode, l.UnitOfMeasureCode));
            var (quantity, amount) = linked.GetValueOrDefault(l.Key);

            // A conta de "a ratear" é a do rateio (teto da linha menos os vínculos vigentes), só em documento de ajuste.
            decimal remainingKg = 0m, remainingAmount = 0m;
            if (adjustment && !dead)
            {
                var line = new SalesInvoiceItem
                {
                    ItemCode = l.ItemCode, UnitOfMeasureCode = l.UnitOfMeasureCode, Quantity = l.Quantity, UnitPrice = l.UnitPrice,
                    SapLineTotal = l.SapLineTotal, ValueOnly = l.ValueOnly,
                };
                (remainingKg, remainingAmount) = Remaining(line, factor, quantity, amount, signed: customerReturn);
            }

            return new FiscalCoverageLineBalanceDto
            {
                SalesInvoiceItemKey = l.Key,
                ItemCode = l.ItemCode,
                ItemName = l.ItemName ?? string.Empty,
                ValueOnly = l.ValueOnly,
                RemainingQuantity = remainingKg,
                RemainingAmount = remainingAmount,
                LineQuantity = factor is { } f ? sign * Kg(l.Quantity * f) : 0m,
                // R$ da nota do SAP quando ela já foi lida (conferência real de 21/12/2026), senão o do Siagro.
                LineAmount = sign * FiscalCoverageRules.LineAmount(l.SapLineTotal, l.Quantity, l.UnitPrice),
                LinkedQuantity = quantity,
                LinkedAmount = amount,
            };
        }).ToList();
    }

    /// <summary>
    /// Kg e R$ ainda a ratear de uma linha de documento de ajuste vivo: teto da linha menos os vínculos não estornados, em
    /// módulo e nunca negativo. Compartilhada com a lista de ajustes (<c>FiscalAdjustmentsQueryService</c>), para as duas
    /// telas darem o mesmo saldo. Sem fator de kg (e não só de valor): kg 0 e o R$ da linha.
    /// </summary>
    internal static (decimal Quantity, decimal Amount) Remaining(SalesInvoiceItem line, decimal? kgFactor, decimal linkedQuantity,
        decimal linkedAmount) =>
        Remaining(line, kgFactor, linkedQuantity, linkedAmount, signed: false);

    /// <summary>
    /// Como a de cima, escolhendo a conta pelo tipo do documento:
    /// <list type="bullet">
    /// <item><paramref name="signed"/> = false (complemento e devolução fiscal própria, vínculos de sinal único): teto − |soma
    /// dos vinculados|, nunca negativo — a conta da parte A, inalterada.</item>
    /// <item><paramref name="signed"/> = true (devolução do cliente, §5.2): a soma COM SINAL dos vínculos vigentes precisa
    /// fechar em −teto (o rateio aceita a soma final em [−teto, 0]), então falta max(0, teto + soma). Igual a teto − |soma|
    /// com a soma ≤ 0; com a soma positiva (ex.: o sistema estornou o −15.000 e sobrou o +5.000 numa linha de 10.000) falta
    /// 15.000, não 5.000.</item>
    /// </list>
    /// Kg e R$ independentes, cada um com o seu arredondamento.
    /// </summary>
    internal static (decimal Quantity, decimal Amount) Remaining(SalesInvoiceItem line, decimal? kgFactor, decimal linkedQuantity,
        decimal linkedAmount, bool signed)
    {
        var (ceilingKg, ceilingAmount) = line.ValueOnly || kgFactor is not null
            ? FiscalCoverageRules.AdjustmentCeiling(line, kgFactor)
            : (0m, Math.Abs(FiscalCoverageRules.LineAmount(line)));
        if (signed)
            return (Kg(Math.Max(0m, ceilingKg + linkedQuantity)), Money(Math.Max(0m, ceilingAmount + linkedAmount)));
        return (Kg(Math.Max(0m, ceilingKg - Math.Abs(linkedQuantity))), Money(Math.Max(0m, ceilingAmount - Math.Abs(linkedAmount))));
    }

    /// <summary>Nulo em STANDALONE (sem consulta) ou com a cobertura desligada ou sem data de início.</summary>
    private async Task<Coverage?> CoverageAsync()
    {
        if (!ErpMode.IsSapB1(configuration))
            return null;

        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new
            {
                s.FiscalCoverageEnabled, s.FiscalCoverageStartDate, s.AdvanceBillingEnabled,
                s.CoverageToleranceQuantity, s.CoverageToleranceAmount, s.CoverageRequireSameItem, s.FiscalAdjustmentsEnabled,
            })
            .FirstOrDefaultAsync();

        return settings is { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } start }
            ? new Coverage(start.Date, settings.AdvanceBillingEnabled, settings.CoverageToleranceQuantity, settings.CoverageToleranceAmount,
                settings.CoverageRequireSameItem, settings.FiscalAdjustmentsEnabled)
            : null;
    }

    private Task<LoadInfo?> LoadAsync(Guid loadKey) =>
        context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == loadKey)
            .Select(l => new LoadInfo(l.Key, l.Code, l.TotalQuantity, l.InvoiceExcessQuantity))
            .FirstOrDefaultAsync();

    /// <param name="contractKey">Escopo do contrato: só as linhas e vínculos dele.</param>
    /// <param name="coveringInvoiceKey">Escopo do documento: a lista de vínculos é a das linhas dele.</param>
    private async Task<FiscalCoverageSummaryDto> SummarizeAsync(Coverage coverage, List<Guid> deliveryKeys,
        Guid? contractKey, Guid? coveringInvoiceKey, LoadInfo? load)
    {
        var summary = new FiscalCoverageSummaryDto
        {
            Enabled = true,
            StartDate = coverage.StartDate,
            ShippedQuantity = load?.TotalQuantity ?? 0m,
            InvoiceExcessQuantity = load?.InvoiceExcessQuantity ?? 0m,
            WithinTolerance = true,
        };
        if (deliveryKeys.Count == 0)
            return summary;

        var deliveries = await DeliveriesAsync(deliveryKeys);
        var allocations = await AllocationsAsync(deliveryKeys, contractKey);
        var links = await LinksAsync(deliveryKeys, contractKey);
        var accounting = await AccountingAdjustmentsAsync(deliveryKeys, contractKey);

        // Documento anterior ao início: fora de tudo, mesmo com vínculo (mesma regra de FiscalCoverageRules.StateOf).
        var older = deliveries.Values
            .Where(d => (d.InvoiceDate ?? DateTime.MinValue).Date < coverage.StartDate)
            .Select(d => d.Key)
            .ToHashSet();
        summary.HasOlderDeliveries = older.Count > 0;
        allocations.RemoveAll(a => older.Contains(a.DeliveryKey) || !deliveries.ContainsKey(a.DeliveryKey));
        links.RemoveAll(l => older.Contains(l.DeliveryKey) || !deliveries.ContainsKey(l.DeliveryKey));
        accounting.RemoveAll(l => older.Contains(l.DeliveryKey) || !deliveries.ContainsKey(l.DeliveryKey));
        // Ajuste contábil (§5.3): só o Active conta; o estornado fica só no histórico da lista.
        var activeAccounting = accounting.Where(l => l.Link.Status == FiscalCoverageStatus.Active).ToList();

        var prices = await fixedVolume.ConfirmedUnitPricesAsync(allocations.Select(a => a.ContractKey).Distinct().ToList());
        var factors = await KgFactorsAsync(allocations.Select(a => (a.ItemCode, a.UnitOfMeasureCode))
            .Concat(deliveries.Values.Select(d => (d.ItemCode, d.UnitOfMeasureCode))));

        var live = links.Where(l => !FiscalCoverageRules.ReversesLinks(FiscalCoverageRules.StateOf(Invoice(l), coverage.StartDate)))
            .ToList();
        var vigent = live.Where(l => l.Link.Status != FiscalCoverageStatus.Reversed).ToList();
        var fiscal = live.Where(l => l.Link.Status == FiscalCoverageStatus.Active).ToList();

        var contractCodes = allocations.Select(a => (a.ContractKey, a.ContractCode))
            .Concat(links.Select(l => (ContractKey: l.ContractKey, l.ContractCode)))
            .Concat(accounting.Select(l => (ContractKey: l.ContractKey, l.ContractCode)))
            .GroupBy(c => c.ContractKey)
            .ToDictionary(g => g.Key, g => g.First().ContractCode ?? string.Empty);

        // Linha da entrega num contrato: a que tem volume líquido no ledger, vínculo vigente ou ajuste contábil ativo.
        var pairs = allocations.GroupBy(a => (a.DeliveryKey, a.ContractKey))
            .Where(g => g.Sum(a => a.Volume) != 0m)
            .Select(g => g.Key)
            .Union(links.Where(l => l.Link.Status != FiscalCoverageStatus.Reversed)
                .Select(l => (DeliveryKey: l.DeliveryKey, ContractKey: l.ContractKey)))
            .Union(activeAccounting.Select(l => (DeliveryKey: l.DeliveryKey, ContractKey: l.ContractKey)))
            .ToList();

        var rows = new List<(FiscalCoverageDeliveryDto Dto, DeliveryRow Delivery, bool MissingKg)>();
        var missingUnits = new List<(string ItemCode, string Unit)>();
        foreach (var (deliveryKey, rowContractKey) in pairs)
        {
            var delivery = deliveries[deliveryKey];
            var assessment = AssessmentOf(delivery);
            var pairFiscal = fiscal.Where(l => l.DeliveryKey == deliveryKey && l.ContractKey == rowContractKey).ToList();
            var pairAccounting = activeAccounting
                .Where(l => l.DeliveryKey == deliveryKey && l.ContractKey == rowContractKey).ToList();

            var dto = new FiscalCoverageDeliveryDto
            {
                DeliveryItemKey = deliveryKey,
                SalesInvoiceKey = delivery.InvoiceKey,
                SalesContractKey = rowContractKey,
                ShipmentLoadKey = delivery.ShipmentLoadKey,
                InvoiceNumber = delivery.InvoiceNumber ?? string.Empty,
                TaxDocumentNumber = delivery.TaxDocumentNumber ?? string.Empty,
                LoadCode = delivery.LoadCode ?? string.Empty,
                ContractCode = contractCodes.GetValueOrDefault(rowContractKey, string.Empty),
                Assessment = assessment,
                FiscalQuantity = pairFiscal.Sum(l => l.Link.Quantity),
                FiscalAmount = pairFiscal.Sum(l => l.Link.Amount),
                AdjustmentQuantity = pairFiscal.Where(l => IsAdjustmentKind(l.Link.Kind)).Sum(l => l.Link.Quantity),
                AdjustmentAmount = pairFiscal.Where(l => IsAdjustmentKind(l.Link.Kind)).Sum(l => l.Link.Amount),
                AccountingAdjustmentQuantity = pairAccounting.Sum(l => l.Link.Quantity),
                AccountingAdjustmentAmount = pairAccounting.Sum(l => l.Link.Amount),
            };

            var missingKg = false;
            if (assessment != CoverageAssessment.None)
            {
                decimal units = 0m, kg = 0m;
                foreach (var group in allocations.Where(a => a.DeliveryKey == deliveryKey && a.ContractKey == rowContractKey))
                {
                    var consumed = RealOf(group, delivery, assessment);
                    units += consumed;
                    if (factors.GetValueOrDefault((group.ItemCode, group.UnitOfMeasureCode)) is { } factor)
                        kg += consumed * factor;
                    else
                    {
                        missingKg = true;
                        missingUnits.Add((group.ItemCode, group.UnitOfMeasureCode));
                    }
                }

                if (!missingKg)
                {
                    dto.RealQuantity = Kg(kg);
                    dto.BalanceQuantity = Kg(kg - dto.FiscalQuantity - dto.AccountingAdjustmentQuantity);
                    if (prices.GetValueOrDefault(rowContractKey) is { } price)
                    {
                        dto.RealAmount = Money(units * price);
                        dto.BalanceAmount = Money(dto.RealAmount.Value - dto.FiscalAmount - dto.AccountingAdjustmentAmount);
                    }
                }
            }

            rows.Add((dto, delivery, missingKg));
        }

        var assessed = rows.Where(r => r.Dto.Assessment != CoverageAssessment.None).ToList();
        var unassessed = rows.Where(r => r.Dto.Assessment == CoverageAssessment.None).ToList();

        // Faturado = só o que as NFs entregam; complemento e devolução fiscal entram no Fiscal, não aqui.
        var invoiced = vigent.Where(l => !IsAdjustmentKind(l.Link.Kind)).ToList();
        summary.InvoicedQuantity = invoiced.Sum(l => l.Link.Quantity);
        summary.InvoicedAmount = invoiced.Sum(l => l.Link.Amount);
        summary.AuthorizedCount = vigent.Where(l => l.Link is { Kind: FiscalCoverageKind.Invoice, Status: FiscalCoverageStatus.Active })
            .Select(l => l.InvoiceKey).Distinct().Count();
        summary.PendingCount = vigent.Where(l => l.Link is { Kind: FiscalCoverageKind.Invoice, Status: FiscalCoverageStatus.Pending })
            .Select(l => l.InvoiceKey).Distinct().Count();

        // Descarregado e conferido em kg: sem fator para algum item, o total é desconhecido (nulo), não parcial.
        var items = rows.Select(r => r.Delivery).DistinctBy(d => d.Key).ToList();
        decimal? FactorOf(DeliveryRow d) => factors.GetValueOrDefault((d.ItemCode, d.UnitOfMeasureCode));
        var ticketed = items.Where(d => d.TicketDeliveredQuantity > 0m).ToList();
        var closed = items.Where(d => d.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed).ToList();
        missingUnits.AddRange(ticketed.Concat(closed).Where(d => FactorOf(d) is null).Select(d => (d.ItemCode, d.UnitOfMeasureCode)));
        summary.DischargedQuantity = ticketed.Count > 0 && ticketed.All(d => FactorOf(d) is not null)
            ? Kg(ticketed.Sum(d => d.TicketDeliveredQuantity * FactorOf(d)!.Value))
            : null;
        summary.CheckedQuantity = closed.Count > 0 && closed.All(d => FactorOf(d) is not null)
            ? Kg(closed.Sum(d => (d.DeliveredQuantity - d.QuantityLoss) * FactorOf(d)!.Value))
            : null;
        if (missingUnits.Count > 0)
            summary.UnitWarning = string.Join(" ", missingUnits.Distinct()
                .Select(u => FiscalCoverageRules.MissingKgFactorMessage(u.ItemCode, u.Unit)));

        if (assessed.Count > 0)
        {
            summary.Assessment = assessed.Min(r => r.Dto.Assessment);
            summary.FiscalQuantity = assessed.Sum(r => r.Dto.FiscalQuantity);
            summary.FiscalAmount = assessed.Sum(r => r.Dto.FiscalAmount);
            summary.AdjustmentQuantity = assessed.Sum(r => r.Dto.AdjustmentQuantity);
            summary.AdjustmentAmount = assessed.Sum(r => r.Dto.AdjustmentAmount);
            summary.AccountingAdjustmentQuantity = assessed.Sum(r => r.Dto.AccountingAdjustmentQuantity);
            summary.AccountingAdjustmentAmount = assessed.Sum(r => r.Dto.AccountingAdjustmentAmount);
            summary.MissingPrice = assessed.Any(r => !r.MissingKg && r.Dto.RealAmount is null);
            if (assessed.All(r => !r.MissingKg))
            {
                summary.RealQuantity = Kg(assessed.Sum(r => r.Dto.RealQuantity!.Value));
                summary.BalanceQuantity = Kg(summary.RealQuantity.Value - summary.FiscalQuantity - summary.AccountingAdjustmentQuantity);
                if (!summary.MissingPrice)
                {
                    summary.RealAmount = Money(assessed.Sum(r => r.Dto.RealAmount!.Value));
                    summary.BalanceAmount = Money(summary.RealAmount.Value - summary.FiscalAmount - summary.AccountingAdjustmentAmount);
                }
            }

            // Saldo desconhecido por falta de fator não passa por "dentro da tolerância".
            summary.WithinTolerance = assessed.All(r => !r.MissingKg)
                                      && (summary.BalanceQuantity is not { } balanceKg
                                      || (Math.Abs(balanceKg) <= coverage.ToleranceQuantity + FiscalCoverageRules.QuantityTolerance
                                          && (summary.BalanceAmount is not { } balanceAmount
                                              || Math.Abs(balanceAmount) <= coverage.ToleranceAmount)));
        }

        summary.UnassessedCount = unassessed.Select(r => r.Dto.SalesInvoiceKey).Distinct().Count();
        // Sem apuração: o faturado vigente (ativo e pendente, NF viva) dessas entregas; a linha mostra só o ativo.
        var unassessedPairs = unassessed.Select(r => (r.Dto.DeliveryItemKey, r.Dto.SalesContractKey)).ToHashSet();
        var unassessedLinks = vigent.Where(l => unassessedPairs.Contains((l.DeliveryKey, l.ContractKey))).ToList();
        summary.UnassessedQuantity = unassessedLinks.Sum(l => l.Link.Quantity);
        summary.UnassessedAmount = unassessedLinks.Sum(l => l.Link.Amount);

        summary.Deliveries = rows.Select(r => r.Dto)
            .OrderBy(d => d.InvoiceNumber, StringComparer.Ordinal)
            .ThenBy(d => d.ContractCode, StringComparer.Ordinal)
            .ToList();
        // No documento, os ajustes contábeis listados são os das entregas do próprio documento (não têm linha de NF).
        summary.Links = links
            .Where(l => coveringInvoiceKey is null || l.InvoiceKey == coveringInvoiceKey)
            .Concat(accounting.Where(l => coveringInvoiceKey is null
                                          || deliveries[l.DeliveryKey].InvoiceKey == coveringInvoiceKey))
            .OrderBy(l => l.Link.CreatedAt)
            .Select(ToDto)
            .ToList();

        return summary;
    }

    private static bool IsAdjustmentKind(FiscalCoverageKind kind) =>
        kind is FiscalCoverageKind.Complement or FiscalCoverageKind.FiscalReturn;

    private static CoverageAssessment AssessmentOf(DeliveryRow delivery) =>
        delivery.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed ? CoverageAssessment.Final
        : delivery.TicketDeliveredQuantity > 0m ? CoverageAssessment.Provisional
        : CoverageAssessment.None;

    /// <summary>
    /// Consumo das linhas somadas, na unidade da linha: a regra do saldo do contrato; com a entrega só no ticket, a linha
    /// dona da própria entrega desconta a quebra provisória (o ticket já vem líquido da devolução).
    /// </summary>
    private static decimal RealOf(AllocationGroup group, DeliveryRow delivery, CoverageAssessment assessment)
    {
        var effective = SalesContractsRecalculateBalanceService.EffectiveVolume(
            new SalesContractAllocation { SalesInvoiceItemKey = group.ItemKey, Volume = group.Volume, OwnsDeliveryDifference = group.Owns },
            new SalesInvoiceItem
            {
                Key = group.ItemKey, ItemCode = group.ItemCode, UnitOfMeasureCode = group.UnitOfMeasureCode,
                Quantity = group.Quantity, ReturnedQuantityAtDelivery = group.ReturnedQuantityAtDelivery,
                DeliveredQuantity = group.DeliveredQuantity, QuantityLoss = group.QuantityLoss, DeliveryStatus = group.DeliveryStatus,
            });

        if (assessment == CoverageAssessment.Provisional && group.Owns && group.ItemKey == delivery.Key)
            effective -= delivery.Quantity - delivery.ReturnedQuantity - delivery.TicketDeliveredQuantity;

        return effective;
    }

    private async Task<Dictionary<Guid, DeliveryRow>> DeliveriesAsync(List<Guid> deliveryKeys) =>
        await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => deliveryKeys.Contains(i.Key!.Value)
                        // Documento só fiscal (complemento, devolução fiscal) não entrega nada.
                        && i.SalesInvoice!.InvoiceType != SalesInvoiceType.Complement
                        && i.SalesInvoice.InvoiceType != SalesInvoiceType.FiscalReturn
                        // Nota avulsa com efeito no contrato não é entrega (fica para o projeto 2): sai das linhas, do Real
                        // e da contagem; as alocações e vínculos dela caem junto, por não terem entrega.
                        && !context.SalesContractsAllocations.Any(a => a.SalesInvoiceItemKey == i.Key!.Value
                                                                       && a.Origin == SalesContractAllocationOrigin.FiscalAdjustment))
            .Select(i => new DeliveryRow
            {
                Key = i.Key!.Value,
                InvoiceKey = i.SalesInvoiceKey!.Value,
                InvoiceNumber = i.SalesInvoice!.InvoiceNumber,
                TaxDocumentNumber = i.SalesInvoice.TaxDocumentNumber,
                InvoiceDate = i.SalesInvoice.InvoiceDate,
                ShipmentLoadKey = i.SalesInvoice.ShipmentLoadKey,
                LoadCode = i.SalesInvoice.ShipmentLoad!.Code,
                ItemCode = i.ItemCode,
                UnitOfMeasureCode = i.UnitOfMeasureCode,
                Quantity = i.Quantity,
                ReturnedQuantity = i.ReturnedQuantity,
                DeliveredQuantity = i.DeliveredQuantity,
                QuantityLoss = i.QuantityLoss,
                TicketDeliveredQuantity = i.TicketDeliveredQuantity,
                DeliveryStatus = i.DeliveryStatus,
            })
            .ToDictionaryAsync(d => d.Key);

    /// <summary>Ledger da entrega e das devoluções dela, somado no servidor por item, contrato e dona.</summary>
    private async Task<List<AllocationGroup>> AllocationsAsync(List<Guid> deliveryKeys, Guid? contractKey)
    {
        var lines = context.SalesContractsAllocations.AsNoTracking()
            .Where(a => deliveryKeys.Contains(a.SalesInvoiceItemKey)
                        || (a.SalesInvoiceItem!.SalesInvoice!.InvoiceType == SalesInvoiceType.Return
                            && a.SalesInvoiceItem.SalesInvoiceItemOriginKey != null
                            && deliveryKeys.Contains(a.SalesInvoiceItem.SalesInvoiceItemOriginKey.Value)));
        if (contractKey is { } key)
            lines = lines.Where(a => a.SalesContractKey == key);

        return await lines
            .Select(a => new
            {
                ItemKey = a.SalesInvoiceItemKey,
                DeliveryKey = a.SalesInvoiceItem!.SalesInvoice!.InvoiceType == SalesInvoiceType.Return
                              && a.SalesInvoiceItem.SalesInvoiceItemOriginKey != null
                    ? a.SalesInvoiceItem.SalesInvoiceItemOriginKey.Value
                    : a.SalesInvoiceItemKey,
                ContractKey = a.SalesContractKey,
                ContractCode = a.SalesContract!.Code,
                Owns = a.OwnsDeliveryDifference,
                a.SalesInvoiceItem.ItemCode,
                a.SalesInvoiceItem.UnitOfMeasureCode,
                a.SalesInvoiceItem.Quantity,
                a.SalesInvoiceItem.ReturnedQuantityAtDelivery,
                a.SalesInvoiceItem.DeliveredQuantity,
                a.SalesInvoiceItem.QuantityLoss,
                a.SalesInvoiceItem.DeliveryStatus,
                a.Volume,
            })
            .GroupBy(a => new
            {
                a.ItemKey, a.DeliveryKey, a.ContractKey, a.ContractCode, a.Owns, a.ItemCode, a.UnitOfMeasureCode, a.Quantity,
                a.ReturnedQuantityAtDelivery, a.DeliveredQuantity, a.QuantityLoss, a.DeliveryStatus,
            })
            .Select(g => new AllocationGroup
            {
                ItemKey = g.Key.ItemKey,
                DeliveryKey = g.Key.DeliveryKey,
                ContractKey = g.Key.ContractKey,
                ContractCode = g.Key.ContractCode,
                Owns = g.Key.Owns,
                ItemCode = g.Key.ItemCode,
                UnitOfMeasureCode = g.Key.UnitOfMeasureCode,
                Quantity = g.Key.Quantity,
                ReturnedQuantityAtDelivery = g.Key.ReturnedQuantityAtDelivery,
                DeliveredQuantity = g.Key.DeliveredQuantity,
                QuantityLoss = g.Key.QuantityLoss,
                DeliveryStatus = g.Key.DeliveryStatus,
                Volume = g.Sum(a => a.Volume),
            })
            .ToListAsync();
    }

    /// <summary>Todos os vínculos das entregas (o histórico estornado vai para a lista; os totais filtram).</summary>
    private async Task<List<LinkRow>> LinksAsync(List<Guid> deliveryKeys, Guid? contractKey)
    {
        // Vínculo sem linha de documento (ajuste contábil da parte B) não tem NF para o resumo: fica de fora.
        var nullableKeys = deliveryKeys.Select(k => (Guid?)k).ToList();
        var links = context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Side == FiscalCoverageSide.Sale && nullableKeys.Contains(l.DeliveryItemKey) && l.SalesInvoiceItemKey != null);
        if (contractKey is { } key)
            links = links.Where(l => l.SalesContractKey == key);

        return await links
            .Select(l => new LinkRow
            {
                Link = l,
                InvoiceKey = l.SalesInvoiceItem!.SalesInvoiceKey!.Value,
                ContractCode = l.SalesContract!.Code,
                LoadCode = l.ShipmentLoad!.Code,
                InvoiceNumber = l.SalesInvoiceItem.SalesInvoice!.InvoiceNumber,
                TaxDocumentNumber = l.SalesInvoiceItem.SalesInvoice.TaxDocumentNumber,
                AccessKey = l.SalesInvoiceItem.SalesInvoice.ChaveNFe,
                InvoiceDate = l.SalesInvoiceItem.SalesInvoice.InvoiceDate,
                InvoiceType = l.SalesInvoiceItem.SalesInvoice.InvoiceType,
                InvoiceStatus = l.SalesInvoiceItem.SalesInvoice.InvoiceStatus,
                NfeStatus = l.SalesInvoiceItem.SalesInvoice.NfeStatus,
                SapNoteCancelledAt = l.SalesInvoiceItem.SalesInvoice.SapNoteCancelledAt,
                FiscalKeyVerifiedAt = l.SalesInvoiceItem.SalesInvoice.FiscalKeyVerifiedAt,
                WithoutTaxDocument = l.SalesInvoiceItem.SalesInvoice.WithoutTaxDocument,
                TaxDocumentKind = l.SalesInvoiceItem.SalesInvoice.TaxDocumentKind,
                TaxDocumentIssuedByThirdParty = l.SalesInvoiceItem.SalesInvoice.TaxDocumentIssuedByThirdParty,
            })
            .ToListAsync();
    }

    /// <summary>
    /// Ajustes contábeis (§5.3) das entregas, de todas as situações (o estornado vai para o histórico da lista; os totais só
    /// somam o Active). Consulta própria, sem navegar para linha ou documento: o vínculo não tem NF.
    /// </summary>
    private async Task<List<LinkRow>> AccountingAdjustmentsAsync(List<Guid> deliveryKeys, Guid? contractKey)
    {
        var nullableKeys = deliveryKeys.Select(k => (Guid?)k).ToList();
        var links = context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Side == FiscalCoverageSide.Sale && nullableKeys.Contains(l.DeliveryItemKey)
                        && l.Kind == FiscalCoverageKind.AccountingAdjustment);
        if (contractKey is { } key)
            links = links.Where(l => l.SalesContractKey == key);

        return await links
            .Select(l => new LinkRow { Link = l, ContractCode = l.SalesContract!.Code, LoadCode = l.ShipmentLoad!.Code })
            .ToListAsync();
    }

    /// <summary>Fator de kg por produto e unidade (<see cref="PurchaseFiscalReconciliationRules.KgFactor"/>); nulo sem fator.</summary>
    private Task<Dictionary<(string ItemCode, string Unit), decimal?>> KgFactorsAsync(IEnumerable<(string ItemCode, string Unit)> lines) =>
        KgFactorsAsync(context, lines);

    internal static async Task<Dictionary<(string ItemCode, string Unit), decimal?>> KgFactorsAsync(AppDbContext context,
        IEnumerable<(string ItemCode, string Unit)> lines)
    {
        var distinct = lines.Distinct().ToList();
        var codes = distinct.Where(l => PurchaseFiscalReconciliationRules.KgFactor(l.Unit, null) is null)
            .Select(l => l.ItemCode).Distinct().ToList();
        var complements = codes.Count == 0
            ? []
            : await context.ItemComplements.AsNoTracking().Where(c => codes.Contains(c.ItemCode)).ToListAsync();

        return distinct.ToDictionary(l => l, l => PurchaseFiscalReconciliationRules.KgFactor(l.Unit,
            complements.FirstOrDefault(c => c.ItemCode == l.ItemCode)));
    }

    /// <summary>Documento só com o que <see cref="FiscalCoverageRules.StateOf"/> lê.</summary>
    private static SalesInvoice Invoice(LinkRow l) => new()
    {
        Key = l.InvoiceKey, CardCode = string.Empty, InvoiceDate = l.InvoiceDate, InvoiceType = l.InvoiceType,
        InvoiceStatus = l.InvoiceStatus, NfeStatus = l.NfeStatus, SapNoteCancelledAt = l.SapNoteCancelledAt,
        FiscalKeyVerifiedAt = l.FiscalKeyVerifiedAt, WithoutTaxDocument = l.WithoutTaxDocument,
        TaxDocumentKind = l.TaxDocumentKind, TaxDocumentIssuedByThirdParty = l.TaxDocumentIssuedByThirdParty,
        TaxDocumentNumber = l.TaxDocumentNumber,
    };

    private static FiscalCoverageLinkDto ToDto(LinkRow row)
    {
        var accounting = row.Link.Kind == FiscalCoverageKind.AccountingAdjustment;
        return new FiscalCoverageLinkDto
        {
            Key = row.Link.Key,
            SalesInvoiceKey = row.InvoiceKey,
            SalesInvoiceItemKey = row.Link.SalesInvoiceItemKey ?? Guid.Empty,
            DeliveryItemKey = row.Link.DeliveryItemKey ?? Guid.Empty,
            SalesContractKey = row.Link.SalesContractKey ?? Guid.Empty,
            ShipmentLoadKey = row.Link.ShipmentLoadKey,
            InvoiceNumber = row.InvoiceNumber ?? string.Empty,
            TaxDocumentNumber = row.TaxDocumentNumber ?? string.Empty,
            AccessKey = row.AccessKey ?? string.Empty,
            ContractCode = row.ContractCode ?? string.Empty,
            LoadCode = row.LoadCode ?? string.Empty,
            Kind = row.Link.Kind.ToString(),
            IsAdjustment = accounting || IsAdjustmentKind(row.Link.Kind),
            Origin = row.Link.Origin.ToString(),
            Status = row.Link.Status.ToString(),
            // Ajuste contábil não tem NF: chaves do documento Guid.Empty (InvoiceKey e linha nulos), número, chave e NF-e vazios.
            NfeStatus = accounting ? string.Empty : row.NfeStatus.ToString(),
            Quantity = row.Link.Quantity,
            Amount = row.Link.Amount,
            CreatedAt = row.Link.CreatedAt,
            CreatedBy = row.Link.CreatedBy,
            ReversedAt = row.Link.ReversedAt,
            ReversedBy = row.Link.ReversedBy,
            ReversalReason = row.Link.ReversalReason,
            AdjustmentReason = row.Link.AdjustmentReason,
            AccountingReference = row.Link.AccountingReference,
        };
    }

    internal static decimal Kg(decimal value) => decimal.Round(value, 3, MidpointRounding.ToEven);

    internal static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.ToEven);
}
