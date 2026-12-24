using System.Linq.Expressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// O que o estorno, o vínculo à mão (GAC-1226 §5.4), as entregas oferecidas e a realocação têm em comum: a cobertura
/// ligada, a trava dos documentos e as regras de quem pode cobrir e ser coberto.
/// </summary>
internal static class FiscalCoverageManualGuard
{
    private const int SettingsKey = 1;
    private const string Date = "dd/MM/yyyy";

    public const string DisabledMessage = "A cobertura fiscal não está ligada.";
    public const string BusyMessage = "Outra operação está em andamento neste documento. Tente novamente em instantes.";
    public const string ConcurrencyConflictMessage =
        "Outro usuário alterou os mesmos dados ao mesmo tempo. Confira e tente de novo.";

    /// <summary>
    /// Conflito com outra transação, em qualquer ponto da cadeia (<c>SalesInvoicesCreateService</c> relança embrulhado em
    /// ApplicationException; a gravação embrulha em DbUpdateException; a leitura chega crua): concorrência otimista
    /// (<c>[Timestamp]</c> de outra linha, ex.: o título firme compensado pela devolução fiscal) ou vítima de impasse
    /// (SQL Server 1205 — ex.: a trava da linha da NF citada contra a confirmação de uma devolução física da mesma NF).
    /// Outro erro do SQL Server não é conflito e sobe como veio.
    /// </summary>
    public static bool IsConcurrencyConflict(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is DbUpdateConcurrencyException || IsDeadlockVictim(e))
                return true;

        return false;
    }

    private const int DeadlockVictimError = 1205;

    private static bool IsDeadlockVictim(Exception e) => e is SqlException { Number: DeadlockVictimError };

    public sealed record Settings(DateTime StartDate, bool RequireSameItem);

    /// <summary>Situações em que o documento da entrega está vivo (o mesmo que <see cref="FiscalCoverageRules.StateOf"/> não mata).</summary>
    private static readonly InvoiceStatus?[] DeliveryStatuses = [InvoiceStatus.Confirmed, InvoiceStatus.Returned];

    /// <summary>
    /// Documento que pode ser entrega coberta à mão: Normal, vivo e a partir do início. Expressão única para a lista de
    /// entregas oferecidas (consulta) e para a criação (compilada).
    /// </summary>
    public static Expression<Func<SalesInvoice, bool>> DeliveryDocument(DateTime startDate) =>
        i => i.InvoiceType == SalesInvoiceType.Normal
             && DeliveryStatuses.Contains(i.InvoiceStatus)
             && i.InvoiceDate >= startDate;

    /// <summary>Por que o documento não pode ser entrega; nulo quando pode.</summary>
    public static string? DeliveryRefusal(SalesInvoice delivery, Settings settings)
    {
        if (DeliveryDocument(settings.StartDate).Compile()(delivery))
            return null;
        if (delivery.InvoiceType != SalesInvoiceType.Normal)
            return $"O documento {delivery.InvoiceNumber} não é de entrega: escolha uma linha de documento de saída normal.";
        if (!DeliveryStatuses.Contains(delivery.InvoiceStatus))
            return $"O documento {delivery.InvoiceNumber} da entrega não está confirmado.";
        return $"O documento {delivery.InvoiceNumber} da entrega é anterior ao início da cobertura fiscal ({settings.StartDate.ToString(Date)}).";
    }

    /// <summary>
    /// Todas as recusas da entrega que um vínculo à mão tem (documento Normal vivo e a partir do início, linha que não é nota
    /// avulsa de ajuste, mesmo cliente, mesmo produto quando a configuração pede, volume no contrato), na ordem do vínculo
    /// de NF. Compartilhada com o rateio de ajuste fiscal. <paramref name="covering"/> abre as mensagens de cliente e produto
    /// ("A NF", "O documento"). Lê tudo do banco (<c>AsNoTracking</c>).
    /// </summary>
    public static async Task EnsureDeliveryAsync(AppDbContext context, SalesInvoice delivery, Guid deliveryItemKey,
        string deliveryItemCode, string coveringCardCode, string coveringItemCode, Guid contractKey, Settings settings,
        string covering = "A NF")
    {
        if (DeliveryRefusal(delivery, settings) is { } refusal)
            throw new DefaultException(refusal);

        var allocations = await context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.SalesInvoiceItemKey == deliveryItemKey)
            .Select(a => new { a.SalesContractKey, a.Volume, a.Origin })
            .ToListAsync();
        if (allocations.Any(a => a.Origin == SalesContractAllocationOrigin.FiscalAdjustment))
            throw new DefaultException($"A linha do documento {delivery.InvoiceNumber} é de nota avulsa de ajuste e não é entrega.");

        if (!string.Equals(coveringCardCode, delivery.CardCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException($"{covering} é do cliente {coveringCardCode} e a entrega é do {delivery.CardCode}.");
        if (settings.RequireSameItem && !string.Equals(coveringItemCode, deliveryItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException($"{covering} é do produto {coveringItemCode} e a entrega é do {deliveryItemCode}.");

        var contractCode = await context.SalesContracts.AsNoTracking()
                               .Where(c => c.Key == contractKey)
                               .Select(c => new { c.Code })
                               .FirstOrDefaultAsync()
                           ?? throw new NotFoundException("Contrato não encontrado.");
        if (allocations.Where(a => a.SalesContractKey == contractKey).Sum(a => a.Volume) <= 0m)
            throw new DefaultException($"A entrega do documento {delivery.InvoiceNumber} não tem volume no contrato {contractCode.Code}.");
    }

    /// <summary>
    /// Situação da NF que cobre e, quando ela não pode cobrir, o motivo (nomeando a nota). Devolução não se vincula à mão
    /// neste projeto: o vínculo dela segue a entrega de origem.
    /// </summary>
    public static (CoverageDocumentState State, string? Refusal) CoveringNote(SalesInvoice note, Settings settings)
    {
        if (note.InvoiceType == SalesInvoiceType.Return)
            return (CoverageDocumentState.None, "Linha de devolução não se vincula à mão: o vínculo dela segue a entrega de origem.");
        if (note.InvoiceType != SalesInvoiceType.Normal)
            return (CoverageDocumentState.None, "Só linha de NF de venda normal cobre entregas.");

        var (state, reason) = FiscalCoverageRules.StateOf(note, settings.StartDate);
        return state switch
        {
            CoverageDocumentState.Pending or CoverageDocumentState.Active => (state, null),
            CoverageDocumentState.Dead => (state,
                $"A NF {NameOf(note)} está cancelada ou com a confirmação estornada e não pode cobrir entregas."),
            _ when reason is null => (state,
                $"A NF {NameOf(note)} é anterior ao início da cobertura fiscal ({settings.StartDate.ToString(Date)})."),
            _ => (state, $"O documento {note.InvoiceNumber} não tem NF e não pode cobrir entregas."),
        };
    }

    /// <summary>A nota pelo número fiscal; sem ele, o número do documento.</summary>
    private static string? NameOf(SalesInvoice invoice) =>
        string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) ? invoice.InvoiceNumber : invoice.TaxDocumentNumber;

    /// <summary>Só SAPB1 com a cobertura ligada e data de início; senão nulo, sem consulta em STANDALONE.</summary>
    public static async Task<Settings?> TrySettingsAsync(AppDbContext context, IConfiguration configuration)
    {
        if (!ErpMode.IsSapB1(configuration))
            return null;

        var settings = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => new { s.FiscalCoverageEnabled, s.FiscalCoverageStartDate, s.CoverageRequireSameItem })
            .FirstOrDefaultAsync();

        return settings is { FiscalCoverageEnabled: true, FiscalCoverageStartDate: { } start }
            ? new Settings(start.Date, settings.CoverageRequireSameItem)
            : null;
    }

    /// <summary>Só SAPB1 com a cobertura ligada e data de início; senão recusa.</summary>
    public static async Task<Settings> SettingsAsync(AppDbContext context, IConfiguration configuration) =>
        await TrySettingsAsync(context, configuration) ?? throw new DefaultException(DisabledMessage);

    /// <summary>
    /// A trava de emissão de cada documento (a mesma do cancelamento, da transmissão e da sincronização com o SAP), sempre
    /// na ordem das chaves. A trava é de sessão, numa conexão própria, e não espera: ocupada, recusa — sem fila, não há
    /// impasse, e a ordem fixa evita que duas requisições cruzadas se recusem uma à outra sem necessidade. Não é
    /// reentrante: quem chama não pode já tê-la.
    /// </summary>
    public static async Task<IAsyncDisposable> LockAsync(NfeNumberReservationService reservation, params Guid[] documentKeys)
    {
        var held = new List<IAsyncDisposable>();
        try
        {
            foreach (var key in documentKeys.Distinct().Order())
                held.Add(await reservation.AcquireEmissionLockAsync(key));
        }
        catch (DefaultException)
        {
            await ReleaseAsync(held);
            throw new DefaultException(BusyMessage);
        }
        catch
        {
            await ReleaseAsync(held);
            throw;
        }

        return new Locks(held);
    }

    /// <summary>
    /// O vínculo como está no banco agora, para gravar: o já rastreado pela requisição é recarregado, não confiado. Chamar
    /// depois da trava do documento.
    /// </summary>
    public static async Task<FiscalCoverageLink?> FreshLinkAsync(AppDbContext context, Guid linkKey)
    {
        var tracked = context.ChangeTracker.Entries<FiscalCoverageLink>().FirstOrDefault(e => e.Entity.Key == linkKey);
        if (tracked is null)
            return await context.FiscalCoverageLinks.FirstOrDefaultAsync(l => l.Key == linkKey);

        await tracked.ReloadAsync();
        return tracked.State == EntityState.Detached ? null : tracked.Entity;
    }

    private static async Task ReleaseAsync(List<IAsyncDisposable> held)
    {
        for (var i = held.Count - 1; i >= 0; i--)
            await held[i].DisposeAsync();
    }

    private sealed class Locks(List<IAsyncDisposable> held) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(ReleaseAsync(held));
    }
}
