using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Helpers;

namespace SiagroB1.Reports.Services;

/// <summary>
/// Devoluções de venda confirmadas que ainda não têm nota fiscal (GAC-1226). Uma linha por devolução.
/// O critério repete o de <c>SalesReturnTaxDocument</c> (Application), que o Reports não referencia; o teste
/// <c>ReportFilterSelectsTheSameDocumentsAsSalesReturnTaxDocument</c> impede que os dois se separem.
/// Em aberto = Pendente, Rejeitada ou Em processamento. Só leitura.
/// </summary>
public class SalesReturnsPendingTaxDocumentReportService(
    IUnitOfWork db,
    IFastReportService reportService,
    IConfiguration configuration,
    TimeProvider? clock = null)
{
    public async Task<List<SalesReturnsPendingTaxDocumentRowDto>> BuildRowsAsync(SalesReturnsPendingTaxDocumentRequest request)
    {
        var today = DashboardClock.TodayAt((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var from = request.DateFrom.Date;
        var toExclusive = request.DateTo.Date.AddDays(1);

        var query = db.Context.SalesInvoices
            .AsNoTracking()
            .Include(i => i.Items)
            .Include(i => i.Branch)
            .Where(i => i.IsNfeReturn && i.InvoiceStatus == InvoiceStatus.Confirmed)
            .Where(i => i.InvoiceDate >= from && i.InvoiceDate < toExclusive);

        if (!request.IncludeResolved)
            query = query.Where(i => !i.TaxDocumentIssuedByThirdParty && i.NfeStatus != NfeStatus.Authorized);
        if (!string.IsNullOrWhiteSpace(request.BranchCode))
            query = query.Where(i => i.BranchCode == request.BranchCode);
        if (!string.IsNullOrWhiteSpace(request.CardCode))
            query = query.Where(i => i.CardCode == request.CardCode);

        var invoices = await query.ToListAsync();
        if (invoices.Count == 0)
            return [];

        // Sem navegação para a recusa: ela é lida à parte, pelas chaves.
        var refusalKeys = invoices
            .Where(i => i.ShipmentLoadRefusalKey != null)
            .Select(i => i.ShipmentLoadRefusalKey!.Value)
            .Distinct()
            .ToList();
        var refusals = (await db.Context.ShipmentLoadRefusals.AsNoTracking()
                .Where(r => refusalKeys.Contains(r.Key!.Value))
                .Select(r => new RefusalInfo(r.Key!.Value, r.ShipmentLoadKey, r.Reason))
                .ToListAsync())
            .ToDictionary(r => r.Key);

        var loadKeys = invoices
            .Select(i => LoadKeyOf(i, refusals))
            .Where(k => k != null)
            .Select(k => k!.Value)
            .Distinct()
            .ToList();
        var loadCodes = (await db.Context.ShipmentLoads.AsNoTracking()
                .Where(l => loadKeys.Contains(l.Key))
                .Select(l => new { l.Key, l.Code })
                .ToListAsync())
            .ToDictionary(l => l.Key, l => l.Code ?? "");

        var originKeys = invoices
            .Where(i => i.SalesInvoiceOriginKey != null)
            .Select(i => i.SalesInvoiceOriginKey!.Value)
            .Distinct()
            .ToList();
        var origins = (await db.Context.SalesInvoices.AsNoTracking()
                .Where(o => originKeys.Contains(o.Key))
                .Select(o => new OriginInfo(o.Key, o.InvoiceNumber, o.TaxDocumentNumber, o.TaxDocumentSeries))
                .ToListAsync())
            .ToDictionary(o => o.Key);

        var rows = invoices.Select(i =>
        {
            var date = (i.InvoiceDate ?? DateTime.MinValue).Date;
            RefusalInfo? refusal = null;
            if (i.ShipmentLoadRefusalKey is { } refusalKey && refusals.TryGetValue(refusalKey, out var foundRefusal))
                refusal = foundRefusal;
            OriginInfo? origin = null;
            if (i.SalesInvoiceOriginKey is { } originKey && origins.TryGetValue(originKey, out var foundOrigin))
                origin = foundOrigin;
            var loadCode = "";
            if (LoadKeyOf(i, refusals) is { } loadKey && loadCodes.TryGetValue(loadKey, out var code))
                loadCode = code;

            var (state, resolvedAt) = Classify(i);
            // Nota do cliente anterior à devolução não gera dias negativos.
            // Resolvida sem data (nota informada sem emissão, NF-e sem data de autorização): 0 dia, nunca "aberta até hoje".
            var resolvedRow = i.TaxDocumentIssuedByThirdParty || i.NfeStatus == NfeStatus.Authorized;
            var daysOpen = resolvedAt is { } resolved
                ? Math.Max(0, (resolved.Date - date).Days)
                : resolvedRow ? 0 : Math.Max(0, (today - date).Days);

            return new SalesReturnsPendingTaxDocumentRowDto
            {
                InvoiceNumber = i.InvoiceNumber ?? "",
                InvoiceDate = date,
                BranchCode = i.BranchCode ?? "",
                BranchName = ReportText.BranchName(i.Branch, i.BranchCode),
                CardCode = i.CardCode,
                CardName = ReportText.Partner(i.CardCode, i.CardName),
                OriginInvoiceNumber = origin?.InvoiceNumber ?? "",
                OriginTaxDocumentNumber = origin?.TaxDocumentNumber ?? "",
                OriginTaxDocumentSeries = origin?.TaxDocumentSeries ?? "",
                ShipmentLoadCode = loadCode,
                ItemSummary = i.Items.Count == 1
                    ? ReportText.Product(i.Items.First().ItemCode, i.Items.First().ItemName)
                    : $"{i.Items.Count} itens",
                Quantity = i.Items.Sum(x => x.Quantity),
                TotalValue = i.Items.Sum(x => x.GrandTotal),
                Reason = refusal?.Reason ?? "",
                CreatedBy = i.CreatedBy ?? "",
                State = state,
                ResolvedAt = resolvedAt,
                DaysOpen = daysOpen,
            };
        }).ToList();

        return rows
            .OrderBy(r => r.BranchCode, StringComparer.Ordinal)
            .ThenByDescending(r => r.DaysOpen)
            .ThenBy(r => r.InvoiceNumber, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<byte[]> ExecuteAsync(SalesReturnsPendingTaxDocumentRequest request)
    {
        var rows = await BuildRowsAsync(request);

        var parts = new List<string> { ReportText.Period("Devolução", request.DateFrom, request.DateTo) };
        if (!string.IsNullOrWhiteSpace(request.BranchCode))
            parts.Add($"Filial: {ReportText.Describe(rows.FirstOrDefault()?.BranchName, request.BranchCode)}");
        if (!string.IsNullOrWhiteSpace(request.CardCode))
            parts.Add($"Cliente: {ReportText.Describe(rows.FirstOrDefault()?.CardName, request.CardCode)}");

        var parameters = new Dictionary<string, object>
        {
            ["pFilters"] = ReportText.JoinFilters(parts),
            ["pSubtitle"] = request.IncludeResolved ? "Inclui devoluções já resolvidas" : "",
            [FastReportService.StandaloneParameter] = ErpMode.IsStandalone(configuration),
        };

        return await reportService.GeneratePdfAsync(
            "SalesReturnsPendingTaxDocument.frx", rows, "SalesReturnsPendingTaxDocument", "SalesReturnsPendingTaxDocument", parameters);
    }

    /// <summary>Rótulo da situação da nota e data em que foi resolvida (nula enquanto em aberto).</summary>
    private static (string State, DateTime? ResolvedAt) Classify(SalesInvoice i)
    {
        if (i.TaxDocumentIssuedByThirdParty)
            return ("Informada", i.TaxDocumentIssueDate);

        return i.NfeStatus switch
        {
            NfeStatus.Authorized => ("Emitida", i.NfeAuthorizedAt),
            NfeStatus.Processing => ("Em processamento", null),
            NfeStatus.Rejected or NfeStatus.Denied => (
                string.IsNullOrWhiteSpace(i.NfeStatusReason) ? "Rejeitada" : $"Rejeitada: {i.NfeStatusReason.Trim()}", null),
            _ => ("Pendente", null),
        };
    }

    /// <summary>Carga da própria devolução ou, na falta, a da recusa de origem ("Devolver" não tem carga).</summary>
    private static Guid? LoadKeyOf(SalesInvoice i, Dictionary<Guid, RefusalInfo> refusals)
    {
        if (i.ShipmentLoadKey is { } own)
            return own;
        if (i.ShipmentLoadRefusalKey is { } refusalKey && refusals.TryGetValue(refusalKey, out var refusal))
            return refusal.ShipmentLoadKey;
        return null;
    }

    private sealed record RefusalInfo(Guid Key, Guid ShipmentLoadKey, string Reason);

    private sealed record OriginInfo(Guid Key, string? InvoiceNumber, string? TaxDocumentNumber, string? TaxDocumentSeries);
}
