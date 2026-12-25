using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// "Gerar contra-nota" (spec 2026-10-10 §5): a partir da escrituração confirmada da NF-e do produtor, cria a entrada
/// PRÓPRIA Pendente com a mesma natureza e a mesma fotografia fiscal de cada linha — copiada, não recalculada (D5) — e
/// sem Funrural (D7). Quem emite é o "Emitir NF-e" da contra-nota; a escrituração não é alterada.
/// </summary>
public class PurchaseInvoicesCounterNoteCreateService(
    IUnitOfWork db,
    TaxCalculationGate gate,
    PurchaseInvoicesCreateService createService,
    Func<DateTimeOffset>? clock = null,
    TimeZoneInfo? storageZone = null,
    NfeIssuanceGate? issuanceGate = null,
    SapPurchaseInvoiceReader? sapReader = null,
    SapCounterNoteWithholdingSuggestion? withholdingSuggestion = null,
    NfeNumberReservationService? reservation = null,
    IConfiguration? configuration = null)
{
    public const string ProducerNotePostedInSapMessage =
        "Esta nota já está lançada no SAP (nota de entrada {0}): a contra-nota duplicaria a entrada.";

    public const string SapUnitMismatchMessage =
        "Linha {0} ({1}): a unidade {2} da nota do produtor é diferente da unidade de estoque do item no SAP ({3}): a contra-nota não converte unidade.";

    public const string SapBranchOffMessage = "A filial {0} não emite contra-nota de produtor pelo Siagro.";

    private readonly Func<DateTimeOffset> _now = clock ?? NfeIssueInputAssembler.BrasiliaNow;

    // Mesmo fuso em que o OData grava as datas (o do servidor): a emissão o converte de volta para Brasília.
    private readonly TimeZoneInfo _storageZone = storageZone ?? TimeZoneInfo.Local;

    /// <summary>
    /// Com a cobertura de compra ligada (GAC-1226 A1), a criação toma a trava do documento do produtor ANTES de ler o
    /// documento e os planos e a segura até o fim da gravação: sem ela, um plano gravado depois da leitura ficaria órfão na
    /// linha do produtor e uma regravação de kg de um plano em transferência se perderia. Chave desligada ou STANDALONE:
    /// nada de trava, tudo como antes. A trava não é reentrante: nada dentro desta criação toma a do produtor.
    /// </summary>
    public async Task<PurchaseInvoice> ExecuteAsync(Guid producerInvoiceKey, string userName)
    {
        await using var documentLock = await LockProducerAsync(producerInvoiceKey);
        return await CreateAsync(producerInvoiceKey, userName);
    }

    private async Task<IAsyncDisposable> LockProducerAsync(Guid producerInvoiceKey)
    {
        if (await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is null)
            return NoLock.Instance;

        // Revisão final: chave ligada sem a trava registrada não pode seguir sem trava em silêncio.
        return await FiscalCoverageManualGuard.LockAsync(reservation ?? throw new InvalidOperationException(
            "Cobertura de compra ligada sem a trava de emissão (NfeNumberReservationService): erro de montagem."), producerInvoiceKey);
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task<PurchaseInvoice> CreateAsync(Guid producerInvoiceKey, string userName)
    {
        var producer = await db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items)
                           .FirstOrDefaultAsync(i => i.Key == producerInvoiceKey)
                       ?? throw new NotFoundException("Documento de entrada não encontrado.");

        // TODA a validação antes de qualquer escrita.
        var sap = issuanceGate?.IsSapB1 == true;
        if (sap)
        {
            if (!await issuanceGate!.IsActiveAsync(producer.BranchCode) || !await IssuesCounterNoteAsync(producer.BranchCode))
                throw new DefaultException(string.Format(SapBranchOffMessage, producer.BranchCode));
        }
        else if (!await gate.IsActiveAsync(producer.BranchCode))
            throw new DefaultException($"A filial {producer.BranchCode} não emite NF-e pelo Siagro.");

        if (producer.IssuerType != DocumentIssuerType.ThirdParty || producer.InvoiceType != PurchaseInvoiceType.Normal ||
            producer.InvoiceStatus != InvoiceStatus.Confirmed || producer.TaxDocumentKind != TaxDocumentKind.Nfe ||
            producer.ChaveNFe is not { Length: 44 } key || !key.All(char.IsAsciiDigit))
            throw new DefaultException(
                "A contra-nota parte da escrituração de uma NF-e de produtor: documento de terceiro, Normal, confirmado e com a chave de 44 dígitos.");

        if (sap)
        {
            // Lançada no SAP, a contra-nota duplicaria a entrada.
            if (producer.SapDocEntry is { } docEntry)
                throw new DefaultException(string.Format(ProducerNotePostedInSapMessage, producer.SapDocNum ?? docEntry));

            // Sem restrição por utilização nem CFOP em SAPB1 (spec §6.2): só a linha sem natureza continua recusada.
            if (NfeItemNumbering.Ordered(producer.Items).FirstOrDefault(l => l.UsageCode is null) is { } noUsage)
                throw new DefaultException($"O item {noUsage.ItemCode} da escrituração está sem natureza de operação.");

            EnsureProducerUnits(producer);
            await EnsureSapUnitsAsync(producer);
        }
        else
        {
            await EnsureUsagesAllowAsync(producer);
            EnsureProducerUnits(producer);
        }

        if (await PurchaseInvoiceCounterNote.FindValidAsync(db.Context, producer.Key) is { } existing)
            throw new DefaultException($"A escrituração já tem a contra-nota {existing.InvoiceNumber}.");

        // Nota do produtor confirmada antes do deploy (ou com a filial desligada) fica sem SapDocEntry mesmo quando o Fiscal
        // já digitou a contra-nota (ou uma nota avulsa) no SAP com a chave dela: a contra-nota duplicaria a entrada.
        if (sap)
            await SapCounterNoteIssueService.EnsureNoLiveNoteWithProducerKeyAsync(
                sapReader ?? throw new InvalidOperationException("Leitor do SAP não registrado."), producer.CardCode,
                producer.ChaveNFe);

        var today = TimeZoneInfo.ConvertTime(_now(), _storageZone).DateTime;

        var note = new PurchaseInvoice
        {
            Key = Guid.NewGuid(),
            BranchCode = producer.BranchCode,
            CardCode = producer.CardCode,
            CardName = producer.CardName,
            IssuerType = DocumentIssuerType.Own,
            InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe,
            IssueDate = today,
            PostingDate = today,
            ProducerInvoiceKey = producer.Key,
            PaymentConditionCode = producer.PaymentConditionCode,
            // Transporte, pesos e volume copiados e editáveis enquanto Pendente (a importação do XML não lê os pesos).
            NetWeight = producer.NetWeight,
            GrossWeight = producer.GrossWeight,
            TruckCode = producer.TruckCode,
            TruckingCompanyCode = producer.TruckingCompanyCode,
            TruckingCompanyName = producer.TruckingCompanyName,
            FreightTerms = producer.FreightTerms,
            VolumeQuantity = producer.VolumeQuantity,
            VolumeSpecies = producer.VolumeSpecies,
            VolumeBrand = producer.VolumeBrand,
            VolumeNumbering = producer.VolumeNumbering,
            Comments = $"Contra-nota da NF-e {NumberText(producer.TaxDocumentNumber)} série {producer.TaxDocumentSeries} do produtor.",
        };

        foreach (var bought in NfeItemNumbering.Ordered(producer.Items))
        {
            var line = new PurchaseInvoiceItem
            {
                Key = Guid.NewGuid(),
                ItemCode = bought.ItemCode,
                ItemName = bought.ItemName,
                UnitOfMeasureCode = bought.UnitOfMeasureCode,
                Quantity = bought.Quantity,
                UnitPrice = bought.UnitPrice,
                PurchaseContractKey = bought.PurchaseContractKey,
                FreightValue = bought.FreightValue,
                InsuranceValue = bought.InsuranceValue,
                DiscountValue = bought.DiscountValue,
                OtherExpensesValue = bought.OtherExpensesValue,
                ProducerInvoiceItemKey = bought.Key,
            };

            TaxSnapshot.Copy(bought, line);
            note.AddItem(line);
        }

        // A contra-nota não tem Funrural (D7): o TaxSnapshot.Copy não copia os campos de Funrural e o motor de impostos
        // pula a contra-nota (IsActiveForAsync), então nada é recalculado. O create só dá o número interno e grava tudo
        // num SaveChanges só.
        if (sap && withholdingSuggestion is not null)
            note.SapWithholdingCodes = await withholdingSuggestion.SuggestAsync(producer.CardCode);

        // Planos de cobertura da NF do produtor (GAC-1226 A1 §7.5): viram vínculos Pending da contra-nota e somem, no MESMO
        // SaveChanges que insere o documento (o primeiro do create). Decide pelo dado: sem plano, nada muda. Se a criação
        // falhar, o enfileirado é desfeito para nenhuma gravação posterior do contexto apagar plano sem criar a contra-nota.
        // Revisão final I1: cada plano é revalidado como vínculo na linha da contranota; plano que não cabe recusa a criação.
        var transferred = await PurchaseCoveragePlanTransfer.EnqueueAsync(db.Context, producer, note.Items.ToList(), userName,
            await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration));
        try
        {
            await createService.ExecuteAsync(note, userName, counterNote: true);
        }
        catch
        {
            PurchaseCoveragePlanTransfer.Discard(db.Context, transferred);
            throw;
        }

        return note;
    }

    private Task<bool> IssuesCounterNoteAsync(string? branchCode) =>
        db.Context.Branchs.AsNoTracking().AnyAsync(b => b.Code == branchCode && b.IssuesProducerCounterNote);

    /// <summary>Unidade da linha = unidade de estoque do item no SAP (sem caixa, aparada); item ausente ou sem unidade = diferente.</summary>
    private async Task EnsureSapUnitsAsync(PurchaseInvoice producer)
    {
        var ordered = NfeItemNumbering.Ordered(producer.Items);
        IReadOnlyDictionary<string, string?> uoms;
        try
        {
            uoms = await (sapReader ?? throw new InvalidOperationException("Leitor do SAP não registrado."))
                .InventoryUomsAsync(ordered.Select(l => (l.ItemCode ?? string.Empty).Trim()).Distinct().ToList());
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            throw new DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var itemCode = (ordered[i].ItemCode ?? string.Empty).Trim();
            var lineUom = ordered[i].UnitOfMeasureCode?.Trim() ?? string.Empty;
            uoms.TryGetValue(itemCode, out var sapUom);
            var stockUom = sapUom?.Trim() ?? string.Empty;
            if (stockUom.Length == 0 || !string.Equals(lineUom, stockUom, StringComparison.OrdinalIgnoreCase))
                throw new DefaultException(string.Format(SapUnitMismatchMessage, i + 1, itemCode,
                    lineUom.Length == 0 ? "não cadastrada" : lineUom, stockUom.Length == 0 ? "não cadastrada" : stockUom));
        }
    }

    private async Task EnsureUsagesAllowAsync(PurchaseInvoice producer)
    {
        foreach (var line in NfeItemNumbering.Ordered(producer.Items))
        {
            if (line.UsageCode is not { } code)
                throw new DefaultException($"O item {line.ItemCode} da escrituração está sem natureza de operação.");

            var usage = await db.Context.Usages.AsNoTracking().FirstOrDefaultAsync(u => u.Code == code);

            if (usage is null || !usage.AllowsCounterNote)
                throw new DefaultException(
                    $"A natureza {usage?.Name ?? code.ToString(CultureInfo.InvariantCulture)} do item {line.ItemCode} não permite contra-nota.");

            if (string.IsNullOrWhiteSpace(line.Cfop))
                throw new DefaultException($"O item {line.ItemCode} da escrituração está sem os tributos calculados.");
        }
    }

    /// <summary>B7: a contra-nota copia a unidade da escrituração e trava a linha; sem unidade, recusa antes de criar.</summary>
    private static void EnsureProducerUnits(PurchaseInvoice producer)
    {
        var ordered = NfeItemNumbering.Ordered(producer.Items);

        for (var i = 0; i < ordered.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(ordered[i].UnitOfMeasureCode))
                throw new DefaultException(
                    $"A linha {i + 1} ({ordered[i].ItemCode}) da nota do produtor está sem unidade de medida: corrija a nota do produtor antes de gerar a contra-nota.");
        }
    }

    private static string? NumberText(string? number) =>
        long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value.ToString(CultureInfo.InvariantCulture)
            : number;
}
