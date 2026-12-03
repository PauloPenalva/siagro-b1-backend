using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Terceiro de produtor rural na filial que emite contra-nota: confirma só no Siagro, a nota não vai ao SAP pela fatia 3
/// (GAC-1226 fatia 4, spec §6.1). Só leitura: nada é gravado aqui.
/// </summary>
/// <remarks>
/// Fica no Siagro quando: SAPB1, a filial marca <c>IssuesProducerCounterNote</c>, a filial emite NF-e (sem isso a contra-nota
/// não poderia ser emitida e a nota não seria lançada por ninguém), há grupos de produtor rural configurados e o grupo do
/// parceiro no SAP (OCRD) está entre eles. As leituras do banco do Siagro vêm primeiro: filial sem a marca, sem emissão ou
/// sem grupos configurados decide sem tocar no SAP.
/// </remarks>
public class SapRuralProducerNoteRule(IUnitOfWork db, NfeIssuanceGate gate, SapPurchaseInvoiceReader reader,
    ILogger<SapRuralProducerNoteRule> logger)
{
    private const int SettingsKey = 1;

    /// <summary>
    /// true = não lança no SAP. Falha de leitura do SAP → <see cref="SapSalesInvoiceDraftService.SapReadFailedMessage"/>
    /// (nunca decide às cegas).
    /// </summary>
    public virtual async Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice)
    {
        if (!gate.IsSapB1 || string.IsNullOrWhiteSpace(invoice.BranchCode))
            return false;

        var issuesCounterNote = await db.Context.Branchs.AsNoTracking()
            .Where(b => b.Code == invoice.BranchCode).Select(b => b.IssuesProducerCounterNote).FirstOrDefaultAsync();
        if (!issuesCounterNote)
            return false;

        var groups = SapIntegrationSettingsService.ParseGroupCodes(await db.Context.SapIntegrationSettings.AsNoTracking()
            .Where(x => x.Key == SettingsKey).Select(x => x.RuralProducerGroupCodes).FirstOrDefaultAsync());
        if (groups.Count == 0 || !await gate.IsActiveAsync(invoice.BranchCode))
            return false;

        try
        {
            return await reader.PartnerGroupAsync(invoice.CardCode) is { } group && groups.Contains(group);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao ler o grupo do parceiro {CardCode} no banco do SAP.", invoice.CardCode);
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }
    }
}
