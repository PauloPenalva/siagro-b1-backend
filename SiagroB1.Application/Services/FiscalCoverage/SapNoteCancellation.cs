using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Nota cancelada no SAP com a cobertura fiscal ligada (GAC-1226 §5.3 e §8): os textos do aviso da carga e da recusa de
/// faturamento, a carga que recebe o aviso e a pergunta "a cobertura está ligada". Com a cobertura desligada ou em
/// STANDALONE nada daqui age: sem <c>SapNoteCancelledAt</c>, sem aviso, sem recusa.
/// </summary>
public static class SapNoteCancellation
{
    private const int SettingsKey = 1;
    private const int AlertMaxLength = 500;

    /// <summary>NF como o usuário a vê: o número da nota; sem ele, o do documento.</summary>
    public static string NoteNumber(SalesInvoice invoice) => NoteNumber(invoice.TaxDocumentNumber, invoice.InvoiceNumber);

    public static string NoteNumber(string? taxDocumentNumber, string? invoiceNumber) =>
        (string.IsNullOrWhiteSpace(taxDocumentNumber) ? invoiceNumber : taxDocumentNumber)?.Trim() ?? string.Empty;

    /// <summary>Aviso da carga quando o documento foi cancelado junto com a nota.</summary>
    /// <param name="linksReversed">Falso para documento anterior ao início da cobertura: ele não tem vínculos.</param>
    public static string ReopenedAlert(string noteNumber, bool linksReversed = true) =>
        Cut(linksReversed
            ? $"A NF {noteNumber} foi cancelada no SAP. Os vínculos foram estornados e a carga foi reaberta."
            : $"A NF {noteNumber} foi cancelada no SAP e a carga foi reaberta.");

    /// <summary>Aviso da carga quando o Siagro recusou cancelar o documento (a pendência gravada nele).</summary>
    /// <param name="linksReversed">Falso para documento anterior ao início da cobertura: ele não tem vínculos.</param>
    public static string PendingAlert(string noteNumber, string? invoiceNumber, string? reason, bool linksReversed = true) =>
        Cut((linksReversed
                ? $"A NF {noteNumber} foi cancelada no SAP. Os vínculos foram estornados, mas o documento {invoiceNumber} "
                : $"A NF {noteNumber} foi cancelada no SAP, mas o documento {invoiceNumber} ") +
            $"ainda não pôde ser cancelado: {Sentence(reason)}.");

    /// <summary>
    /// A nota cancelada no SAP com o documento ainda vivo e o motivo (a pendência gravada nele). Base das recusas de cada
    /// fluxo; sozinha, é a recusa do encerramento da conferência.
    /// </summary>
    public static string StillLiveRefusal(string noteNumber, string? invoiceNumber, string? reason) =>
        $"A NF {noteNumber} foi cancelada no SAP, mas o documento {invoiceNumber} ainda não pôde ser cancelado: " +
        $"{Sentence(reason)}.";

    public static string StillLiveRefusal(DeadNote note) =>
        StillLiveRefusal(NoteNumber(note.TaxDocumentNumber, note.InvoiceNumber), note.InvoiceNumber, note.Reason);

    /// <summary>Recusa de faturamento da carga enquanto o documento da nota morta estiver vivo.</summary>
    public static string BillingRefusal(string noteNumber, string? invoiceNumber, string? reason) =>
        StillLiveRefusal(noteNumber, invoiceNumber, reason) + " Resolva antes de emitir outra.";

    public static string BillingRefusal(DeadNote note) => StillLiveRefusal(note) + " Resolva antes de emitir outra.";

    /// <summary>Recusa do encerramento do contrato enquanto o documento da nota morta estiver vivo.</summary>
    public static string ContractClosingRefusal(DeadNote note) => StillLiveRefusal(note) + " Resolva antes de encerrar o contrato.";

    /// <summary>Cobertura ligada (com início) na configuração SAP. Só para quem já está no modo SAPB1 (a sincronização).</summary>
    public static async Task<bool> IsCoverageOnAsync(AppDbContext context, CancellationToken ct = default) =>
        await CoverageStartAsync(context, ct) is not null;

    /// <summary>Início da cobertura quando ela está ligada; nulo quando desligada. Só para quem já está no modo SAPB1.</summary>
    public static async Task<DateTime?> CoverageStartAsync(AppDbContext context, CancellationToken ct = default) =>
        await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey && s.FiscalCoverageEnabled)
            .Select(s => s.FiscalCoverageStartDate)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// O documento tinha vínculos para estornar: a data dele não é anterior ao início da cobertura (o mesmo corte de
    /// <c>FiscalCoverageRules.StateOf</c>). Documento antigo recebe os textos sem "Os vínculos foram estornados".
    /// </summary>
    public static bool HadLinks(SalesInvoice invoice, DateTime coverageStart) =>
        (invoice.InvoiceDate ?? DateTime.MinValue).Date >= coverageStart.Date;

    /// <summary>Cobertura ligada: SAPB1 e a chave na configuração. STANDALONE não consulta nada.</summary>
    public static async Task<bool> IsCoverageOnAsync(AppDbContext context, IConfiguration? configuration,
        CancellationToken ct = default) =>
        ErpMode.IsSapB1(configuration) && await IsCoverageOnAsync(context, ct);

    /// <summary>
    /// Grava o aviso na carga do documento (a própria; na devolução sem carga, a da origem), no contexto de quem chama:
    /// entra no mesmo SaveChanges do cancelamento ou da pendência. A carga já rastreada (o gancho de saldo do
    /// cancelamento a carregou) é a mesma instância, com a RowVersion que ele leu.
    /// </summary>
    public static async Task WriteAlertAsync(AppDbContext context, SalesInvoice invoice, string alert, DateTime now)
    {
        if (await SalesInvoiceOriginResolver.ResolveShipmentLoadKeyAsync(context, invoice) is not { } loadKey)
            return;

        var load = await context.ShipmentLoads.FirstOrDefaultAsync(l => l.Key == loadKey);
        if (load is null)
            return;

        load.FiscalAlert = alert;
        load.FiscalAlertAt = now;
    }

    /// <summary>
    /// O documento vivo mais antigo da carga com a nota morta no SAP (<c>SapNoteCancelledAt</c>): a nota da carga ou a
    /// devolução de uma nota dela. Nulo quando não há.
    /// </summary>
    public static Task<DeadNote?> FindLiveDeadNoteAsync(AppDbContext context, Guid loadKey, CancellationToken ct = default) =>
        context.SalesInvoices.AsNoTracking()
            .Where(i => i.SapNoteCancelledAt != null
                        && ShipmentLoadsRecalculateInvoicedService.LiveInvoiceStatuses.Contains(i.InvoiceStatus)
                        && (i.ShipmentLoadKey == loadKey
                            || ((i.InvoiceType == SalesInvoiceType.Return || i.InvoiceType == SalesInvoiceType.FiscalReturn) && i.ShipmentLoadKey == null
                                && context.SalesInvoices.Any(o => o.Key == i.SalesInvoiceOriginKey && o.ShipmentLoadKey == loadKey))))
            .OrderBy(i => i.SapNoteCancelledAt)
            .Select(i => new DeadNote(i.TaxDocumentNumber, i.InvoiceNumber, i.SapCancelPendingReason))
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// O documento vivo mais antigo com alocação no contrato de venda e a nota morta no SAP (<c>SapNoteCancelledAt</c>).
    /// Nulo quando não há.
    /// </summary>
    public static Task<DeadNote?> FindLiveDeadContractNoteAsync(AppDbContext context, Guid contractKey,
        CancellationToken ct = default) =>
        context.SalesInvoices.AsNoTracking()
            .Where(i => i.SapNoteCancelledAt != null
                        && ShipmentLoadsRecalculateInvoicedService.LiveInvoiceStatuses.Contains(i.InvoiceStatus)
                        && i.Items.Any(item => context.SalesContractsAllocations
                            .Any(a => a.SalesContractKey == contractKey && a.SalesInvoiceItemKey == item.Key)))
            .OrderBy(i => i.SapNoteCancelledAt)
            .Select(i => new DeadNote(i.TaxDocumentNumber, i.InvoiceNumber, i.SapCancelPendingReason))
            .FirstOrDefaultAsync(ct);

    /// <summary>Documento vivo com a nota cancelada no SAP: números e a pendência gravada nele.</summary>
    public sealed record DeadNote(string? TaxDocumentNumber, string? InvoiceNumber, string? Reason);

    /// <summary>
    /// Notas da consulta na hora (tarefa 12) de uma carga: os documentos vivos com nota no SAP — os da carga e as
    /// devoluções sem carga cuja origem é dela, como em <see cref="FindLiveDeadNoteAsync"/>.
    /// </summary>
    public static Task<List<Guid>> LiveLoadNoteKeysAsync(AppDbContext context, Guid loadKey, CancellationToken ct = default) =>
        context.SalesInvoices.AsNoTracking()
            .Where(i => i.SapDocEntry != null
                        && ShipmentLoadsRecalculateInvoicedService.LiveInvoiceStatuses.Contains(i.InvoiceStatus)
                        && (i.ShipmentLoadKey == loadKey
                            || ((i.InvoiceType == SalesInvoiceType.Return || i.InvoiceType == SalesInvoiceType.FiscalReturn) && i.ShipmentLoadKey == null
                                && context.SalesInvoices.Any(o => o.Key == i.SalesInvoiceOriginKey && o.ShipmentLoadKey == loadKey))))
            .Select(i => i.Key)
            .ToListAsync(ct);

    /// <summary>Notas da consulta na hora de um contrato de venda: os documentos vivos com nota no SAP e alocação nele.</summary>
    public static Task<List<Guid>> LiveContractNoteKeysAsync(AppDbContext context, Guid contractKey,
        CancellationToken ct = default) =>
        context.SalesInvoices.AsNoTracking()
            .Where(i => i.SapDocEntry != null
                        && ShipmentLoadsRecalculateInvoicedService.LiveInvoiceStatuses.Contains(i.InvoiceStatus)
                        && i.Items.Any(item => context.SalesContractsAllocations
                            .Any(a => a.SalesContractKey == contractKey && a.SalesInvoiceItemKey == item.Key)))
            .Select(i => i.Key)
            .ToListAsync(ct);

    /// <summary>Motivo sem o ponto final: a frase de fora já põe o dela.</summary>
    private static string Sentence(string? reason) => (reason ?? string.Empty).Trim().TrimEnd('.');

    /// <summary>A coluna tem 500 caracteres: corta sem partir um par substituto e marca o corte.</summary>
    internal static string Cut(string text)
    {
        if (text.Length <= AlertMaxLength)
            return text;

        var end = AlertMaxLength - 1;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return text[..end] + "…";
    }
}
