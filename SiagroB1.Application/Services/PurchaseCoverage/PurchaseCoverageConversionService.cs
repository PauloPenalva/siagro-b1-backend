using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;
using R = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationRules;

namespace SiagroB1.Application.Services.PurchaseCoverage;

/// <summary>
/// Conversão da Conciliação Fiscal de Compras (GAC-1226 A1, desenho §9): cada linha de
/// <c>PURCHASE_FISCAL_RECONCILIATIONS</c> vira vínculo de compra (<c>Origin = System</c>, kg e R$, com contrato) ou, na
/// NF de produtor que fica no Siagro e ainda não tem contra-nota, plano de cobertura. A <c>Key</c> é preservada: o firme
/// de hoje (<c>OriginKey</c> = chave antiga) passa a ser o do vínculo. A tabela antiga não é apagada (fica como histórico).
/// <para>Idempotente pela chave: candidata é a linha antiga cuja chave não está em <c>FISCAL_COVERAGE_LINKS</c> nem em
/// <c>PURCHASE_COVERAGE_PLANS</c>. Todas as partes de uma linha antiga (rateio entre contratos) vão no mesmo SaveChanges,
/// então a chave original gravada garante que as partes também foram.</para>
/// Lotes de <see cref="BatchSize"/> linhas antigas, cada um com a própria gravação e o change tracker limpo no fim; o lote
/// que falha é refeito linha a linha, e a linha que falha (firme composto ou baixado que precisaria mudar, produto sem
/// fator de kg...) vai para o log com NF e romaneio e fica sem converter — a próxima gravação da configuração tenta de novo.
/// ⚠️ Fora de transação: o firme novo pede número por Dapper numa conexão própria (<see cref="FinancialDocumentsFirmSyncService"/>).
/// </summary>
public class PurchaseCoverageConversionService(AppDbContext context, IConfiguration configuration,
    PurchaseCoverageCarrierResolver carriers, FinancialDocumentsFirmSyncService firmSync,
    ILogger<PurchaseCoverageConversionService>? logger = null)
{
    public const int BatchSize = 50;

    /// <returns>Quantas linhas antigas foram convertidas; 0 com a chave desligada (ou fora do SAPB1).</returns>
    public async Task<int> ExecuteAsync(CancellationToken ct = default)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(context, configuration) is null)
            return 0;

        var converted = 0;
        // Linhas antigas que ficaram sem converter nesta rodada: continuam candidatas e, na ordem por chave, à frente
        // das que faltam ler — a página seguinte pula exatamente essas.
        var left = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await Candidates(context, left).ToListAsync(ct);
            if (batch.Count == 0)
                break;

            if (await TryConvertAsync(batch, ct) is { } count)
            {
                converted += count;
                left += batch.Count - count;
                continue;
            }

            // Uma linha derrubou o lote: cada uma na própria gravação, para as outras seguirem.
            foreach (var row in batch)
            {
                var one = await TryConvertAsync([row], ct) ?? 0;
                converted += one;
                left += 1 - one;
            }
        }

        if (converted > 0)
            logger?.LogInformation("Conversão da conciliação: {Count} linha(s) da conciliação antiga convertida(s).", converted);

        return converted;
    }

    /// <summary>
    /// Página de linhas antigas ainda sem vínculo nem plano com a mesma chave, em ordem de chave. Só LINQ traduzível:
    /// dois NOT EXISTS por chave e OFFSET/FETCH.
    /// </summary>
    internal static IQueryable<PurchaseFiscalReconciliation> Candidates(AppDbContext context, int skip) =>
        context.PurchaseFiscalReconciliations.AsNoTracking()
            .Where(r => !context.FiscalCoverageLinks.Any(l => l.Key == r.Key)
                        && !context.PurchaseCoveragePlans.Any(p => p.Key == r.Key))
            .OrderBy(r => r.Key)
            .Skip(skip)
            .Take(BatchSize);

    /// <summary>Rótulo da linha antiga para o log: NF e romaneio.</summary>
    private sealed class RowLabel
    {
        public string Document = "?";
        public string Transaction = "?";
    }

    /// <returns>Linhas antigas convertidas; nulo quando a gravação falhou (no lote de uma linha, já no log).</returns>
    private async Task<int?> TryConvertAsync(IReadOnlyList<PurchaseFiscalReconciliation> rows, CancellationToken ct)
    {
        // Os avisos só vão ao log depois da gravação: o lote refeito linha a linha não os repete.
        var notes = new List<Action>();
        var label = new RowLabel();
        try
        {
            var count = 0;
            foreach (var row in rows)
                if (await StageAsync(row, label, notes, ct))
                    count++;

            await context.SaveChangesAsync(ct);
            foreach (var note in notes)
                note();
            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (rows.Count == 1)
                logger?.LogWarning(e,
                    "Conversão da conciliação: NF {Document} × romaneio {Transaction} ficou sem converter. {Reason}",
                    label.Document, label.Transaction, e.Message);
            return null;
        }
        finally
        {
            // Lote seguinte com o change tracker limpo: o que falhou não vai junto, e a memória não cresce.
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>Enfileira o vínculo (ou o plano) da linha antiga e o firme dele. Falso = fica sem converter (com aviso).</summary>
    private async Task<bool> StageAsync(PurchaseFiscalReconciliation row, RowLabel label, List<Action> notes, CancellationToken ct)
    {
        var line = await context.PurchaseInvoicesItems.AsNoTracking()
                       .Include(l => l.PurchaseInvoice)
                       .FirstOrDefaultAsync(l => l.Key == row.PurchaseInvoiceItemKey, ct)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = line.PurchaseInvoice ?? throw new NotFoundException("Documento de entrada não encontrado.");
        var transactionCode = await context.StorageTransactions.AsNoTracking()
            .Where(t => t.Key == row.StorageTransactionKey)
            .Select(t => t.Code)
            .FirstOrDefaultAsync(ct);
        var document = R.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);
        var transaction = transactionCode ?? row.StorageTransactionKey.ToString();
        label.Document = document;
        label.Transaction = transaction;

        var contracts = await ContractsAsync(row.StorageTransactionKey, line.PurchaseContractKey, ct);
        if (contracts.Count == 0)
        {
            notes.Add(() => logger?.LogWarning(
                "Conversão da conciliação: NF {Document} × romaneio {Transaction} ficou sem converter: o romaneio não está alocado em contrato e a linha não tem contrato.",
                document, transaction));
            return false;
        }

        var kg = decimal.Round(row.Quantity, 3, MidpointRounding.ToEven);
        var (state, reason) = PurchaseCoverageRules.StateOf(invoice);
        var carrierLine = line;
        var toPlan = false;

        // Documento morto não carrega cobertura nenhuma: o vínculo nasce estornado na própria linha (o resolvedor recusaria).
        if (state != CoverageDocumentState.Dead)
        {
            var carrier = await carriers.ResolveAsync(invoice);
            if (carrier.Kind == PurchaseCoverageCarrierKind.CounterNote)
            {
                carrierLine = await context.PurchaseInvoicesItems.AsNoTracking()
                                  .Include(l => l.PurchaseInvoice)
                                  .FirstOrDefaultAsync(l => l.PurchaseInvoiceKey == carrier.CounterNoteKey
                                                            && l.ProducerInvoiceItemKey == row.PurchaseInvoiceItemKey, ct)
                              ?? throw new DefaultException(
                                  $"A contra-nota {carrier.CounterNoteNumber} não tem a linha correspondente à da NF {document}.");
                // Contranota viva: Active só se autorizada (Confirmed); senão Pending.
                state = carrierLine.PurchaseInvoice!.InvoiceStatus == InvoiceStatus.Confirmed
                    ? CoverageDocumentState.Active
                    : CoverageDocumentState.Pending;
                var noteNumber = carrier.CounterNoteNumber;
                notes.Add(() => logger?.LogInformation(
                    "Conversão da conciliação: NF de produtor {Document} × romaneio {Transaction} convertida na contra-nota {CounterNote}.",
                    document, transaction, noteNumber));
            }
            else if (carrier.Kind == PurchaseCoverageCarrierKind.Plan)
            {
                toPlan = true;
            }
        }

        // R$ = kg × total da linha que carrega ÷ kg dela.
        var complement = carrierLine.ItemCode is null
            ? null
            : await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == carrierLine.ItemCode, ct);
        var lineKg = PurchaseCoverageRules.LineKg(carrierLine, complement)
                     ?? throw new DefaultException(
                         FiscalCoverageRules.MissingKgFactorMessage(carrierLine.ItemCode ?? "", carrierLine.UnitOfMeasureCode ?? ""));
        if (lineKg <= 0m)
            throw new DefaultException($"A linha da NF {document} não tem quantidade.");
        var amount = decimal.Round(kg * PurchaseCoverageRules.LineAmount(carrierLine) / lineKg, 2, MidpointRounding.ToEven);

        var shares = contracts.Count == 1
            ? [(contracts[0].Key, kg, amount)]
            : FiscalCoverageRules.Split(kg, amount, contracts);
        // A chave original fica na maior parte (mesmo critério do resíduo em Split: o último dos maiores).
        var largest = 0;
        for (var i = 1; i < contracts.Count; i++)
            if (contracts[i].Weight >= contracts[largest].Weight)
                largest = i;

        var createdBy = string.IsNullOrWhiteSpace(row.CreatedBy) ? PurchaseCoverageRules.ConversionUser : row.CreatedBy;

        if (toPlan)
        {
            for (var i = 0; i < shares.Count; i++)
                context.PurchaseCoveragePlans.Add(new PurchaseCoveragePlan
                {
                    Key = i == largest ? row.Key : Guid.NewGuid(),
                    PurchaseInvoiceItemKey = row.PurchaseInvoiceItemKey,
                    PurchaseContractKey = shares[i].Key,
                    StorageTransactionKey = row.StorageTransactionKey,
                    Quantity = shares[i].Quantity,
                    Amount = shares[i].Amount,
                    CreatedAt = row.CreatedAt,
                    CreatedBy = createdBy,
                });

            // Regra de hoje: o firme da NF do produtor sem contranota é desfeito (composto ou baixado recusa).
            PurchaseFirmPayableRules.CancelLooseFirms(context, [row.Key], PurchaseCoverageRules.ConversionUser);
            notes.Add(() => logger?.LogInformation(
                "Conversão da conciliação: NF de produtor {Document} × romaneio {Transaction} sem contra-nota virou plano de cobertura; o firme foi cancelado.",
                document, transaction));
            return true;
        }

        var now = DateTime.Now;
        var links = new List<FiscalCoverageLink>();
        for (var i = 0; i < shares.Count; i++)
        {
            var link = new FiscalCoverageLink
            {
                Key = i == largest ? row.Key : Guid.NewGuid(),
                Side = FiscalCoverageSide.Purchase,
                PurchaseInvoiceItemKey = carrierLine.Key,
                PurchaseContractKey = shares[i].Key,
                StorageTransactionKey = row.StorageTransactionKey,
                Quantity = shares[i].Quantity,
                Amount = shares[i].Amount,
                Kind = FiscalCoverageKind.Invoice,
                // Fora do índice único da compra (Origin = 0): um par repetido da conciliação antiga não derruba a conversão.
                Origin = FiscalCoverageOrigin.System,
                Status = state == CoverageDocumentState.Pending ? FiscalCoverageStatus.Pending : FiscalCoverageStatus.Active,
                CreatedAt = row.CreatedAt,
                CreatedBy = createdBy,
            };
            if (state == CoverageDocumentState.Dead)
                PurchaseCoverageRules.Reverse(link, now, PurchaseCoverageRules.ConversionUser, reason!, manually: false);

            context.FiscalCoverageLinks.Add(link);
            links.Add(link);
        }

        // Pending mantém o firme de hoje até a confirmação; Active recalcula (valor igual não toca) ou cria o da parte nova;
        // estornado cancela o solto. Uma chamada por vínculo neste SaveChanges.
        foreach (var link in links.Where(l => l.Status != FiscalCoverageStatus.Pending))
            await firmSync.EnqueueCoverageSyncAsync(link, PurchaseCoverageRules.ConversionUser);

        return true;
    }

    /// <summary>
    /// Contrato(s) do vínculo, com o peso do rateio: o da linha, se o romaneio está alocado nele; senão o da única alocação;
    /// várias alocações → todas, pelo volume alocado; romaneio sem alocação → o da linha, se houver. Vazio = sem contrato.
    /// </summary>
    private async Task<List<(Guid Key, decimal Weight)>> ContractsAsync(Guid transactionKey, Guid? lineContractKey,
        CancellationToken ct)
    {
        var allocations = await context.PurchaseContractsAllocations.AsNoTracking()
            .Where(a => a.StorageTransactionKey == transactionKey)
            .GroupBy(a => a.PurchaseContractKey)
            .Select(g => new { ContractKey = g.Key, Volume = g.Sum(a => a.Volume) })
            .ToListAsync(ct);

        if (lineContractKey is { } lineContract
            && (allocations.Count == 0 || allocations.Any(a => a.ContractKey == lineContract)))
            return [(lineContract, 1m)];

        return allocations
            .OrderBy(a => a.ContractKey)
            .Select(a => (a.ContractKey, Math.Abs(a.Volume)))
            .ToList();
    }
}
