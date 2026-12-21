using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Consulta na hora do SAPB1 (GAC-1226 §8): <see cref="SapInvoiceSyncService.RefreshManyAsync"/> lê as notas no SAP e no
/// add-on fiscal e aplica o cancelamento achado (em escopos próprios, gravado). Antes e depois a situação dos documentos é
/// lida sem rastreio; a nota que morreu nesta consulta (documento cancelado, ou marcado com a nota morta no SAP) é a
/// "achada cancelada", com o aviso da tarefa 11 (<see cref="SapNoteCancellation"/>).
/// </summary>
/// <remarks>
/// A sincronização é resolvida só na hora da consulta, pelo <paramref name="services"/> do escopo: ela depende do
/// <see cref="SapSalesInvoiceCancelService"/>, que depende desta consulta — no construtor seria um ciclo.
/// </remarks>
public sealed class SapFiscalDocumentLiveCheck(
    AppDbContext context,
    IServiceProvider services,
    ILogger<SapFiscalDocumentLiveCheck>? logger = null) : IFiscalDocumentLiveCheck
{
    /// <summary>
    /// Prazo total da consulta. O "Atualizar situação" de uma nota (RefreshOneAsync) espera hoje, só na chamada ao
    /// TaxPlus, o timeout do cliente (30 s), fora a leitura do SAP: a consulta inteira não passa disso. Estourou: "sem
    /// resposta", e a trava da sincronização é solta.
    /// </summary>
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(30);

    public TimeSpan Deadline { get; init; } = DefaultDeadline;

    public async Task<LiveCheckResult> CheckAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly,
        CancellationToken ct = default, bool skipOpenCancellations = false)
    {
        var (result, _) = await RunAsync(invoiceKeys, recentOnly, skipOpenCancellations, ct);
        return result;
    }

    public async Task EnsureAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly,
        Func<SapNoteCancellation.DeadNote, string>? heldRefusal = null, CancellationToken ct = default,
        bool skipOpenCancellations = false)
    {
        var (result, alerts) = await RunAsync(invoiceKeys, recentOnly, skipOpenCancellations, ct);

        // A nota achada cancelada vence a falta de resposta: o cancelamento já foi aplicado e o usuário precisa saber.
        if (alerts.Count > 0)
            throw new DefaultException(string.Join(" ", alerts));
        // A nota segurada pela outra viva do esboço também é resposta: a pendência gravada diz o que conferir no SAP.
        if (heldRefusal is not null && result.Held is [var held, ..])
            throw new DefaultException(heldRefusal(held));
        if (!result.Available)
            throw new FiscalDocumentsUncheckedException();
    }

    private async Task<(LiveCheckResult Result, List<string> Alerts)> RunAsync(IReadOnlyCollection<Guid> invoiceKeys,
        bool recentOnly, bool skipOpenCancellations, CancellationToken ct)
    {
        var keys = invoiceKeys.Distinct().ToList();
        var before = keys.Count == 0 ? [] : await ReadAsync(keys, ct);

        // Só as notas vivas no SAP são perguntadas; sem nenhuma, nada é chamado. Escopo de propósito igual ao da
        // sincronização (IsLive): o Devolvido que LiveLoadNoteKeysAsync/LiveContractNoteKeysAsync trazem fica de fora,
        // como fica da rodada — a consulta na hora não decide nada que a rodada não decidiria.
        var asked = before.Where(d => d.SapDocEntry is not null && IsLive(d.InvoiceStatus)).ToList();
        if (asked.Count == 0)
            return (new LiveCheckResult(true, []), []);

        var available = true;
        IReadOnlyList<Guid> heldKeys = [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        try
        {
            var refresh = await services.GetRequiredService<SapInvoiceSyncService>()
                .RefreshManyAsync(asked.Select(d => d.Key).ToList(), recentOnly, deadline.Token, skipOpenCancellations);
            available = refresh.Answered;
            heldKeys = refresh.HeldWithLiveSibling;
        }
        catch (Exception e) when (e is DefaultException or DbException or TimeoutException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Trava ocupada, SAP ou add-on fora do ar, prazo total estourado: "sem resposta".
            logger?.LogWarning(e, "Consulta na hora de {Count} nota(s) no SAP e no add-on fiscal sem resposta.", asked.Count);
            available = false;
        }

        var after = (await ReadAsync(asked.Select(d => d.Key).ToList(), ct)).ToDictionary(d => d.Key);
        DateTime? coverageStart = null;
        var coverageRead = false;

        var cancelled = new List<string>();
        var alerts = new List<string>();
        var held = new List<SapNoteCancellation.DeadNote>();
        foreach (var old in asked)
        {
            var now = after.GetValueOrDefault(old.Key);
            var gone = now is null || !IsLive(now.InvoiceStatus);
            // Só o que ESTA consulta achou: a nota morta já marcada antes (documento ainda vivo, pendência conhecida) tem a
            // recusa própria de cada fluxo (a do faturamento, por exemplo) e não é notícia.
            var marked = now is { SapNoteCancelledAt: not null } && old.SapNoteCancelledAt is null;
            if (!gone && !marked)
            {
                if (now is not null && heldKeys.Contains(old.Key))
                    held.Add(new SapNoteCancellation.DeadNote(now.TaxDocumentNumber, now.InvoiceNumber,
                        now.SapCancelPendingReason));
                continue;
            }
            if (!coverageRead)
            {
                coverageStart = await SapNoteCancellation.CoverageStartAsync(context, ct);
                coverageRead = true;
            }

            var current = now ?? old;
            var number = SapNoteCancellation.NoteNumber(current.TaxDocumentNumber, current.InvoiceNumber);
            var hadLinks = coverageStart is not { } start || (current.InvoiceDate ?? DateTime.MinValue).Date >= start.Date;
            cancelled.Add(number);
            alerts.Add(gone
                ? SapNoteCancellation.ReopenedAlert(number, hadLinks)
                : SapNoteCancellation.PendingAlert(number, current.InvoiceNumber, current.SapCancelPendingReason, hadLinks));
        }

        return (new LiveCheckResult(available, cancelled, held), alerts);
    }

    /// <summary>
    /// Pendente e Confirmado: os documentos que a sincronização acompanha (<c>LoadLinkedInvoicesAsync</c>). O escopo segue o
    /// da sincronização, não o de <c>LiveInvoiceStatuses</c> (que inclui o Devolvido): mudar um exige mudar o outro.
    /// </summary>
    private static bool IsLive(InvoiceStatus? status) => status is InvoiceStatus.Pending or InvoiceStatus.Confirmed;

    private sealed record DocumentState(Guid Key, int? SapDocEntry, InvoiceStatus? InvoiceStatus, DateTime? SapNoteCancelledAt,
        string? TaxDocumentNumber, string? InvoiceNumber, string? SapCancelPendingReason, DateTime? InvoiceDate);

    private Task<List<DocumentState>> ReadAsync(List<Guid> keys, CancellationToken ct) =>
        context.SalesInvoices.AsNoTracking()
            .Where(i => keys.Contains(i.Key))
            .Select(i => new DocumentState(i.Key, i.SapDocEntry, i.InvoiceStatus, i.SapNoteCancelledAt,
                i.TaxDocumentNumber, i.InvoiceNumber, i.SapCancelPendingReason, i.InvoiceDate))
            .ToListAsync(ct);
}
