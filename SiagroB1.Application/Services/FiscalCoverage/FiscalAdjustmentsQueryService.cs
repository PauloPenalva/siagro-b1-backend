using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Filtros da lista "Ajustes fiscais de venda". <see cref="Status"/> é o nome de <see cref="InvoiceStatus"/>; a data final
/// inclui o dia inteiro.
/// </summary>
public sealed record FiscalAdjustmentListFilter(string? CardCode, Guid? SalesContractKey, string? CustomerContractNumber,
    string? Status, bool OnlyUnallocated, DateTime? DateFrom, DateTime? DateTo);

/// <summary>
/// Busca de entregas do rateio, por um de três caminhos, nesta precedência: o documento já criado (<see cref="Key"/>), a linha
/// da NF citada (<see cref="OriginItemKey"/>) ou o cliente (<see cref="CardCode"/>, devolução do cliente sem NF citada; sem
/// <see cref="ItemCode"/>, qualquer produto dele). <see cref="OnlyFinalWithBalance"/>: só entregas definitivas com saldo (ajuste
/// contábil).
/// </summary>
public sealed record FiscalAdjustmentDeliverySearch(Guid? Key, Guid? OriginItemKey, Guid? SalesContractKey,
    string? CustomerContractNumber, string? InvoiceNumber, string? TaxDocumentNumber, string? LoadCode,
    string? CardCode = null, string? ItemCode = null, bool OnlyFinalWithBalance = false);

/// <summary>
/// Consultas da tela "Ajustes fiscais de venda" (GAC-1226 §9): a lista de complementos e devoluções fiscais com o saldo a
/// ratear de TODOS os documentos em lote (uma consulta de linhas e uma de vínculos por bloco de 500 documentos, nunca uma
/// por documento) e a busca de entregas. O saldo usa a mesma regra do resumo do documento
/// (<c>FiscalCoverageSummaryService.Remaining</c>; documento morto = 0). Vazias em STANDALONE ou com a cobertura desligada;
/// a chave "Ajustes fiscais" só barra criar, então a lista segue com ela desligada.
/// </summary>
public class FiscalAdjustmentsQueryService(AppDbContext context, IConfiguration configuration, FiscalCoverageSummaryService summary)
{
    public const int ListLimit = 500;
    public const int SearchLimit = 200;
    private const int Chunk = 500;

    private sealed class DocRow
    {
        public Guid Key { get; init; }
        public string? InvoiceNumber { get; init; }
        public SalesInvoiceType InvoiceType { get; init; }
        public InvoiceStatus? InvoiceStatus { get; init; }
        public NfeStatus NfeStatus { get; init; }
        public string? TaxDocumentNumber { get; init; }
        public DateTime? InvoiceDate { get; init; }
        public string CardCode { get; init; } = string.Empty;
        public string? CardName { get; init; }
        public string? OriginInvoiceNumber { get; init; }
        public string? OriginTaxDocumentNumber { get; init; }
        public string? LoadCode { get; init; }
        public DateTime? SapNoteCancelledAt { get; init; }
        public DateTime? FiscalKeyVerifiedAt { get; init; }
        public bool WithoutTaxDocument { get; init; }
        public TaxDocumentKind TaxDocumentKind { get; init; }
        public bool TaxDocumentIssuedByThirdParty { get; init; }

        /// <summary>Devolução do cliente (devolução fiscal com NF do cliente), comparada na projeção pelas duas colunas.</summary>
        public bool IssuedByCustomer { get; init; }
    }

    public async Task<List<FiscalAdjustmentRowDto>> ListAsync(FiscalAdjustmentListFilter filter)
    {
        var settings = await FiscalCoverageManualGuard.TrySettingsAsync(context, configuration);
        if (settings is null)
            return [];

        InvoiceStatus? status = null;
        if (!string.IsNullOrWhiteSpace(filter.Status))
            status = Enum.TryParse<InvoiceStatus>(filter.Status.Trim(), true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : throw new DefaultException($"Situação inválida: {filter.Status}.");

        var documents = context.SalesInvoices.AsNoTracking()
            .Where(i => i.InvoiceType == SalesInvoiceType.Complement || i.InvoiceType == SalesInvoiceType.FiscalReturn);
        if (!string.IsNullOrWhiteSpace(filter.CardCode))
        {
            var cardCode = filter.CardCode.Trim();
            documents = documents.Where(i => i.CardCode == cardCode);
        }
        if (status is { } wanted)
            documents = documents.Where(i => i.InvoiceStatus == wanted);
        if (filter.DateFrom is { } from)
        {
            var start = from.Date;
            documents = documents.Where(i => i.InvoiceDate >= start);
        }
        if (filter.DateTo is { } to)
        {
            var end = to.Date.AddDays(1);
            documents = documents.Where(i => i.InvoiceDate < end);
        }
        // Contrato: o das entregas com vínculo vigente do documento ou o da NF citada.
        if (filter.SalesContractKey is { } contractKey)
            documents = documents.Where(i =>
                context.FiscalCoverageLinks.Any(l => l.SalesInvoiceItemKey != null && l.SalesInvoiceItem!.SalesInvoiceKey == i.Key
                                                     && l.Status != FiscalCoverageStatus.Reversed && l.SalesContractKey == contractKey)
                || context.SalesContractsAllocations.Any(a => a.SalesContractKey == contractKey
                                                              && a.SalesInvoiceItem!.SalesInvoiceKey == i.SalesInvoiceOriginKey));
        if (!string.IsNullOrWhiteSpace(filter.CustomerContractNumber))
        {
            var text = filter.CustomerContractNumber.Trim();
            documents = documents.Where(i =>
                context.FiscalCoverageLinks.Any(l => l.SalesInvoiceItemKey != null && l.SalesInvoiceItem!.SalesInvoiceKey == i.Key
                                                     && l.Status != FiscalCoverageStatus.Reversed
                                                     && l.SalesContract!.Complement!.Contains(text))
                || context.SalesContractsAllocations.Any(a => a.SalesContract!.Complement!.Contains(text)
                                                              && a.SalesInvoiceItem!.SalesInvoiceKey == i.SalesInvoiceOriginKey));
        }

        var ordered = documents.OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.InvoiceNumber).ThenBy(i => i.Key);
        var rows = await (filter.OnlyUnallocated ? ordered : ordered.Take(ListLimit))
            .Select(i => new DocRow
            {
                Key = i.Key, InvoiceNumber = i.InvoiceNumber, InvoiceType = i.InvoiceType, InvoiceStatus = i.InvoiceStatus,
                NfeStatus = i.NfeStatus, TaxDocumentNumber = i.TaxDocumentNumber, InvoiceDate = i.InvoiceDate,
                CardCode = i.CardCode, CardName = i.CardName,
                OriginInvoiceNumber = i.SalesInvoiceOrigin!.InvoiceNumber,
                OriginTaxDocumentNumber = i.SalesInvoiceOrigin.TaxDocumentNumber,
                LoadCode = i.ShipmentLoad!.Code,
                SapNoteCancelledAt = i.SapNoteCancelledAt, FiscalKeyVerifiedAt = i.FiscalKeyVerifiedAt,
                WithoutTaxDocument = i.WithoutTaxDocument, TaxDocumentKind = i.TaxDocumentKind,
                TaxDocumentIssuedByThirdParty = i.TaxDocumentIssuedByThirdParty,
                IssuedByCustomer = i.InvoiceType == SalesInvoiceType.FiscalReturn && i.TaxDocumentIssuedByThirdParty,
            })
            .ToListAsync();

        var result = new List<FiscalAdjustmentRowDto>(rows.Count);
        foreach (var block in rows.Chunk(Chunk))
            result.AddRange(await RowsAsync(block, settings.StartDate));

        if (filter.OnlyUnallocated)
            result = result
                .Where(r => r.RemainingAmount > 0m || r.RemainingQuantity > FiscalCoverageRules.QuantityTolerance)
                .Take(ListLimit)
                .ToList();
        return result;
    }

    /// <summary>Linhas e vínculos vigentes do bloco em duas consultas; fatores de kg em uma.</summary>
    private async Task<List<FiscalAdjustmentRowDto>> RowsAsync(DocRow[] block, DateTime startDate)
    {
        var keys = block.Select(d => d.Key).ToList();
        var lineKeysByDocument = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.SalesInvoiceKey != null && keys.Contains(i.SalesInvoiceKey.Value))
            .Select(i => new
            {
                Key = i.Key!.Value, DocumentKey = i.SalesInvoiceKey!.Value, i.ItemCode, i.UnitOfMeasureCode, i.Quantity, i.UnitPrice,
                i.SapLineTotal, i.ValueOnly,
            })
            .ToListAsync();
        var lineKeys = lineKeysByDocument.Select(l => (Guid?)l.Key).ToList();
        var linked = (await context.FiscalCoverageLinks.AsNoTracking()
                .Where(l => lineKeys.Contains(l.SalesInvoiceItemKey) && l.Status != FiscalCoverageStatus.Reversed)
                .Select(l => new { l.SalesInvoiceItemKey, l.Quantity, l.Amount })
                .ToListAsync())
            .GroupBy(l => l.SalesInvoiceItemKey!.Value)
            .ToDictionary(g => g.Key, g => (Quantity: g.Sum(l => l.Quantity), Amount: g.Sum(l => l.Amount)));
        var factors = await FiscalCoverageSummaryService.KgFactorsAsync(context,
            lineKeysByDocument.Where(l => !l.ValueOnly).Select(l => (l.ItemCode, l.UnitOfMeasureCode)));
        var linesByDocument = lineKeysByDocument.ToLookup(l => l.DocumentKey);

        var rows = new List<FiscalAdjustmentRowDto>(block.Length);
        foreach (var d in block)
        {
            var document = new SalesInvoice
            {
                Key = d.Key, CardCode = string.Empty, InvoiceDate = d.InvoiceDate, InvoiceType = d.InvoiceType,
                InvoiceStatus = d.InvoiceStatus, NfeStatus = d.NfeStatus, SapNoteCancelledAt = d.SapNoteCancelledAt,
                FiscalKeyVerifiedAt = d.FiscalKeyVerifiedAt, WithoutTaxDocument = d.WithoutTaxDocument,
                TaxDocumentKind = d.TaxDocumentKind, TaxDocumentIssuedByThirdParty = d.TaxDocumentIssuedByThirdParty,
                TaxDocumentNumber = d.TaxDocumentNumber,
            };
            var dead = FiscalCoverageRules.ReversesLinks(FiscalCoverageRules.StateOf(document, startDate));

            decimal quantity = 0m, amount = 0m, remainingQuantity = 0m, remainingAmount = 0m;
            var valueOnly = false;
            foreach (var l in linesByDocument[d.Key])
            {
                var line = new SalesInvoiceItem
                {
                    ItemCode = l.ItemCode, UnitOfMeasureCode = l.UnitOfMeasureCode, Quantity = l.Quantity, UnitPrice = l.UnitPrice,
                    SapLineTotal = l.SapLineTotal, ValueOnly = l.ValueOnly,
                };
                var factor = l.ValueOnly ? null : factors.GetValueOrDefault((l.ItemCode, l.UnitOfMeasureCode));
                valueOnly |= l.ValueOnly;
                amount += Math.Abs(FiscalCoverageRules.LineAmount(line));
                if (factor is { } f)
                    quantity += FiscalCoverageSummaryService.Kg(Math.Abs(l.Quantity) * f);
                if (dead)
                    continue;
                var (linkedQuantity, linkedAmount) = linked.GetValueOrDefault(l.Key);
                var (rq, ra) = FiscalCoverageSummaryService.Remaining(line, factor, linkedQuantity, linkedAmount,
                    signed: d.IssuedByCustomer);
                remainingQuantity += rq;
                remainingAmount += ra;
            }

            rows.Add(new FiscalAdjustmentRowDto
            {
                Key = d.Key,
                InvoiceNumber = d.InvoiceNumber ?? string.Empty,
                Type = d.InvoiceType.ToString(),
                InvoiceStatus = d.InvoiceStatus?.ToString() ?? string.Empty,
                NfeStatus = d.NfeStatus.ToString(),
                TaxDocumentNumber = d.TaxDocumentNumber ?? string.Empty,
                InvoiceDate = d.InvoiceDate,
                CardCode = d.CardCode,
                CardName = d.CardName ?? string.Empty,
                OriginInvoiceNumber = d.OriginInvoiceNumber ?? string.Empty,
                OriginTaxDocumentNumber = d.OriginTaxDocumentNumber ?? string.Empty,
                LoadCode = d.LoadCode ?? string.Empty,
                Quantity = quantity,
                Amount = FiscalCoverageSummaryService.Money(amount),
                RemainingQuantity = remainingQuantity,
                RemainingAmount = remainingAmount,
                ValueOnly = valueOnly,
                IssuedByCustomer = d.IssuedByCustomer,
            });
        }

        return rows;
    }

    /// <summary>
    /// Entregas que o documento (<see cref="FiscalAdjustmentDeliverySearch.Key"/>) ou a linha da NF citada
    /// (<see cref="FiscalAdjustmentDeliverySearch.OriginItemKey"/>) pode ratear: sempre do cliente e, com "mesmo produto",
    /// do produto dele. Até <see cref="SearchLimit"/>.
    /// </summary>
    public async Task<List<FiscalCoverageDeliveryDto>> SearchDeliveriesAsync(FiscalAdjustmentDeliverySearch search)
    {
        if (search.Key is null && search.OriginItemKey is null && string.IsNullOrWhiteSpace(search.CardCode))
            throw new DefaultException("Informe o documento de ajuste, a linha da NF citada ou o cliente.");
        if (await FiscalCoverageManualGuard.TrySettingsAsync(context, configuration) is null)
            return [];

        string cardCode;
        string? itemCode;
        var byCustomer = false;
        if (search.Key is { } key)
        {
            var document = await context.SalesInvoices.AsNoTracking()
                               .Where(i => i.Key == key)
                               .Select(i => new { i.InvoiceType, i.CardCode, ItemCode = i.Items.Select(x => x.ItemCode).FirstOrDefault() })
                               .FirstOrDefaultAsync()
                           ?? throw new NotFoundException("Documento de ajuste não encontrado.");
            if (document.InvoiceType is not (SalesInvoiceType.Complement or SalesInvoiceType.FiscalReturn))
                throw new DefaultException("O documento não é um ajuste fiscal.");
            (cardCode, itemCode) = (document.CardCode, document.ItemCode ?? string.Empty);
        }
        else if (search.OriginItemKey is not null)
        {
            var line = await context.SalesInvoicesItems.AsNoTracking()
                           .Where(i => i.Key == search.OriginItemKey)
                           .Select(i => new { i.ItemCode, i.SalesInvoice!.CardCode })
                           .FirstOrDefaultAsync()
                       ?? throw new NotFoundException("Linha da NF não encontrada.");
            (cardCode, itemCode) = (line.CardCode, line.ItemCode);
        }
        else
        {
            (cardCode, itemCode) = (search.CardCode!.Trim(), string.IsNullOrWhiteSpace(search.ItemCode) ? null : search.ItemCode.Trim());
            byCustomer = true;
        }

        return await summary.SearchAdjustmentDeliveriesAsync(cardCode, itemCode,
            new FiscalCoverageSummaryService.DeliverySearchFilter(search.SalesContractKey, search.CustomerContractNumber,
                search.InvoiceNumber, search.TaxDocumentNumber, search.LoadCode),
            SearchLimit, search.OnlyFinalWithBalance, alwaysFilterByItem: byCustomer);
    }
}
