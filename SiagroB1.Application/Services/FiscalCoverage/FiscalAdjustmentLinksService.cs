using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Enums;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Rateio do complemento e da devolução fiscal sobre entregas (GAC-1226 §5.2): vínculos manuais em
/// <c>FISCAL_COVERAGE_LINKS</c> com kg e R$ independentes, teto na linha do documento e sinal do tipo (complemento +,
/// devolução fiscal −). Nada além do vínculo muda: sem alocação de contrato, sem título, sem saldo físico.
/// <list type="bullet">
/// <item>Documento: Complemento ou Devolução fiscal, vivo (<see cref="FiscalCoverageRules.StateOf"/>) e de uma linha.
/// Pendente até a NF-e ser autorizada (a sincronização ativa); Ativo quando já está autorizado.</item>
/// <item>Entregas: as mesmas recusas do vínculo manual de NF (<see cref="FiscalCoverageManualGuard.EnsureDeliveryAsync"/>).
/// Passar da falta ou da sobra da entrega é aceito: a proporção kg × R$ não é exigida.</item>
/// <item>Teto: vínculos não estornados + novos ≤ linha do documento, em kg e em R$ separados; linha só de valor não tem kg.</item>
/// </list>
/// Concorrência: a trava de emissão do documento e das entregas (ordem das chaves) é tomada antes de qualquer leitura de
/// situação ou saldo, e o teto é conferido com o que está no banco depois dela (<c>AsNoTracking</c>): duas requisições
/// simultâneas no mesmo documento se serializam pela trava (a segunda é recusada como ocupada) ou, depois da primeira,
/// enxergam o saldo já consumido. Em <see cref="CommitMode.Auto"/> a gravação é um único <c>SaveChanges</c> com a trava
/// ainda tomada. Em <see cref="CommitMode.Deferred"/> os vínculos só entram no contexto: quem chama grava e é dono da
/// transação, e a trava (de sessão, em conexão própria) é solta ao fim desta chamada, antes da gravação dele — por isso o
/// modo serve ao documento criado na mesma transação, que ninguém mais enxerga, e o documento e a linha já precisam estar
/// gravados (na transação do contexto) para serem lidos.
/// </summary>
public class FiscalAdjustmentLinksService(AppDbContext context, IConfiguration configuration, NfeNumberReservationService reservation)
{
    private const string Date = "dd/MM/yyyy";

    private sealed record DeliveryLine(Guid Key, Guid InvoiceKey, string ItemCode);

    public async Task<List<Guid>> AddAsync(Guid salesInvoiceKey, IReadOnlyList<FiscalAdjustmentAllocation> allocations,
        string userName, CommitMode commitMode = CommitMode.Auto)
    {
        var settings = await FiscalCoverageManualGuard.SettingsAsync(context, configuration);
        // Devolução do cliente (parte B): só escolhe a normalização e as entregas a travar; a decisão vale depois da trava.
        var preCustomerReturn = await IsCustomerReturnNowAsync(salesInvoiceKey);
        var requested = preCustomerReturn ? NormalizeSigned(allocations) : Normalize(allocations);

        var preDocument = await InvoiceAsync(salesInvoiceKey);
        EnsureAdjustmentType(preDocument);
        var preDeliveries = new List<DeliveryLine>();
        foreach (var itemKey in requested.Select(r => r.DeliveryItemKey).Distinct())
            preDeliveries.Add(await DeliveryLineAsync(itemKey));

        await using var documentLocks = await FiscalCoverageManualGuard.LockAsync(reservation,
            [salesInvoiceKey, .. preDeliveries.Select(d => d.InvoiceKey)]);

        // Daqui em diante, só o banco depois da trava.
        var document = await InvoiceAsync(salesInvoiceKey);
        EnsureAdjustmentType(document);
        var customerReturn = FiscalCoverageRules.IsCustomerReturn(document);
        if (customerReturn != preCustomerReturn)
            throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
        var state = StateOrRefuse(document, settings);
        var line = await SingleLineAsync(document);

        if (line.ValueOnly && requested.Any(r => r.Quantity > 0m))
            throw new DefaultException("Documento só de valor não rateia kg.");

        decimal? factor = null;
        if (!line.ValueOnly)
        {
            var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == line.ItemCode);
            factor = PurchaseFiscalReconciliationRules.KgFactor(line.UnitOfMeasureCode, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(line.ItemCode, line.UnitOfMeasureCode));
        }

        var loadKeys = new Dictionary<Guid, Guid?>();
        foreach (var itemKey in requested.Select(r => r.DeliveryItemKey).Distinct())
        {
            var delivery = await DeliveryLineAsync(itemKey);
            var deliveryInvoice = await InvoiceAsync(delivery.InvoiceKey, "Entrega não encontrada.");
            loadKeys[itemKey] = deliveryInvoice.ShipmentLoadKey;
            foreach (var contractKey in requested.Where(r => r.DeliveryItemKey == itemKey).Select(r => r.SalesContractKey))
                await FiscalCoverageManualGuard.EnsureDeliveryAsync(context, deliveryInvoice, delivery.Key, delivery.ItemCode,
                    document.CardCode, line.ItemCode, contractKey, settings, covering: "O documento");
        }

        // Teto do documento, lido do banco depois da trava.
        var (ceilingKg, ceilingAmount) = FiscalCoverageRules.AdjustmentCeiling(line, factor);
        var linked = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.SalesInvoiceItemKey == line.Key && l.Status != FiscalCoverageStatus.Reversed)
            .Select(l => new { l.Quantity, l.Amount })
            .ToListAsync();
        if (customerReturn)
            // Soma COM SINAL dos vínculos da linha (os da própria linha: ajuste contábil, sem item, não entra).
            FiscalCoverageRules.EnsureWithinSignedAdjustment(ceilingKg, ceilingAmount,
                linked.Sum(l => l.Quantity), linked.Sum(l => l.Amount),
                requested.Sum(r => r.Quantity), requested.Sum(r => r.Amount));
        else
            FiscalCoverageRules.EnsureWithinAdjustment(ceilingKg, ceilingAmount,
                linked.Sum(l => l.Quantity), linked.Sum(l => l.Amount),
                requested.Sum(r => r.Quantity), requested.Sum(r => r.Amount));

        var fiscalReturn = document.InvoiceType == SalesInvoiceType.FiscalReturn;
        // Devolução do cliente: kg e R$ já chegam com o efeito no Fiscal e são gravados como vieram.
        var sign = customerReturn ? 1m : fiscalReturn ? -1m : 1m;
        var now = DateTime.Now;
        var created = new List<Guid>();
        foreach (var r in requested)
        {
            var link = new FiscalCoverageLink
            {
                Key = Guid.NewGuid(),
                SalesInvoiceItemKey = line.Key,
                SalesContractKey = r.SalesContractKey,
                DeliveryItemKey = r.DeliveryItemKey,
                ShipmentLoadKey = loadKeys[r.DeliveryItemKey],
                Quantity = sign * r.Quantity,
                Amount = sign * r.Amount,
                Kind = fiscalReturn ? FiscalCoverageKind.FiscalReturn : FiscalCoverageKind.Complement,
                Origin = FiscalCoverageOrigin.Manual,
                Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
                CreatedAt = now,
                CreatedBy = userName,
            };
            context.FiscalCoverageLinks.Add(link);
            created.Add(link.Key);
        }

        if (commitMode == CommitMode.Auto)
        {
            // Um SaveChanges só (atômico): no conflito nada fica gravado. Recusa de negócio, não 500 sem mensagem.
            // Defensivo: aqui só se INSEREM vínculos (conflito otimista não é esperado); o impasse (1205) é possível.
            // Em Deferred quem grava é o dono da transação, e ele traduz (FiscalAdjustmentsCreateService).
            try
            {
                await context.SaveChangesAsync();
            }
            catch (Exception e) when (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
            {
                context.ChangeTracker.Clear();
                throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
            }
        }
        return created;
    }

    /// <summary>Arredonda, recusa valor negativo ou zerado e soma o que repete entrega e contrato (na ordem em que apareceu).</summary>
    private static List<FiscalAdjustmentAllocation> Normalize(IReadOnlyList<FiscalAdjustmentAllocation> allocations)
    {
        if (allocations.Count == 0)
            throw new DefaultException("Informe ao menos uma entrega para ratear.");

        var rounded = allocations.Select(a => a with
        {
            Quantity = decimal.Round(a.Quantity, 3, MidpointRounding.ToEven),
            Amount = decimal.Round(a.Amount, 2, MidpointRounding.ToEven),
        }).ToList();
        if (rounded.Any(a => a.Quantity < 0m || a.Amount < 0m))
            throw new DefaultException("Informe kg e valor positivos.");

        return rounded
            .GroupBy(a => (a.DeliveryItemKey, a.SalesContractKey))
            .Select(g => new FiscalAdjustmentAllocation(g.Key.DeliveryItemKey, g.Key.SalesContractKey,
                g.Sum(a => a.Quantity), g.Sum(a => a.Amount)))
            .Select(a => a.Quantity <= 0m && a.Amount <= 0m
                ? throw new DefaultException("Informe kg ou valor maior que zero em cada entrega.")
                : a)
            .ToList();
    }

    /// <summary>
    /// Como <see cref="Normalize"/>, para a devolução do cliente: negativo e positivo são aceitos (efeito no Fiscal); recusa só a
    /// entrega com kg e valor zerados depois de somar o que repete entrega e contrato.
    /// </summary>
    private static List<FiscalAdjustmentAllocation> NormalizeSigned(IReadOnlyList<FiscalAdjustmentAllocation> allocations)
    {
        if (allocations.Count == 0)
            throw new DefaultException("Informe ao menos uma entrega para ratear.");

        return allocations
            .Select(a => a with
            {
                Quantity = decimal.Round(a.Quantity, 3, MidpointRounding.ToEven),
                Amount = decimal.Round(a.Amount, 2, MidpointRounding.ToEven),
            })
            .GroupBy(a => (a.DeliveryItemKey, a.SalesContractKey))
            .Select(g => new FiscalAdjustmentAllocation(g.Key.DeliveryItemKey, g.Key.SalesContractKey,
                g.Sum(a => a.Quantity), g.Sum(a => a.Amount)))
            .Select(a => a.Quantity == 0m && a.Amount == 0m
                ? throw new DefaultException("Informe kg ou valor diferente de zero em cada entrega.")
                : a)
            .ToList();
    }

    /// <summary>Leitura antes da trava, só para escolher a normalização; documento inexistente é falso (a recusa vem depois).</summary>
    private async Task<bool> IsCustomerReturnNowAsync(Guid key)
    {
        var invoice = await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key);
        return invoice != null && FiscalCoverageRules.IsCustomerReturn(invoice);
    }

    private static void EnsureAdjustmentType(SalesInvoice document)
    {
        if (!document.InvoiceType.IsFiscalOnly())
            throw new DefaultException($"O documento {document.InvoiceNumber} não é complemento nem devolução fiscal.");
    }

    /// <summary>Situação do documento para rateio: vivo (pendente ou autorizado); senão recusa nomeando o documento.</summary>
    private static CoverageDocumentState StateOrRefuse(SalesInvoice document, FiscalCoverageManualGuard.Settings settings)
    {
        var (state, reason) = FiscalCoverageRules.StateOf(document, settings.StartDate);
        return state switch
        {
            CoverageDocumentState.Pending or CoverageDocumentState.Active => state,
            CoverageDocumentState.Dead when reason == FiscalCoverageRules.ConfirmationReversedReason =>
                throw new DefaultException($"O documento {document.InvoiceNumber} não está confirmado."),
            CoverageDocumentState.Dead => throw new DefaultException($"O documento {document.InvoiceNumber} está cancelado."),
            _ when reason is null => throw new DefaultException(
                $"O documento {document.InvoiceNumber} é anterior ao início da cobertura fiscal ({settings.StartDate.ToString(Date)})."),
            _ => throw new DefaultException($"O documento {document.InvoiceNumber} não tem NF e não pode ser rateado."),
        };
    }

    private async Task<SalesInvoiceItem> SingleLineAsync(SalesInvoice document)
    {
        var lines = await context.SalesInvoicesItems.AsNoTracking().Where(i => i.SalesInvoiceKey == document.Key).ToListAsync();
        return lines.Count == 1
            ? lines[0]
            : throw new DefaultException($"O documento {document.InvoiceNumber} precisa ter uma única linha para ser rateado.");
    }

    private async Task<DeliveryLine> DeliveryLineAsync(Guid itemKey) =>
        await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key == itemKey && i.SalesInvoiceKey != null)
            .Select(i => new DeliveryLine(i.Key!.Value, i.SalesInvoiceKey!.Value, i.ItemCode))
            .FirstOrDefaultAsync()
        ?? throw new NotFoundException("Entrega não encontrada.");

    private async Task<SalesInvoice> InvoiceAsync(Guid key, string notFound = "Documento de saída não encontrado.") =>
        await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key)
        ?? throw new NotFoundException(notFound);
}
