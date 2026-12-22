using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// "Fiscal = valor das NFs" (GAC-1226, conferência real de 21/12/2026). O SAP grava o preço da linha com 6 casas: 40.000 kg
/// × 1,98333333 vale R$ 79.333,33 no Siagro e R$ 79.333,32 na nota do SAP (OINV 310038). Aqui se lê, uma vez por linha, o
/// total da linha da nota do SAP — <c>INV1.LineTotal</c>, ou <c>RIN1.LineTotal</c> da nota de crédito da devolução —, a
/// mesma base de <see cref="SalesInvoiceItem.Total"/> (quantidade × preço, sem imposto, frete nem retenção: o esboço manda
/// só quantidade e preço), e se grava em <see cref="SalesInvoiceItem.SapLineTotal"/>. A gravação passa pelo interceptor da
/// cobertura, que refaz os vínculos do sistema no valor do SAP (<c>FiscalCoverageLinkSync</c>) só quando o valor muda.
/// <para>Só documento emitido pelo Siagro no SAP (<c>SapDraftEntry</c> e <c>SapDocEntry</c>), vivo, com algum vínculo (também o estornado à mão,
/// que o "Vincular saldo" recompõe no valor da nota) ou só fiscal (complemento e devolução fiscal, mesmo sem rateio).
/// Fica com o valor do Siagro: nota informada à mão, devolução com nota do cliente, esboço ainda não efetivado e o vínculo
/// manual antigo com a nota do SAP (1 carga : N notas, sem correspondência de linha). A linha do SAP só serve se casar com a
/// do Siagro (mesmo número de linhas, produto, quantidade e total a no máximo alguns centavos); senão, nada.</para>
/// Roda no fim de cada rodada da sincronização com o SAP, com a cobertura ligada. Lê no máximo <see cref="MaxItems"/>
/// linhas por rodada, do documento mais novo para o mais antigo; cada documento grava sozinho, sob a trava dele (ocupado =
/// próxima rodada), e o que falha vai para o log como aviso e volta na próxima rodada.
/// </summary>
public class FiscalCoverageSapAmountService(AppDbContext context, SapErpDbContext sap,
    NfeNumberReservationService reservation, ILogger<FiscalCoverageSapAmountService>? logger = null, int maxItems = FiscalCoverageSapAmountService.MaxItems)
{
    private const int SettingsKey = 1;
    public const int MaxItems = 200;

    private sealed record Candidate(Guid Key, Guid InvoiceKey, int DocEntry, SapMarketingDocument Kind);
    private sealed record CandidateRow(Guid Key, Guid InvoiceKey, int DocEntry, SalesInvoiceType InvoiceType, bool IsNfeReturn);
    private sealed record Line(Guid Key, Guid InvoiceKey, string ItemCode, decimal Quantity, decimal UnitPrice)
    {
        public decimal Total => decimal.Round(Quantity * UnitPrice, 2, MidpointRounding.ToEven);
    }
    private sealed record SapLine(int DocEntry, int LineNum, string? ItemCode, decimal Quantity, decimal LineTotal);

    /// <returns>Quantas linhas receberam o total da nota do SAP.</returns>
    public async Task<int> ExecuteAsync(CancellationToken ct = default)
    {
        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate })
            .FirstOrDefaultAsync(ct);
        if (settings is not { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } start })
            return 0;

        var candidates = (await Candidates(start.Date).Take(maxItems).ToListAsync(ct))
            .Select(c => new Candidate(c.Key, c.InvoiceKey, c.DocEntry, SapDocumentRequestLog.DocumentKindOf(c.InvoiceType, c.IsNfeReturn)))
            .ToList();
        if (candidates.Count == 0)
            return 0;

        var docs = candidates.Select(c => (c.InvoiceKey, c.DocEntry, c.Kind)).Distinct().ToList();
        var invoiceKeys = docs.Select(d => (Guid?)d.InvoiceKey).ToList();
        var lines = await context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => invoiceKeys.Contains(i.SalesInvoiceKey))
            .Select(i => new Line(i.Key!.Value, i.SalesInvoiceKey!.Value, i.ItemCode, i.Quantity, i.UnitPrice))
            .ToListAsync(ct);
        var sapLines = await SapLinesAsync(docs, ct);

        var filled = 0;
        foreach (var (invoiceKey, docEntry, kind) in docs)
        {
            ct.ThrowIfCancellationRequested();
            var wanted = candidates.Where(c => c.InvoiceKey == invoiceKey).Select(c => c.Key).ToHashSet();
            var matched = Match(lines.Where(l => l.InvoiceKey == invoiceKey).ToList(),
                    sapLines.GetValueOrDefault((kind, docEntry)) ?? [])
                .Where(m => wanted.Contains(m.Key))
                .ToList();
            if (matched.Count == 0)
                continue;

            try
            {
                filled += await SaveUnderLockAsync(invoiceKey, docEntry, matched, ct);
            }
            catch (DefaultException e) when (e.Message == FiscalCoverageManualGuard.BusyMessage)
            {
                // Documento em outra operação (estorno à mão, faturamento...): fica para a próxima rodada.
                logger?.LogInformation("Cobertura fiscal: documento de saída {Key} ocupado; o valor da nota do SAP fica para a próxima rodada.",
                    invoiceKey);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Warning, não Error: o documento que falha volta em toda rodada e não pode encher o log de erros.
                logger?.LogWarning("Cobertura fiscal: valor da nota do SAP não gravado no documento de saída {Key} ({Reason}); a próxima rodada tenta de novo.",
                    invoiceKey, e.GetBaseException().Message);
            }
            finally
            {
                context.ChangeTracker.Clear();
            }
        }

        return filled;
    }

    /// <summary>
    /// Grava sob a trava do documento (a mesma do estorno e da criação à mão e dos passos da sincronização), relendo o
    /// documento e as linhas DEPOIS dela: o que mudou entre a seleção e a trava vale. O interceptor relê os vínculos do
    /// banco na gravação, então o estornado à mão nesse meio-tempo não é recriado.
    /// </summary>
    private async Task<int> SaveUnderLockAsync(Guid invoiceKey, int docEntry, List<(Guid Key, decimal Total)> matched,
        CancellationToken ct)
    {
        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoiceKey);
        context.ChangeTracker.Clear();

        var stillIssued = await context.SalesInvoices.AsNoTracking()
            .AnyAsync(i => i.Key == invoiceKey
                           && i.SapDocEntry == docEntry
                           && (i.InvoiceStatus == InvoiceStatus.Confirmed || i.InvoiceStatus == InvoiceStatus.Returned)
                           && i.NfeStatus != NfeStatus.Cancelled
                           && i.SapNoteCancelledAt == null, ct);
        if (!stillIssued)
            return 0;

        var keys = matched.Select(m => (Guid?)m.Key).ToList();
        var items = await context.Set<SalesInvoiceItem>()
            .Where(i => keys.Contains(i.Key) && i.SalesInvoiceKey == invoiceKey && i.SapLineTotal == null)
            .ToListAsync(ct);
        if (items.Count == 0)
            return 0;

        foreach (var item in items)
            item.SapLineTotal = matched.Single(m => m.Key == item.Key).Total;
        await context.SaveChangesAsync(ct);
        return items.Count;
    }

    /// <summary>
    /// Linhas com algum vínculo (vigente OU estornado: o estornado à mão será recomposto pelo "Vincular saldo", que precisa
    /// do valor da nota) de documento emitido pelo Siagro no SAP, ainda sem o total da nota; e toda linha de complemento ou
    /// devolução fiscal, com ou sem vínculo (o teto em R$ do rateio dela é o valor do SAP). Documento mais novo primeiro:
    /// a linha antiga que nunca casa desce na fila em vez de prendê-la. Traduz no SQL Server.
    /// </summary>
    private IQueryable<CandidateRow> Candidates(DateTime startDate)
    {
        var links = context.FiscalCoverageLinks.AsNoTracking();
        return context.Set<SalesInvoiceItem>().AsNoTracking()
            .Where(i => i.SapLineTotal == null
                        && i.SalesInvoice!.SapDocEntry != null
                        && i.SalesInvoice.SapDraftEntry != null
                        && !i.SalesInvoice.TaxDocumentIssuedByThirdParty
                        && (i.SalesInvoice.InvoiceType == SalesInvoiceType.Normal || i.SalesInvoice.InvoiceType == SalesInvoiceType.Return
                            || i.SalesInvoice.InvoiceType == SalesInvoiceType.Complement
                            || i.SalesInvoice.InvoiceType == SalesInvoiceType.FiscalReturn)
                        && i.SalesInvoice.InvoiceDate >= startDate
                        && (i.SalesInvoice.InvoiceStatus == InvoiceStatus.Confirmed || i.SalesInvoice.InvoiceStatus == InvoiceStatus.Returned)
                        && i.SalesInvoice.NfeStatus != NfeStatus.Cancelled
                        && i.SalesInvoice.SapNoteCancelledAt == null
                        // Documento só fiscal entra mesmo sem vínculo (O1): emitido sem rateio, o primeiro "Ratear" usa o
                        // valor da nota do SAP como teto. Enum comparado aqui, não IsFiscalOnly(): precisa traduzir.
                        && (i.SalesInvoice.InvoiceType == SalesInvoiceType.Complement
                            || i.SalesInvoice.InvoiceType == SalesInvoiceType.FiscalReturn
                            || links.Any(l => l.SalesInvoiceItemKey == i.Key)))
            .OrderByDescending(i => i.SalesInvoice!.InvoiceDate)
            .ThenBy(i => i.SalesInvoiceKey)
            .Select(i => new CandidateRow(i.Key!.Value, i.SalesInvoiceKey!.Value, i.SalesInvoice!.SapDocEntry!.Value,
                i.SalesInvoice.InvoiceType, i.SalesInvoice.IsNfeReturn));
    }

    private async Task<Dictionary<(SapMarketingDocument, int), List<SapLine>>> SapLinesAsync(
        List<(Guid InvoiceKey, int DocEntry, SapMarketingDocument Kind)> docs, CancellationToken ct)
    {
        var invoices = docs.Where(d => d.Kind == SapMarketingDocument.Invoice).Select(d => d.DocEntry).Distinct().ToList();
        var memos = docs.Where(d => d.Kind == SapMarketingDocument.CreditMemo).Select(d => d.DocEntry).Distinct().ToList();

        var result = new List<(SapMarketingDocument Kind, SapLine Line)>();
        if (invoices.Count > 0)
            result.AddRange((await sap.SapInvoiceLines.AsNoTracking()
                    .Where(l => invoices.Contains(l.DocEntry))
                    .Select(l => new SapLine(l.DocEntry, l.LineNum, l.ItemCode, l.Quantity, l.LineTotal))
                    .ToListAsync(ct))
                .Select(l => (SapMarketingDocument.Invoice, l)));
        if (memos.Count > 0)
            result.AddRange((await sap.SapCreditMemoLines.AsNoTracking()
                    .Where(l => memos.Contains(l.DocEntry))
                    .Select(l => new SapLine(l.DocEntry, l.LineNum, l.ItemCode, l.Quantity, l.LineTotal))
                    .ToListAsync(ct))
                .Select(l => (SapMarketingDocument.CreditMemo, l)));

        return result.GroupBy(r => (r.Kind, r.Line.DocEntry))
            .ToDictionary(g => g.Key, g => g.Select(r => r.Line).OrderBy(l => l.LineNum).ToList());
    }

    /// <summary>
    /// Linha do Siagro → total da linha do SAP, em duas casas. Mesmo número de linhas; cada linha do Siagro casa com uma do
    /// SAP de mesmo produto e quantidade, com o total a no máximo 1 centavo + 1 milionésimo da quantidade (o erro do preço em
    /// 6 casas) do Siagro; havendo mais de uma, a mais próxima. Linha sem par fica de fora.
    /// </summary>
    private static List<(Guid Key, decimal Total)> Match(List<Line> lines, List<SapLine> sapLines)
    {
        if (lines.Count == 0 || lines.Count != sapLines.Count)
            return [];

        var used = new HashSet<int>();
        var result = new List<(Guid Key, decimal Total)>();
        foreach (var line in lines)
        {
            var tolerance = SapAmountTolerance.Of(line.Quantity);
            var match = sapLines
                .Where(s => !used.Contains(s.LineNum)
                            && string.Equals(s.ItemCode?.Trim(), line.ItemCode.Trim(), StringComparison.OrdinalIgnoreCase)
                            && Math.Abs(s.Quantity - line.Quantity) <= 0.001m
                            && Math.Abs(decimal.Round(s.LineTotal, 2, MidpointRounding.ToEven) - line.Total) <= tolerance)
                .OrderBy(s => Math.Abs(s.LineTotal - line.Total))
                .ThenBy(s => s.LineNum)
                .FirstOrDefault();
            if (match is null)
                continue;
            used.Add(match.LineNum);
            result.Add((line.Key, decimal.Round(match.LineTotal, 2, MidpointRounding.ToEven)));
        }

        return result;
    }
}
