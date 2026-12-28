using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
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
/// de hoje (<c>OriginKey</c> = chave antiga) passa a ser o do vínculo (e vai para o contrato dele). A tabela antiga não é
/// apagada (fica como histórico).
/// <para>Idempotente pela MARCA da linha antiga (revisão final I2): candidata é a linha com <c>ConvertedAt</c> nulo, e a
/// marca é gravada no MESMO SaveChanges que cria o vínculo (ou as partes do rateio, ou o plano). Não pela chave: o vínculo
/// ou plano com a chave antiga pode sumir depois (o plano transferido para a contra-nota ganha vínculo de chave nova; o
/// plano removido pelo usuário some) e a linha antiga voltaria a ser convertida. O anti-join pela chave continua como
/// segunda trava, de graça: protege as linhas convertidas antes de a marca existir.</para>
/// <para>Páginas de <see cref="BatchSize"/> linhas antigas, agrupadas pelo documento que carrega a cobertura (a NF, ou a
/// contra-nota do produtor): por documento, a trava de emissão (a mesma do vínculo à mão e da confirmação, sem espera) e
/// uma gravação, com o change tracker limpo no fim. Documento em uso → as linhas dele ficam para a próxima gravação da
/// configuração. Depois da trava tudo é relido e o teto da linha (vínculos vivos + planos + o que já entrou nesta
/// gravação) é respeitado. A gravação que falha é refeita linha a linha, e a linha que falha (firme composto ou baixado
/// que precisaria mudar, produto sem fator de kg...) vai para o log com NF e romaneio e fica sem converter.</para>
/// ⚠️ Fora de transação: o firme novo pede número por Dapper numa conexão própria (<see cref="FinancialDocumentsFirmSyncService"/>).
/// </summary>
public class PurchaseCoverageConversionService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseCoverageCarrierResolver carriers, FinancialDocumentsFirmSyncService firmSync,
    ILogger<PurchaseCoverageConversionService>? logger = null)
{
    public const int BatchSize = 50;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private const string Unconverted = "Conversão da conciliação: NF {Document} × romaneio {Transaction} ficou sem converter";

    // Motivos do resumo do fim da rodada (revisão final I3); o aviso de cada linha continua com o detalhe.
    private const string NoContractReason = "sem contrato";
    private const string KgExceededReason = "kg da linha já coberto";
    private const string AmountCoveredReason = "valor da linha já coberto";
    private const string BusyReason = "documento em uso";
    private const string FailedReason = "recusa ou falha na validação/gravação";

    /// <summary>Linhas antigas que ficaram sem converter nesta rodada, por motivo (só o que a gravação confirmou).</summary>
    private readonly Dictionary<string, int> _unconverted = new(StringComparer.Ordinal);

    private void Tally(string reason) => _unconverted[reason] = _unconverted.GetValueOrDefault(reason) + 1;

    /// <summary>A linha antiga com o rótulo do log (NF e romaneio), lido antes da trava.</summary>
    private sealed record OldRow(PurchaseFiscalReconciliation Old, string Document, string Transaction);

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
            var page = await Candidates(context, left).ToListAsync(ct);
            if (page.Count == 0)
                break;

            // Agrupa pelo documento que carrega a cobertura: uma trava e uma gravação por documento.
            var groups = new Dictionary<Guid, List<OldRow>>();
            foreach (var old in page)
            {
                if (await PrepareAsync(old, ct) is not { } prepared)
                {
                    left++;
                    continue;
                }

                if (!groups.TryGetValue(prepared.DocumentKey, out var rows))
                    groups[prepared.DocumentKey] = rows = [];
                rows.Add(prepared.Row);
            }

            foreach (var (documentKey, rows) in groups)
            {
                var count = await ConvertDocumentAsync(documentKey, rows, ct);
                converted += count;
                left += rows.Count - count;
            }
        }

        if (converted > 0)
            logger?.LogInformation("Conversão da conciliação: {Count} linha(s) da conciliação antiga convertida(s).", converted);

        // Revisão final I3: uma linha de resumo do que ficou para trás, por motivo (os avisos por linha já foram).
        if (_unconverted.Count > 0)
            logger?.LogInformation(
                "Conversão da conciliação: {Count} linha(s) da conciliação antiga ficaram sem converter ({Reasons}); a próxima gravação da configuração tenta de novo.",
                _unconverted.Values.Sum(),
                string.Join("; ", _unconverted.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}: {r.Value}")));
        _unconverted.Clear();

        return converted;
    }

    /// <summary>
    /// Linhas antigas ainda não convertidas: <c>ConvertedAt</c> nulo e — segunda trava — sem vínculo nem plano com a mesma
    /// chave. Só LINQ traduzível: IS NULL e dois NOT EXISTS por chave.
    /// </summary>
    internal static IQueryable<PurchaseFiscalReconciliation> UnconvertedRows(AppDbContext context) =>
        context.PurchaseFiscalReconciliations.AsNoTracking()
            .Where(r => r.ConvertedAt == null
                        && !context.FiscalCoverageLinks.Any(l => l.Key == r.Key)
                        && !context.PurchaseCoveragePlans.Any(p => p.Key == r.Key));

    /// <summary>Página de <see cref="UnconvertedRows"/>, em ordem de chave (OFFSET/FETCH).</summary>
    internal static IQueryable<PurchaseFiscalReconciliation> Candidates(AppDbContext context, int skip) =>
        UnconvertedRows(context)
            .OrderBy(r => r.Key)
            .Skip(skip)
            .Take(BatchSize);

    /// <summary>Rótulo da linha antiga e documento que carrega a cobertura dela (só leitura). Nulo = sem converter, já no log.</summary>
    private async Task<(OldRow Row, Guid DocumentKey)?> PrepareAsync(PurchaseFiscalReconciliation old, CancellationToken ct)
    {
        var document = "?";
        var transaction = old.StorageTransactionKey.ToString();
        try
        {
            var invoice = await context.PurchaseInvoicesItems.AsNoTracking()
                              .Where(l => l.Key == old.PurchaseInvoiceItemKey)
                              .Select(l => l.PurchaseInvoice)
                              .FirstOrDefaultAsync(ct)
                          ?? throw new NotFoundException("Documento de entrada não encontrado.");
            document = R.TaxDocument(invoice.TaxDocumentNumber, invoice.TaxDocumentSeries, invoice.InvoiceNumber);
            transaction = await context.StorageTransactions.AsNoTracking()
                              .Where(t => t.Key == old.StorageTransactionKey)
                              .Select(t => t.Code)
                              .FirstOrDefaultAsync(ct)
                          ?? transaction;

            var documentKey = invoice.Key;
            if (PurchaseCoverageRules.StateOf(invoice).State != CoverageDocumentState.Dead
                && await carriers.ResolveAsync(invoice) is { Kind: PurchaseCoverageCarrierKind.CounterNote, CounterNoteKey: { } noteKey })
                documentKey = noteKey;

            return (new OldRow(old, document, transaction), documentKey);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger?.LogWarning(e, Unconverted + ". {Reason}", document, transaction, e.Message);
            Tally(FailedReason);
            return null;
        }
    }

    /// <summary>Converte as linhas de um documento sob a trava dele. Documento em uso: nenhuma, com aviso por linha.</summary>
    private async Task<int> ConvertDocumentAsync(Guid documentKey, List<OldRow> rows, CancellationToken ct)
    {
        IAsyncDisposable documentLock;
        try
        {
            documentLock = await PurchaseCoverageDocumentLock.LockAsync(context, reservation, documentKey);
        }
        catch (DefaultException)
        {
            foreach (var row in rows)
            {
                logger?.LogWarning(Unconverted + ": o documento está em uso por outra operação; a próxima gravação da configuração tenta de novo.",
                    row.Document, row.Transaction);
                Tally(BusyReason);
            }
            return 0;
        }

        // A trava fica tomada até a gravação de cada linha.
        await using (documentLock)
        {
            if (await TryConvertAsync(rows, documentKey, ct) is { } count)
                return count;

            // Uma linha derrubou a gravação: cada uma na própria, para as outras seguirem.
            var converted = 0;
            foreach (var row in rows)
                converted += await TryConvertAsync([row], documentKey, ct) ?? 0;
            return converted;
        }
    }

    /// <returns>Linhas antigas convertidas; nulo quando a gravação falhou (com uma linha só, já no log).</returns>
    private async Task<int?> TryConvertAsync(IReadOnlyList<OldRow> rows, Guid documentKey, CancellationToken ct)
    {
        // Os avisos só vão ao log depois da gravação: a gravação refeita linha a linha não os repete.
        var notes = new List<Action>();
        try
        {
            var count = 0;
            foreach (var row in rows)
                if (await StageAsync(row, documentKey, notes, ct))
                    count++;

            await context.SaveChangesAsync(ct);
            foreach (var note in notes)
                note();
            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (rows.Count == 1)
            {
                logger?.LogWarning(e, Unconverted + ". {Reason}", rows[0].Document, rows[0].Transaction, e.Message);
                Tally(FailedReason);
            }
            return null;
        }
        finally
        {
            // Gravação seguinte com o change tracker limpo: o que falhou não vai junto, e a memória não cresce.
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>Enfileira o vínculo (ou o plano) da linha antiga e o firme dele. Falso = fica sem converter (com aviso).</summary>
    private async Task<bool> StageAsync(OldRow oldRow, Guid documentKey, List<Action> notes, CancellationToken ct)
    {
        var (row, document, transaction) = oldRow;

        // Daqui em diante, só o banco depois da trava.
        var line = await context.PurchaseInvoicesItems.AsNoTracking()
                       .Include(l => l.PurchaseInvoice)
                       .FirstOrDefaultAsync(l => l.Key == row.PurchaseInvoiceItemKey, ct)
                   ?? throw new NotFoundException("Linha de documento de entrada não encontrada.");
        var invoice = line.PurchaseInvoice ?? throw new NotFoundException("Documento de entrada não encontrado.");

        var contracts = await ContractsAsync(row.StorageTransactionKey, line.PurchaseContractKey, ct);
        if (contracts.Count == 0)
        {
            notes.Add(() => logger?.LogWarning(
                Unconverted + ": o romaneio não está alocado em contrato (com volume líquido positivo) e a linha não tem contrato.",
                document, transaction));
            notes.Add(() => Tally(NoContractReason));
            return false;
        }

        var kg = decimal.Round(row.Quantity, 3, MidpointRounding.ToEven);
        var (state, reason) = PurchaseCoverageRules.StateOf(invoice);
        var carrierLine = line;
        var toPlan = false;

        // Entrega futura: as mesmas regras do vínculo à mão. No documento morto o vínculo nasce estornado e não cobre nada.
        if (state != CoverageDocumentState.Dead)
        {
            PurchaseCoverageLinkRules.EnsureRoleAcceptsLink(invoice, withDelivery: true);
            foreach (var (contractKey, _) in contracts)
                await PurchaseCoverageLinkRules.EnsureMotherCoversContractAsync(context, invoice, contractKey);
        }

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

        // A trava tomada é a do documento que carrega; se isso mudou desde a leitura de antes da trava, fica para depois.
        if (carrierLine.PurchaseInvoiceKey != documentKey)
            throw new DefaultException("O documento que carrega a cobertura mudou durante a conversão; a próxima gravação da configuração tenta de novo.");

        // R$ = kg × total da linha que carrega ÷ kg dela.
        var complement = carrierLine.ItemCode is null
            ? null
            : await context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == carrierLine.ItemCode, ct);
        var lineKg = PurchaseCoverageRules.LineKg(carrierLine, complement)
                     ?? throw new DefaultException(
                         FiscalCoverageRules.MissingKgFactorMessage(carrierLine.ItemCode ?? "", carrierLine.UnitOfMeasureCode ?? ""));
        if (lineKg <= 0m)
            throw new DefaultException($"A linha da NF {document} não tem quantidade.");
        var lineAmount = PurchaseCoverageRules.LineAmount(carrierLine);
        var amount = decimal.Round(kg * lineAmount / lineKg, 2, MidpointRounding.ToEven);

        // Teto da linha que carrega (o vínculo nascido estornado não ocupa): o gravado + o que já entrou nesta gravação.
        if (state != CoverageDocumentState.Dead)
        {
            var lineKey = carrierLine.Key!.Value;
            var (savedKg, savedAmount) = await PurchaseCoverageLinkRules.UsedAsync(context, lineKey, ct: ct);
            var (stagedKg, stagedAmount) = Staged(lineKey);
            var usedKg = savedKg + stagedKg;
            var remaining = lineAmount - savedAmount - stagedAmount;

            if (usedKg + kg > lineKg + FiscalCoverageRules.QuantityTolerance)
            {
                var (kgText, lineKgText, usedKgText) = (kg.ToString("N3", PtBr), lineKg.ToString("N3", PtBr), usedKg.ToString("N3", PtBr));
                notes.Add(() => logger?.LogWarning(
                    Unconverted + ": {Kg} kg passariam do kg da linha ({LineKg} kg, {UsedKg} kg já cobertos).",
                    document, transaction, kgText, lineKgText, usedKgText));
                notes.Add(() => Tally(KgExceededReason));
                return false;
            }

            if (remaining <= 0m)
            {
                var lineAmountText = lineAmount.ToString("N2", PtBr);
                notes.Add(() => logger?.LogWarning(
                    Unconverted + ": o valor da linha (R$ {LineAmount}) já está todo coberto.",
                    document, transaction, lineAmountText));
                notes.Add(() => Tally(AmountCoveredReason));
                return false;
            }

            // O arredondamento proporcional nunca passa do total da linha: a última leva só o que resta.
            amount = Math.Min(amount, remaining);
        }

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
            MarkConverted(row);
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
                Kind = PurchaseCoverageLinkRules.KindOf(carrierLine.PurchaseInvoice!),
                // System = 0 ESTÁ no índice único da compra ([Side] = 1 AND [Status] <> 2 AND [Origin] = 0): um par repetido
                // (linha, romaneio, contrato) vivo derruba a gravação, que é refeita linha a linha e deixa a repetida no log.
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

        // Pending mantém o firme de hoje até a confirmação; Active recalcula (valor igual não toca), move para o contrato do
        // vínculo ou cria o da parte nova; estornado cancela o solto. A remessa de entrega futura nunca tem firme: nem
        // Pending mantém. Uma chamada por vínculo neste SaveChanges.
        foreach (var link in links.Where(l => l.Status != FiscalCoverageStatus.Pending ||
                     !PurchaseFirmPayableRules.LinkCarriesFirm(carrierLine.PurchaseInvoice!.FutureDeliveryRole, l.Kind,
                         l.StorageTransactionKey is not null)))
            await firmSync.EnqueueCoverageSyncAsync(link, PurchaseCoverageRules.ConversionUser);

        MarkConverted(row);
        return true;
    }

    /// <summary>
    /// Marca a linha antiga como convertida no MESMO SaveChanges do vínculo/plano (revisão final I2). A linha veio sem
    /// rastreio (e pode ter sido marcada numa tentativa que falhou, antes do <c>ChangeTracker.Clear</c>): anexa e marca a
    /// propriedade como alterada explicitamente, para o UPDATE sair mesmo com o valor em memória já preenchido.
    /// </summary>
    private void MarkConverted(PurchaseFiscalReconciliation row)
    {
        var entry = context.PurchaseFiscalReconciliations.Attach(row);
        entry.Property(r => r.ConvertedAt).CurrentValue = DateTime.Now;
        entry.Property(r => r.ConvertedAt).IsModified = true;
    }

    /// <summary>Kg e R$ vivos da linha que esta gravação já enfileirou (vínculos e planos ainda não gravados).</summary>
    private (decimal Kg, decimal Amount) Staged(Guid lineKey)
    {
        var links = context.ChangeTracker.Entries<FiscalCoverageLink>()
            .Where(e => e.State == EntityState.Added && e.Entity.PurchaseInvoiceItemKey == lineKey
                        && e.Entity.Status != FiscalCoverageStatus.Reversed)
            .Select(e => (e.Entity.Quantity, e.Entity.Amount));
        var plans = context.ChangeTracker.Entries<PurchaseCoveragePlan>()
            .Where(e => e.State == EntityState.Added && e.Entity.PurchaseInvoiceItemKey == lineKey)
            .Select(e => (e.Entity.Quantity, e.Entity.Amount));
        var all = links.Concat(plans).ToList();
        return (all.Sum(x => x.Quantity), all.Sum(x => x.Amount));
    }

    /// <summary>
    /// Contrato(s) do vínculo, com o peso do rateio, só entre contratos com volume líquido alocado positivo: o da linha,
    /// se o romaneio está alocado nele; senão o da única alocação; várias → todas, pelo volume; romaneio sem alocação
    /// positiva → o da linha, se houver. Vazio = sem contrato.
    /// </summary>
    private async Task<List<(Guid Key, decimal Weight)>> ContractsAsync(Guid transactionKey, Guid? lineContractKey,
        CancellationToken ct)
    {
        var allocations = await context.PurchaseContractsAllocations.AsNoTracking()
            .Where(a => a.StorageTransactionKey == transactionKey)
            .GroupBy(a => a.PurchaseContractKey)
            .Select(g => new { ContractKey = g.Key, Volume = g.Sum(a => a.Volume) })
            .ToListAsync(ct);
        var positive = allocations.Where(a => a.Volume > 0m).OrderBy(a => a.ContractKey).ToList();

        if (lineContractKey is { } lineContract
            && (positive.Count == 0 || positive.Any(a => a.ContractKey == lineContract)))
            return [(lineContract, 1m)];

        return positive.Select(a => (a.ContractKey, a.Volume)).ToList();
    }
}
