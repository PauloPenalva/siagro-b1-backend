using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Ajuste contábil (GAC-1226 parte B, §5.3): fecha sem NF a divergência definitiva de uma entrega <c>Closed</c> num contrato
/// (Real ≠ Fiscal). Grava um vínculo <c>AccountingAdjustment</c> sem linha de documento, com motivo e referência do lançamento
/// contábil; não cria título, documento nem chama o SAP. Kg e R$ ficam como vieram (o serviço não policia sinal nem tamanho
/// contra o saldo), e vários por par são aceitos.
/// Concorrência: como o "Vincular saldo" (<see cref="FiscalCoverageCreateLinkService"/>), a trava de emissão do documento da
/// entrega é tomada antes de qualquer leitura de situação ou saldo, e tudo é relido do banco depois dela; a gravação é um único
/// <c>SaveChanges</c>, com a trava ainda tomada.
/// </summary>
public class FiscalAccountingAdjustmentsCreateService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, FiscalCoverageSummaryService summary)
{
    private const int SettingsKey = 1;

    public const int MaxReasonLength = 500;
    public const int MaxReferenceLength = 100;

    public const string ReasonRequiredMessage = "Informe o motivo do ajuste contábil.";
    public const string ReasonTooLongMessage = "O motivo do ajuste contábil deve ter até 500 caracteres.";
    public const string ReferenceRequiredMessage = "Informe a referência do lançamento contábil.";
    public const string ReferenceTooLongMessage = "A referência do lançamento contábil deve ter até 100 caracteres.";
    public const string ValueRequiredMessage = "Informe kg ou valor do ajuste contábil.";

    private sealed record Line(Guid Key, Guid InvoiceKey, string ItemCode, SalesInvoiceDeliveryStatus DeliveryStatus);

    public async Task<Guid> ExecuteAsync(FiscalAccountingAdjustmentRequest request, string userName)
    {
        // 1. Chave e cobertura ligadas, só em SAPB1.
        FiscalCoverageManualGuard.Settings settings;
        try
        {
            settings = await FiscalCoverageManualGuard.SettingsAsync(context, configuration);
        }
        catch (DefaultException)
        {
            throw new DefaultException(FiscalAdjustmentsCreateService.DisabledMessage);
        }

        // A chave dos ajustes fiscais só barra a criação (o estorno segue valendo com ela desligada).
        var adjustmentsEnabled = await context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => s.FiscalAdjustmentsEnabled)
            .FirstOrDefaultAsync();
        if (!adjustmentsEnabled)
            throw new DefaultException(FiscalAdjustmentsCreateService.DisabledMessage);

        // 2 e 3. Motivo e referência aparados.
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            throw new DefaultException(ReasonRequiredMessage);
        if (reason.Length > MaxReasonLength)
            throw new DefaultException(ReasonTooLongMessage);
        var reference = request.AccountingReference?.Trim();
        if (string.IsNullOrEmpty(reference))
            throw new DefaultException(ReferenceRequiredMessage);
        if (reference.Length > MaxReferenceLength)
            throw new DefaultException(ReferenceTooLongMessage);

        // 4. Casas e valor.
        var quantity = FiscalAdjustmentDocumentRules.Scaled(request.Quantity, 3, FiscalAdjustmentsCreateService.QuantityScaleMessage);
        var amount = FiscalAdjustmentDocumentRules.Scaled(request.Amount, 2, FiscalAdjustmentsCreateService.AmountScaleMessage);
        if (quantity == 0m && amount == 0m)
            throw new DefaultException(ValueRequiredMessage);

        var first = await LineAsync(request.DeliveryItemKey) ?? throw new NotFoundException("Entrega não encontrada.");

        // 5. Trava do documento da entrega e releitura (nada rastreado antes entra na decisão).
        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, first.InvoiceKey);

        var delivery = await context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == first.InvoiceKey)
                       ?? throw new NotFoundException("Documento de saída não encontrado.");
        var line = await LineAsync(request.DeliveryItemKey) ?? throw new NotFoundException("Entrega não encontrada.");

        // 6. Recusas da entrega (documento vivo, não é nota avulsa, volume no contrato); cliente e produto são os da própria entrega.
        await FiscalCoverageManualGuard.EnsureDeliveryAsync(context, delivery, line.Key, line.ItemCode, delivery.CardCode, line.ItemCode,
            request.SalesContractKey, settings, covering: "O ajuste contábil");

        // 7. Só a entrega com apuração definitiva.
        if (line.DeliveryStatus != SalesInvoiceDeliveryStatus.Closed)
            throw new DefaultException(
                $"A entrega {delivery.InvoiceNumber} não tem apuração definitiva: o ajuste contábil só vale depois da conferência de entrega.");

        // 8. Saldo do par (já líquido dos ajustes contábeis vigentes).
        var pair = await summary.PairAsync(line.Key, request.SalesContractKey);
        if (pair is null || (Math.Abs(pair.BalanceQuantity ?? 0m) <= FiscalCoverageRules.QuantityTolerance && (pair.BalanceAmount ?? 0m) == 0m))
        {
            var contractCode = await context.SalesContracts.AsNoTracking()
                .Where(c => c.Key == request.SalesContractKey).Select(c => c.Code).FirstAsync();
            throw new DefaultException($"A entrega {delivery.InvoiceNumber} no contrato {contractCode} não tem saldo a ajustar.");
        }

        var link = new FiscalCoverageLink
        {
            Key = Guid.NewGuid(),
            SalesInvoiceItemKey = null,
            SalesContractKey = request.SalesContractKey,
            DeliveryItemKey = line.Key,
            ShipmentLoadKey = delivery.ShipmentLoadKey,
            Quantity = quantity,
            Amount = amount,
            Kind = FiscalCoverageKind.AccountingAdjustment,
            Origin = FiscalCoverageOrigin.Manual,
            Status = FiscalCoverageStatus.Active,
            AdjustmentReason = reason,
            AccountingReference = reference,
            CreatedAt = DateTime.Now,
            CreatedBy = userName,
        };
        context.FiscalCoverageLinks.Add(link);
        await context.SaveChangesAsync();
        return link.Key;
    }

    private Task<Line?> LineAsync(Guid itemKey) =>
        context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.Key == itemKey && i.SalesInvoiceKey != null)
            .Select(i => new Line(i.Key!.Value, i.SalesInvoiceKey!.Value, i.ItemCode, i.DeliveryStatus))
            .FirstOrDefaultAsync();
}
