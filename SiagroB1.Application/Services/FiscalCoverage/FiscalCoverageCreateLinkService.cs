using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// "Vincular saldo" (GAC-1226 §5.4): a linha de uma NF de venda passa a cobrir kg e R$ de uma entrega num contrato.
/// <list type="bullet">
/// <item>NF que cobre: linha de documento Normal viva (pendente ou autorizada), a partir do início da cobertura. Pode ser
/// nota avulsa de ajuste. Devolução não se vincula à mão neste projeto: o vínculo dela segue a entrega de origem.</item>
/// <item>Entrega: linha de documento Normal confirmado do mesmo cliente, a partir do início, com volume no contrato, que
/// não seja nota avulsa de ajuste; com <c>RequireSameItem</c>, do mesmo produto. Entrega "Sem NF" vale.</item>
/// <item>Cria com a situação da NF, origem <c>Manual</c>, a carga da entrega. Teto da linha (RG2) com
/// <see cref="FiscalCoverageRules.EnsureWithinLine"/>.</item>
/// </list>
/// Concorrência: a trava de emissão dos dois documentos (NF e entrega), na ordem das chaves, é tomada antes de qualquer
/// leitura de situação ou saldo, e tudo é lido do banco depois dela (<c>AsNoTracking</c>): nada rastreado antes pela
/// requisição entra na decisão. Duas gravações simultâneas na mesma linha: a segunda é recusada pela trava ou, depois da
/// primeira, pelo saldo. A gravação é um único <c>SaveChanges</c> (atômico), feito com a trava ainda tomada.
/// </summary>
public class FiscalCoverageCreateLinkService(AppDbContext context, IConfiguration configuration, NfeNumberReservationService reservation)
{
    private const string Date = "dd/MM/yyyy";

    private sealed record Line(Guid Key, Guid InvoiceKey, string ItemCode, string UnitOfMeasureCode, decimal Quantity, decimal UnitPrice);

    public async Task<Guid> ExecuteAsync(Guid salesInvoiceItemKey, Guid deliveryItemKey, Guid salesContractKey,
        decimal quantity, decimal amount, string userName)
    {
        var settings = await FiscalCoverageManualGuard.SettingsAsync(context, configuration);

        quantity = decimal.Round(quantity, 3, MidpointRounding.ToEven);
        amount = decimal.Round(amount, 2, MidpointRounding.ToEven);
        if (quantity <= 0m || amount <= 0m)
            throw new DefaultException("Informe kg e valor maiores que zero.");

        var noteLine = await LineAsync(salesInvoiceItemKey) ?? throw new NotFoundException("Linha da NF não encontrada.");
        var deliveryLine = await LineAsync(deliveryItemKey) ?? throw new NotFoundException("Entrega não encontrada.");

        await using var documentLocks = await FiscalCoverageManualGuard.LockAsync(reservation, noteLine.InvoiceKey, deliveryLine.InvoiceKey);

        // Daqui em diante, só o banco depois da trava.
        var note = await InvoiceAsync(noteLine.InvoiceKey);
        var delivery = await InvoiceAsync(deliveryLine.InvoiceKey);
        noteLine = await LineAsync(salesInvoiceItemKey) ?? throw new NotFoundException("Linha da NF não encontrada.");
        deliveryLine = await LineAsync(deliveryItemKey) ?? throw new NotFoundException("Entrega não encontrada.");

        var state = EnsureCoveringNote(note, settings);
        await EnsureDeliveryAsync(note, noteLine, delivery, deliveryLine, salesContractKey, settings);

        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == noteLine.ItemCode);
        var factor = PurchaseFiscalReconciliationRules.KgFactor(noteLine.UnitOfMeasureCode, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(noteLine.ItemCode, noteLine.UnitOfMeasureCode));
        var lineKg = decimal.Round(noteLine.Quantity * factor, 3, MidpointRounding.ToEven);
        var lineAmount = decimal.Round(noteLine.Quantity * noteLine.UnitPrice, 2, MidpointRounding.ToEven);

        var linked = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.SalesInvoiceItemKey == salesInvoiceItemKey && l.Status != FiscalCoverageStatus.Reversed)
            .Select(l => new { l.Quantity, l.Amount })
            .ToListAsync();
        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, linked.Sum(l => l.Quantity), linked.Sum(l => l.Amount), quantity, amount);

        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(),
            SalesInvoiceItemKey = salesInvoiceItemKey,
            SalesContractKey = salesContractKey,
            DeliveryItemKey = deliveryItemKey,
            ShipmentLoadKey = delivery.ShipmentLoadKey,
            Quantity = quantity,
            Amount = amount,
            Kind = FiscalCoverageKind.Invoice,
            Origin = FiscalCoverageOrigin.Manual,
            Status = state == CoverageDocumentState.Active ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
            CreatedAt = DateTime.Now,
            CreatedBy = userName,
        };
        context.FiscalCoverageLinks.Add(link);
        await context.SaveChangesAsync();
        return link.Key;
    }

    /// <summary>Situação da NF que cobre; recusa a que não pode cobrir, nomeando-a.</summary>
    private static CoverageDocumentState EnsureCoveringNote(SalesInvoice note, FiscalCoverageManualGuard.Settings settings)
    {
        if (note.InvoiceType == SalesInvoiceType.Return)
            throw new DefaultException("Linha de devolução não se vincula à mão: o vínculo dela segue a entrega de origem.");
        if (note.InvoiceType != SalesInvoiceType.Normal)
            throw new DefaultException("Só linha de NF de venda normal cobre entregas.");

        var (state, reason) = FiscalCoverageRules.StateOf(note, settings.StartDate);
        return state switch
        {
            CoverageDocumentState.Pending or CoverageDocumentState.Active => state,
            CoverageDocumentState.Dead => throw new DefaultException(
                $"A NF {NameOf(note)} está cancelada ou com a confirmação estornada e não pode cobrir entregas."),
            _ when reason is null => throw new DefaultException(
                $"A NF {NameOf(note)} é anterior ao início da cobertura fiscal ({settings.StartDate.ToString(Date)})."),
            _ => throw new DefaultException($"O documento {note.InvoiceNumber} não tem NF e não pode cobrir entregas."),
        };
    }

    private async Task EnsureDeliveryAsync(SalesInvoice note, Line noteLine, SalesInvoice delivery, Line deliveryLine,
        Guid contractKey, FiscalCoverageManualGuard.Settings settings)
    {
        if (delivery.InvoiceType != SalesInvoiceType.Normal)
            throw new DefaultException($"O documento {delivery.InvoiceNumber} não é de entrega: escolha uma linha de documento de saída normal.");
        if (delivery.InvoiceStatus is not (InvoiceStatus.Confirmed or InvoiceStatus.Returned))
            throw new DefaultException($"O documento {delivery.InvoiceNumber} da entrega não está confirmado.");
        if ((delivery.InvoiceDate ?? DateTime.MinValue).Date < settings.StartDate)
            throw new DefaultException(
                $"O documento {delivery.InvoiceNumber} da entrega é anterior ao início da cobertura fiscal ({settings.StartDate.ToString(Date)}).");

        var allocations = await context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.SalesInvoiceItemKey == deliveryLine.Key)
            .Select(a => new { a.SalesContractKey, a.Volume, a.Origin })
            .ToListAsync();
        if (allocations.Any(a => a.Origin == SalesContractAllocationOrigin.FiscalAdjustment))
            throw new DefaultException($"A linha do documento {delivery.InvoiceNumber} é de nota avulsa de ajuste e não é entrega.");

        if (!string.Equals(note.CardCode, delivery.CardCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException($"A NF é do cliente {note.CardCode} e a entrega é do {delivery.CardCode}.");
        if (settings.RequireSameItem && !string.Equals(noteLine.ItemCode, deliveryLine.ItemCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException($"A NF é do produto {noteLine.ItemCode} e a entrega é do {deliveryLine.ItemCode}.");

        var contractCode = await context.SalesContracts.AsNoTracking()
                               .Where(c => c.Key == contractKey)
                               .Select(c => new { c.Code })
                               .FirstOrDefaultAsync()
                           ?? throw new NotFoundException("Contrato não encontrado.");
        if (allocations.Where(a => a.SalesContractKey == contractKey).Sum(a => a.Volume) <= 0m)
            throw new DefaultException($"A entrega do documento {delivery.InvoiceNumber} não tem volume no contrato {contractCode.Code}.");
    }

    private Task<Line?> LineAsync(Guid itemKey) =>
        context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key == itemKey && i.SalesInvoiceKey != null)
            .Select(i => new Line(i.Key!.Value, i.SalesInvoiceKey!.Value, i.ItemCode, i.UnitOfMeasureCode, i.Quantity, i.UnitPrice))
            .FirstOrDefaultAsync();

    private async Task<SalesInvoice> InvoiceAsync(Guid key) =>
        await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key)
        ?? throw new NotFoundException("Documento de saída não encontrado.");

    /// <summary>A nota pelo número fiscal; sem ele, o número do documento.</summary>
    private static string? NameOf(SalesInvoice invoice) =>
        string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) ? invoice.InvoiceNumber : invoice.TaxDocumentNumber;
}
