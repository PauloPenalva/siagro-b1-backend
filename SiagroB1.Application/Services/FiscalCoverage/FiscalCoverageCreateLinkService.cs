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
    private sealed record Line(Guid Key, Guid InvoiceKey, string ItemCode, string UnitOfMeasureCode, decimal Quantity, decimal UnitPrice,
        decimal? SapLineTotal);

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

        var (state, refusal) = FiscalCoverageManualGuard.CoveringNote(note, settings);
        if (refusal is not null)
            throw new DefaultException(refusal);
        await EnsureDeliveryAsync(note, noteLine, delivery, deliveryLine, salesContractKey, settings);

        var complement = await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == noteLine.ItemCode);
        var factor = PurchaseFiscalReconciliationRules.KgFactor(noteLine.UnitOfMeasureCode, complement)
                     ?? throw new DefaultException(FiscalCoverageRules.MissingKgFactorMessage(noteLine.ItemCode, noteLine.UnitOfMeasureCode));
        var lineKg = decimal.Round(noteLine.Quantity * factor, 3, MidpointRounding.ToEven);
        // R$ da nota do SAP quando ela já foi lida (conferência real de 21/12/2026), senão o do Siagro.
        var lineAmount = FiscalCoverageRules.LineAmount(noteLine.SapLineTotal, noteLine.Quantity, noteLine.UnitPrice);

        var linked = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.SalesInvoiceItemKey == salesInvoiceItemKey && l.Status != FiscalCoverageStatus.Reversed)
            .Select(l => new { l.Quantity, l.Amount })
            .ToListAsync();
        FiscalCoverageRules.EnsureWithinLine(lineKg, lineAmount, linked.Sum(l => l.Quantity), linked.Sum(l => l.Amount), quantity, amount);
        // O R$ segue o kg na proporção do saldo da linha (conferência real de 21/12/2026: 20.000 kg com o R$ cheio de 30.000).
        FiscalCoverageRules.EnsureProportional(lineKg, lineAmount, linked.Sum(l => l.Quantity), linked.Sum(l => l.Amount), quantity, amount);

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

    private async Task EnsureDeliveryAsync(SalesInvoice note, Line noteLine, SalesInvoice delivery, Line deliveryLine,
        Guid contractKey, FiscalCoverageManualGuard.Settings settings)
    {
        if (FiscalCoverageManualGuard.DeliveryRefusal(delivery, settings) is { } refusal)
            throw new DefaultException(refusal);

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
            .Select(i => new Line(i.Key!.Value, i.SalesInvoiceKey!.Value, i.ItemCode, i.UnitOfMeasureCode, i.Quantity, i.UnitPrice,
                i.SapLineTotal))
            .FirstOrDefaultAsync();

    private async Task<SalesInvoice> InvoiceAsync(Guid key) =>
        await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key)
        ?? throw new NotFoundException("Documento de saída não encontrado.");
}
