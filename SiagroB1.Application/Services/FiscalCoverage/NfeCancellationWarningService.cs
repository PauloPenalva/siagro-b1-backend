using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Aviso antes de confirmar o cancelamento da NF (GAC-1226 §8, RG10): há quanto tempo foi autorizada, se passou do prazo
/// regular (o da filial; sem ele, o da configuração SAP), se a mercadoria já saiu ou foi descarregada, o texto configurado
/// e os documentos dependentes. Avisa, não bloqueia: quem recusa por prazo é a SEFAZ, e quem recusa os dependentes é o
/// cancelamento. Só com a cobertura ligada em SAPB1; fora disso, aviso vazio (a tela não mostra nada).
/// </summary>
/// <remarks>
/// O "agora" é o relógio local do servidor, a mesma base de <c>SalesInvoice.NfeAuthorizedAt</c> (gravada pela
/// sincronização com <c>GetLocalNow()</c>, pela data do add-on ou pelo recibo da SEFAZ, sempre em hora local).
/// </remarks>
public class NfeCancellationWarningService(AppDbContext context, IConfiguration configuration, TimeProvider clock)
{
    private const int SettingsKey = 1;

    public async Task<NfeCancellationWarningDto> GetAsync(Guid invoiceKey)
    {
        var invoice = await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == invoiceKey)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");

        if (!await SapNoteCancellation.IsCoverageOnAsync(context, configuration))
            return new NfeCancellationWarningDto();

        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.NfeCancellationDeadlineHours, s.NfeCancellationWarningText })
            .FirstAsync();
        var branchDeadline = await context.Branchs.AsNoTracking()
            .Where(b => b.Code == invoice.BranchCode)
            .Select(b => b.NfeCancellationDeadlineHours)
            .FirstOrDefaultAsync();
        var deadline = branchDeadline ?? settings.NfeCancellationDeadlineHours;

        var authorizedAt = invoice.NfeStatus == NfeStatus.Authorized ? invoice.NfeAuthorizedAt : null;
        var elapsed = authorizedAt is { } at ? clock.GetLocalNow().DateTime - at : (TimeSpan?)null;
        var (shipped, discharged) = await GoodsAsync(invoice);

        // Com dependente vivo o cancelamento é recusado (SalesInvoiceDependents): nenhum rateio será estornado, e o aviso
        // não pode anunciar o estorno ao lado da recusa (E2E F4). A lista volta quando os dependentes forem cancelados.
        var dependents = await SalesInvoiceDependents.ListAsync(context, invoice.Key);

        return new NfeCancellationWarningDto
        {
            AuthorizedAt = authorizedAt,
            HoursSinceAuthorization = elapsed is { } e ? Math.Max(0, (int)Math.Floor(e.TotalHours)) : null,
            DeadlineHours = deadline,
            PastDeadline = elapsed > TimeSpan.FromHours(deadline),
            LoadShipped = shipped,
            LoadDischarged = discharged,
            Text = string.IsNullOrWhiteSpace(settings.NfeCancellationWarningText)
                ? SapIntegrationSettings.DefaultCancellationWarningText
                : settings.NfeCancellationWarningText,
            Dependents = dependents,
            ReversedAdjustmentLinks = dependents.Count > 0 ? [] : await AdjustmentLinksAsync(invoice.Key),
        };
    }

    /// <summary>
    /// Vínculos vigentes de complemento e devolução fiscal sobre as entregas desta NF: o cancelamento da entrega os
    /// estorna e o saldo volta a ratear (sincronização dos vínculos, Tarefa 8). Depois deles, os ajustes contábeis vigentes
    /// das mesmas entregas, que o cancelamento também estorna (parte B).
    /// </summary>
    private async Task<List<NfeCancellationAdjustmentLinkDto>> AdjustmentLinksAsync(Guid invoiceKey)
    {
        var rows = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Status != FiscalCoverageStatus.Reversed
                        && (l.Kind == FiscalCoverageKind.Complement || l.Kind == FiscalCoverageKind.FiscalReturn)
                        && l.DeliveryItem!.SalesInvoiceKey == invoiceKey)
            .Select(l => new
            {
                l.Kind, l.Quantity, l.Amount,
                Number = l.SalesInvoiceItem!.SalesInvoice!.InvoiceNumber,
            })
            .ToListAsync();

        var result = rows
            .OrderBy(r => r.Kind).ThenBy(r => r.Number, StringComparer.Ordinal)
            .Select(r => new NfeCancellationAdjustmentLinkDto
            {
                Document = $"{(r.Kind == FiscalCoverageKind.Complement ? "complemento" : "devolução fiscal")} {r.Number}",
                Quantity = r.Quantity,
                Amount = r.Amount,
            })
            .ToList();

        // Ajuste contábil (parte B): sem linha de NF; o cancelamento da entrega o estorna com "Entrega cancelada".
        var accounting = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Kind == FiscalCoverageKind.AccountingAdjustment
                        && l.Status == FiscalCoverageStatus.Active
                        && l.DeliveryItem!.SalesInvoiceKey == invoiceKey)
            .Select(l => new { l.AccountingReference, l.Quantity, l.Amount, l.CreatedAt })
            .ToListAsync();

        result.AddRange(accounting
            .OrderBy(r => r.AccountingReference, StringComparer.Ordinal).ThenBy(r => r.CreatedAt)
            .Select(r => new NfeCancellationAdjustmentLinkDto
            {
                Document = $"ajuste contábil {r.AccountingReference}",
                Quantity = r.Quantity,
                Amount = r.Amount,
            }));
        return result;
    }

    /// <summary>
    /// A mercadoria saiu: a carga tem romaneio (qualquer situação depois de Planejada / Faturada antecipada, menos
    /// Cancelada); o documento sem carga, romaneio vinculado. Descarregada: a carga Descarregada ou Concluída.
    /// </summary>
    private async Task<(bool Shipped, bool Discharged)> GoodsAsync(SalesInvoice invoice)
    {
        if (await SalesInvoiceOriginResolver.ResolveShipmentLoadKeyAsync(context, invoice) is { } loadKey)
        {
            var status = await context.ShipmentLoads.AsNoTracking()
                .Where(l => l.Key == loadKey)
                .Select(l => (ShipmentLoadStatus?)l.Status)
                .FirstOrDefaultAsync();
            return status switch
            {
                null or ShipmentLoadStatus.Planned or ShipmentLoadStatus.AdvanceInvoiced or ShipmentLoadStatus.Cancelled
                    => (false, false),
                ShipmentLoadStatus.Discharged or ShipmentLoadStatus.Completed => (true, true),
                _ => (true, false),
            };
        }

        var shipped = await context.StorageTransactions.AsNoTracking().AnyAsync(t => t.SalesInvoiceKey == invoice.Key);
        return (shipped, false);
    }
}
