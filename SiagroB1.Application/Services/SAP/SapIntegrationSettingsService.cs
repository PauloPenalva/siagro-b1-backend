using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Configuração da integração SAP da empresa (linha única). Sem linha, vale o padrão: a tela abre
/// e o job roda sem exigir semeadura.
/// </summary>
public class SapIntegrationSettingsService(
    IUnitOfWork db,
    ILogger<SapIntegrationSettingsService>? logger = null,
    ILogger<FiscalCoverageBackfillService>? backfillLogger = null,
    PurchaseCoverageConversionService? conversion = null,
    IConfiguration? configuration = null)
{
    private const int SingleKey = 1;
    public const int MaxWarningTextLength = 1000;

    public async Task<SapIntegrationSettingsModel> GetAsync()
    {
        var row = await db.Context.SapIntegrationSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SingleKey);
        return ToModel(row ?? new SapIntegrationSettings());
    }

    /// <summary>Grava liga/desliga e intervalo. A última execução nunca vem do cliente.</summary>
    public async Task<SapIntegrationSettingsModel> SaveAsync(SapIntegrationSettingsModel model)
    {
        if (model.InvoiceSyncIntervalMinutes is < SapIntegrationSettings.MinIntervalMinutes or > SapIntegrationSettings.MaxIntervalMinutes)
            throw new DefaultException("Informe um intervalo entre 1 e 1440 minutos.");

        // Nulo = o cliente não mandou o campo: mantém o gravado.
        var groupCodes = model.RuralProducerGroupCodes is null ? null : NormalizeGroupCodes(model.RuralProducerGroupCodes);

        var row = await db.Context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == SingleKey);

        if (row is null)
        {
            row = new SapIntegrationSettings { Key = SingleKey };
            db.Context.SapIntegrationSettings.Add(row);
        }

        var wasEnabled = row.FiscalCoverageEnabled;
        var oldStartDate = row.FiscalCoverageStartDate;

        await ApplyCoverageAsync(row, model);

        // Revisão final: em SAPB1 a conversão sempre é registrada; ligar a compra sem ela deixaria a conciliação antiga sem
        // converter em silêncio. Falha alto, antes de gravar. Sem IConfiguration (testes), o modo não é lido.
        if (row.PurchaseCoverageEnabled && conversion is null && ErpMode.IsSapB1(configuration))
            throw new InvalidOperationException(
                "Cobertura fiscal de compra ligada em SAPB1 sem a conversão da conciliação (PurchaseCoverageConversionService): erro de montagem.");

        row.InvoiceSyncEnabled = model.InvoiceSyncEnabled;
        row.InvoiceSyncIntervalMinutes = model.InvoiceSyncIntervalMinutes;
        if (model.RuralProducerGroupCodes is not null)
            row.RuralProducerGroupCodes = groupCodes;

        await db.SaveChangesAsync();

        // GAC-1226 B1: ligada agora (ou com outra data de início), a cobertura alcança os documentos que já existiam.
        if (row.FiscalCoverageEnabled && (!wasEnabled || row.FiscalCoverageStartDate != oldStartDate))
            await BackfillCoverageAsync();

        // GAC-1226 A1 (desenho §9): com a cobertura de compra ligada, toda gravação converte o que restar da conciliação
        // antiga (idempotente; sem nada a converter, só a leitura da chave e uma consulta de candidatas).
        if (row.PurchaseCoverageEnabled)
            await ConvertReconciliationAsync();

        return ToModel(row);
    }

    /// <summary>Depois da configuração gravada: falha aqui nunca desfaz a gravação nem chega ao usuário — só ao log.</summary>
    private async Task ConvertReconciliationAsync()
    {
        if (conversion is null) return;

        try
        {
            await conversion.ExecuteAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger?.LogError(e,
                "Cobertura fiscal de compra ligada, mas a conversão da conciliação falhou; grave a configuração de novo para tentar outra vez.");
        }
    }

    /// <summary>
    /// Depois da configuração gravada: falha aqui nunca desfaz a gravação nem chega ao usuário — a varredura de cada
    /// rodada da sincronização tenta de novo.
    /// </summary>
    private async Task BackfillCoverageAsync()
    {
        try
        {
            var count = await new FiscalCoverageBackfillService(db.Context, backfillLogger).ExecuteAsync();
            if (count > 0)
                logger?.LogInformation("Cobertura fiscal ligada: {Count} vínculo(s) de documentos já existentes criado(s) ou ativado(s).",
                    count);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger?.LogError(e, "Cobertura fiscal ligada, mas a recuperação dos documentos já existentes falhou; a sincronização tenta de novo.");
        }
    }

    /// <summary>
    /// Campos da cobertura fiscal (GAC-1226): nulo mantém o gravado. Valida o resultado final (o que fica gravado),
    /// não só o que veio, e só então altera a linha.
    /// </summary>
    private async Task ApplyCoverageAsync(SapIntegrationSettings row, SapIntegrationSettingsModel model)
    {
        var enabled = model.FiscalCoverageEnabled ?? row.FiscalCoverageEnabled;
        var startDate = model.FiscalCoverageStartDate ?? row.FiscalCoverageStartDate;
        var purchase = model.PurchaseCoverageEnabled ?? row.PurchaseCoverageEnabled;
        var purchaseStartDate = model.PurchaseCoverageStartDate ?? row.PurchaseCoverageStartDate;
        var advance = model.AdvanceBillingEnabled ?? row.AdvanceBillingEnabled;
        var toleranceQuantity = model.CoverageToleranceQuantity ?? row.CoverageToleranceQuantity;
        var toleranceAmount = model.CoverageToleranceAmount ?? row.CoverageToleranceAmount;
        var deadline = model.NfeCancellationDeadlineHours ?? row.NfeCancellationDeadlineHours;
        var adjustments = model.FiscalAdjustmentsEnabled ?? row.FiscalAdjustmentsEnabled;

        if (enabled && startDate is null)
            throw new DefaultException("Informe a data de início da cobertura fiscal.");

        if (advance && !enabled)
            throw new DefaultException("A emissão de NF antes da expedição exige a cobertura fiscal ligada.");

        if (adjustments && !enabled)
            throw new DefaultException("Os ajustes fiscais exigem a cobertura fiscal ligada.");

        if (purchase && purchaseStartDate is null)
            throw new DefaultException("Informe a data de início da cobertura fiscal de compra.");

        if (purchase && !enabled)
            throw new DefaultException("A cobertura fiscal de compra exige a cobertura fiscal ligada.");

        // A caixa das NF-e recebidas é lida do banco do add-on: sem a conexão, a compra ficaria ligada e vazia.
        if (purchase && string.IsNullOrWhiteSpace(configuration?.GetConnectionString("SapFiscalAddonDB")))
            throw new DefaultException(
                "A cobertura fiscal de compra exige a conexão com o banco do add-on fiscal (SapFiscalAddonDB).");

        if (row.PurchaseCoverageEnabled && !purchase
            && (await db.Context.FiscalCoverageLinks.AnyAsync(l => l.Side == FiscalCoverageSide.Purchase)
                || await db.Context.PurchaseCoveragePlans.AnyAsync()))
            throw new DefaultException("A cobertura fiscal de compra não pode ser desligada: já existem vínculos de compra.");

        if (toleranceQuantity < 0 || toleranceAmount < 0)
            throw new DefaultException("A tolerância não pode ser negativa.");

        if (deadline < 1)
            throw new DefaultException(DeadlineBelowOneMessage);

        if (model.NfeCancellationWarningText?.Trim().Length > MaxWarningTextLength)
            throw new DefaultException($"O aviso de cancelamento deve ter no máximo {MaxWarningTextLength} caracteres.");

        if (model.FutureDeliveryMotherUsageCode <= 0 || model.FutureDeliveryRemittanceUsageCode <= 0)
            throw new DefaultException("O código da utilização da entrega futura deve ser maior que zero.");

        // A data decide quais NFs entram na cobertura: com vínculo gravado, mudá-la reescreveria o histórico.
        if (model.FiscalCoverageStartDate is { } newDate && row.FiscalCoverageStartDate is { } oldDate
            && newDate.Date != oldDate.Date
            && await db.Context.FiscalCoverageLinks.AnyAsync(l => l.Side == FiscalCoverageSide.Sale))
            throw new DefaultException("A data de início não pode mudar: já existem vínculos de cobertura fiscal.");

        row.FiscalCoverageEnabled = enabled;
        row.FiscalCoverageStartDate = startDate?.Date;
        row.PurchaseCoverageEnabled = purchase;
        row.PurchaseCoverageStartDate = purchaseStartDate?.Date;
        row.AdvanceBillingEnabled = advance;
        row.FiscalAdjustmentsEnabled = adjustments;
        row.CoverageToleranceQuantity = decimal.Round(toleranceQuantity, 3, MidpointRounding.ToEven);
        row.CoverageToleranceAmount = decimal.Round(toleranceAmount, 2, MidpointRounding.ToEven);
        row.NfeCancellationDeadlineHours = deadline;
        if (model.CoverageRequireSameItem is not null)
            row.CoverageRequireSameItem = model.CoverageRequireSameItem.Value;
        if (model.NfeCancellationWarningText is not null)
            row.NfeCancellationWarningText = string.IsNullOrWhiteSpace(model.NfeCancellationWarningText)
                ? null
                : model.NfeCancellationWarningText.Trim();
        // Gravadas mesmo com a cobertura de compra desligada, como os demais campos dela. Sem conferência na OUSG.
        if (model.SendsFutureDeliveryMotherUsageCode())
            row.FutureDeliveryMotherUsageCode = model.FutureDeliveryMotherUsageCode;
        if (model.SendsFutureDeliveryRemittanceUsageCode())
            row.FutureDeliveryRemittanceUsageCode = model.FutureDeliveryRemittanceUsageCode;
    }

    public const string DeadlineBelowOneMessage = "O prazo de cancelamento deve ser de pelo menos 1 hora.";

    /// <summary>Códigos numéricos válidos da lista separada por vírgula; o resto é ignorado.</summary>
    public static IReadOnlySet<short> ParseGroupCodes(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => short.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (short?)n : null)
            .Where(n => n is not null).Select(n => n!.Value).ToHashSet();

    private static string? NormalizeGroupCodes(string csv)
    {
        var parts = csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var numbers = new SortedSet<short>();
        foreach (var part in parts)
        {
            if (!short.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new DefaultException("Informe os grupos de produtor rural pelos códigos do SAP.");
            numbers.Add(n);
        }

        return numbers.Count == 0 ? null : string.Join(',', numbers);
    }

    public static SapIntegrationSettingsModel ToModel(SapIntegrationSettings row) => new()
    {
        InvoiceSyncEnabled = row.InvoiceSyncEnabled,
        InvoiceSyncIntervalMinutes = row.InvoiceSyncIntervalMinutes,
        InvoiceSyncLastRunAt = row.InvoiceSyncLastRunAt,
        RuralProducerGroupCodes = row.RuralProducerGroupCodes,
        FiscalCoverageEnabled = row.FiscalCoverageEnabled,
        FiscalCoverageStartDate = row.FiscalCoverageStartDate,
        PurchaseCoverageEnabled = row.PurchaseCoverageEnabled,
        PurchaseCoverageStartDate = row.PurchaseCoverageStartDate,
        AdvanceBillingEnabled = row.AdvanceBillingEnabled,
        FiscalAdjustmentsEnabled = row.FiscalAdjustmentsEnabled,
        CoverageRequireSameItem = row.CoverageRequireSameItem,
        CoverageToleranceQuantity = row.CoverageToleranceQuantity,
        CoverageToleranceAmount = row.CoverageToleranceAmount,
        NfeCancellationDeadlineHours = row.NfeCancellationDeadlineHours,
        NfeCancellationWarningText = string.IsNullOrWhiteSpace(row.NfeCancellationWarningText)
            ? SapIntegrationSettings.DefaultCancellationWarningText
            : row.NfeCancellationWarningText,
        FutureDeliveryMotherUsageCode = row.FutureDeliveryMotherUsageCode,
        FutureDeliveryRemittanceUsageCode = row.FutureDeliveryRemittanceUsageCode,
    };
}
