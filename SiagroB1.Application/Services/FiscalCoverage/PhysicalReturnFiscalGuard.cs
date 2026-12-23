using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>Uma linha da NF de venda que a devolução física (recusa, retorno, devolução) quer devolver, e quanto.</summary>
public sealed record PhysicalReturnLine(Guid OriginItemKey, decimal Quantity);

/// <summary>
/// GAC-1226 parte A, achado I1 da revisão final: a devolução física de uma linha da NF não passa do que a linha tem menos as
/// devoluções vivas dela, físicas E fiscais. As somas físicas (<c>InvoiceType == Return</c>) ficam como estão — elas
/// também decidem o que sobra fisicamente depois de uma recusa —; esta guarda só recusa o que a devolução fiscal já
/// tomou, com a mensagem que aponta o documento a cancelar. Sem ela a devolução física confirmava (saldo, armazém,
/// transbordo) e a nota de crédito baseada pedia ao SAP mais do que a NF ainda tem em aberto: o erro aparecia só no
/// "Transmitir", depois dos efeitos físicos gravados.
/// <para>
/// Só em SAPB1 (a devolução fiscal só existe lá): no STANDALONE não consulta nada nem trava nada.
/// </para>
/// <para>
/// Só recusa quando há devolução fiscal viva na linha: o excesso causado só por devoluções físicas continua com a
/// mensagem de sempre, de quem já o confere (recusa, retorno, <c>ValidateLineItemBalance</c>).
/// </para>
/// </summary>
public class PhysicalReturnFiscalGuard(IUnitOfWork db, IConfiguration configuration, IFiscalAdjustmentLineLock? lineLock = null)
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>
    /// Follow-up D-P4-1: a devolução física que perde a disputa pela linha da NF (vítima de impasse ou trava esgotada)
    /// recebe este texto, neutro — quem segura a linha pode ser outra devolução física, não só um ajuste fiscal.
    /// </summary>
    public const string BusyMessage = "Outra operação está em andamento nesta NF. Tente de novo em instantes.";

    private readonly IFiscalAdjustmentLineLock _lineLock = lineLock ?? new SqlServerFiscalAdjustmentLineLock(db.Context);

    /// <summary>
    /// Devolução viva de uma linha da NF: física (<see cref="SalesInvoiceType.Return"/>) ou fiscal
    /// (<see cref="SalesInvoiceType.FiscalReturn"/>), não cancelada. É o predicado do teto da devolução fiscal
    /// (<c>FiscalAdjustmentsCreateService.EnsureWithinOriginLineAsync</c>), que o usa daqui: os dois tetos não divergem.
    /// </summary>
    public static readonly Expression<Func<SalesInvoiceItem, bool>> IsLiveReturn = x =>
        (x.SalesInvoice!.InvoiceType == SalesInvoiceType.Return
         || x.SalesInvoice.InvoiceType == SalesInvoiceType.FiscalReturn)
        && x.SalesInvoice.InvoiceStatus != InvoiceStatus.Cancelled;

    public bool IsActive => ErpMode.IsSapB1(configuration);

    /// <summary>
    /// Quanto de cada linha está em devolução FISCAL viva (só a fiscal: a física quem chama já soma). Vazio fora do
    /// SAPB1. Para o teto que a tela oferece ser o mesmo que <see cref="EnsureWithinAsync"/> aceita.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, decimal>> FiscallyReturnedAsync(IReadOnlyCollection<Guid> originItemKeys)
    {
        if (!IsActive || originItemKeys.Count == 0)
            return new Dictionary<Guid, decimal>();

        var rows = await LiveReturnsAsync(originItemKeys, excludingReturnKey: null);
        return rows.Where(r => r.InvoiceType == SalesInvoiceType.FiscalReturn)
            .GroupBy(r => r.OriginItemKey)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));
    }

    /// <summary>
    /// Recusa a devolução física que passa de <c>linha − (devoluções vivas físicas + fiscais)</c> numa linha que tem
    /// devolução fiscal viva. <paramref name="excludingReturnKey"/>: a própria devolução, quando já gravada (confirmação).
    /// <paramref name="lockLines"/>: dentro de transação, toma antes da leitura a trava da linha que a emissão da
    /// devolução fiscal toma (<see cref="IFiscalAdjustmentLineLock"/>) — uma espera a outra e a segunda enxerga a primeira.
    /// </summary>
    public async Task EnsureWithinAsync(IEnumerable<PhysicalReturnLine> lines, Guid? excludingReturnKey = null,
        bool lockLines = false)
    {
        if (!IsActive)
            return;

        var requested = lines.Where(l => l.Quantity > 0m)
            .GroupBy(l => l.OriginItemKey)
            .Select(g => new PhysicalReturnLine(g.Key, g.Sum(l => l.Quantity)))
            .OrderBy(l => l.OriginItemKey)
            .ToList();
        if (requested.Count == 0)
            return;

        var keys = requested.Select(l => l.OriginItemKey).ToList();
        var nullableKeys = keys.Select(k => (Guid?)k).ToList();

        // Follow-up D-P4-1: a trava vem depois dos INSERTs da devolução (recusa, retorno), então duas devoluções físicas da
        // mesma linha podem fechar um impasse aqui (esta tem U na linha e lê as devoluções; a outra tem X na devolução
        // dela). A vítima (1205, crua ou embrulhada pelo EF como falha transitória) e a trava esgotada viram o texto neutro.
        // Só troca a exceção: quem chama desfaz como em qualquer outra (rollback da confirmação em Auto, do dono da
        // transação em Deferred; esboço do SAP ainda não criado — ele sai só antes do commit — e compensado como sempre).
        try
        {
            // Sempre na mesma ordem (por chave): duas devoluções de várias linhas não se travam em cruz.
            if (lockLines)
                foreach (var line in requested)
                    await _lineLock.LockAsync(line.OriginItemKey);

            var origins = await db.Context.SalesInvoicesItems.AsNoTracking()
                .Where(i => nullableKeys.Contains(i.Key))
                .Select(i => new
                {
                    Key = i.Key!.Value, i.Quantity, i.UnitOfMeasureCode,
                    i.SalesInvoice!.TaxDocumentNumber, i.SalesInvoice.InvoiceNumber,
                })
                .ToListAsync();
            var live = await LiveReturnsAsync(keys, excludingReturnKey);
            Ensure(requested, origins.Select(o => new Origin(o.Key, o.Quantity, o.UnitOfMeasureCode,
                o.TaxDocumentNumber, o.InvoiceNumber)).ToList(), live);
        }
        catch (FiscalAdjustmentLineBusyException)
        {
            throw new DefaultException(BusyMessage);
        }
        catch (Exception e) when (e is not DefaultException && FiscalCoverageManualGuard.IsConcurrencyConflict(e))
        {
            throw new DefaultException(BusyMessage);
        }
    }

    private sealed record Origin(Guid Key, decimal Quantity, string? UnitOfMeasureCode, string? TaxDocumentNumber,
        string? InvoiceNumber);

    private static void Ensure(List<PhysicalReturnLine> requested, List<Origin> origins, List<LiveReturn> live)
    {
        foreach (var line in requested)
        {
            var origin = origins.FirstOrDefault(o => o.Key == line.OriginItemKey);
            if (origin is null)
                continue;

            var returns = live.Where(r => r.OriginItemKey == line.OriginItemKey).ToList();
            var fiscal = returns.Where(r => r.InvoiceType == SalesInvoiceType.FiscalReturn).ToList();
            if (fiscal.Count == 0)
                continue;

            var available = origin.Quantity - returns.Sum(r => r.Quantity);
            if (line.Quantity <= available + FiscalCoverageRules.QuantityTolerance)
                continue;

            var documents = fiscal
                .GroupBy(r => r.Number)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key} de {g.Sum(r => r.Quantity).ToString("N3", PtBr)} {origin.UnitOfMeasureCode}")
                .ToList();
            var number = Number(origin.TaxDocumentNumber, origin.InvoiceNumber);
            throw new DefaultException(documents.Count == 1
                ? $"A NF {number} tem devolução fiscal {documents[0]}: cancele-a antes de devolver esta quantidade."
                : $"A NF {number} tem devoluções fiscais {string.Join(", ", documents)}: " +
                  "cancele-as antes de devolver esta quantidade.");
        }
    }

    private sealed record LiveReturn(Guid OriginItemKey, decimal Quantity, SalesInvoiceType InvoiceType, string Number);

    private async Task<List<LiveReturn>> LiveReturnsAsync(IReadOnlyCollection<Guid> originItemKeys, Guid? excludingReturnKey)
    {
        var keys = originItemKeys.Select(k => (Guid?)k).ToList();
        var rows = await db.Context.SalesInvoicesItems.AsNoTracking()
            .Where(x => x.SalesInvoiceItemOriginKey != null && keys.Contains(x.SalesInvoiceItemOriginKey))
            .Where(IsLiveReturn)
            .Where(x => excludingReturnKey == null || x.SalesInvoiceKey != excludingReturnKey)
            .Select(x => new
            {
                OriginItemKey = x.SalesInvoiceItemOriginKey!.Value, x.Quantity, x.SalesInvoice!.InvoiceType,
                x.SalesInvoice.TaxDocumentNumber, x.SalesInvoice.InvoiceNumber,
            })
            .ToListAsync();

        return rows.Select(r => new LiveReturn(r.OriginItemKey, r.Quantity, r.InvoiceType,
            Number(r.TaxDocumentNumber, r.InvoiceNumber))).ToList();
    }

    /// <summary>A NF pelo número fiscal; sem ele, o número do documento (como a emissão do ajuste fiscal).</summary>
    private static string Number(string? taxDocumentNumber, string? invoiceNumber) =>
        string.IsNullOrWhiteSpace(taxDocumentNumber) ? invoiceNumber ?? string.Empty : taxDocumentNumber;
}
