using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Emite um documento de ajuste fiscal de venda (GAC-1226 parte A, spec §5.1, §6 e §9): o complemento
/// (<see cref="SalesInvoiceType.Complement"/>) ou a devolução fiscal própria (<see cref="SalesInvoiceType.FiscalReturn"/>),
/// sempre citando uma NF de venda e uma linha dela. "Emitir" = criar, confirmar, ratear e gerar o esboço no SAP, numa
/// transação só, no padrão do faturamento da carga (<c>ShipmentBillingCreateSalesInvoiceService</c>): uma recusa do SAP,
/// do rateio ou do commit não deixa documento, linha, vínculo nem título, e o esboço já criado é apagado no SAP.
/// <para>
/// Ordem da transação: criar (<see cref="CommitMode.Deferred"/>) → gravar → confirmar (Deferred; sem esboço lá) → ratear
/// (<see cref="FiscalAdjustmentLinksService"/> em Deferred, que lê o documento já gravado nesta transação) → gravar →
/// esboço no SAP → commit. O esboço vem por último: só o que o SAP aceitou chega ao commit, e entre a resposta do SAP e o
/// commit só há a gravação do esboço no documento.
/// </para>
/// <para>
/// Trava: este serviço NÃO toma a trava de emissão do documento (ela não é reentrante, e o rateio a toma para o documento
/// novo e para os documentos das entregas — inclusive a NF citada, quando ela é uma das entregas). O documento novo só
/// existe dentro desta transação; ninguém mais o vê até o commit. A devolução fiscal toma, logo depois do Begin, a trava
/// da linha da NF citada (<see cref="IFiscalAdjustmentLineLock"/>, <c>UPDLOCK</c> até o commit) e confere o teto de novo
/// depois dela: duas emissões sobre a mesma linha se enfileiram e a segunda enxerga a primeira.
/// </para>
/// </summary>
public class FiscalAdjustmentsCreateService(
    IUnitOfWork db,
    IConfiguration configuration,
    SalesInvoicesCreateService create,
    SalesInvoicesConfirmService confirm,
    FiscalAdjustmentLinksService links,
    IUsage usages,
    ISalesInvoiceErpDraft erpDraft,
    NfeIssuanceGate issuanceGate,
    TimeProvider clock,
    ILogger<FiscalAdjustmentsCreateService> logger,
    IFiscalAdjustmentLineLock? lineLock = null)
{
    private readonly IFiscalAdjustmentLineLock _lineLock = lineLock ?? new SqlServerFiscalAdjustmentLineLock(db.Context);

    private const int SettingsKey = 1;
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public const string DisabledMessage = "Os ajustes fiscais não estão ligados.";
    public const string LineRequiredMessage = "Informe a linha da NF.";
    public const string PaymentConditionRequiredMessage = "Informe a condição de pagamento.";
    public const string DraftMissingMessage = "O esboço do ajuste fiscal não foi criado no SAP: ajuste fiscal não emitido.";
    public const string ForbiddenMessage = "Você não tem permissão para ajustes fiscais.";
    public const string AmountScaleMessage = "Informe o valor com até 2 casas decimais.";
    public const string QuantityScaleMessage = "Informe a quantidade com até 3 casas decimais.";

    /// <summary>
    /// M3 da revisão final: <see cref="SalesInvoice.TaxPayerComments"/> é VARCHAR(5000), o limite do infCpl da NF-e. O texto
    /// também vai inteiro para o ClosingRemarks do esboço, e o código não conhece limite do SAP para ele: vale o da coluna.
    /// Passar disso estourava no SaveChanges, depois do esboço já criado no SAP.
    /// </summary>
    public const int TaxPayerCommentsMaxLength = 5000;

    /// <param name="canManage">
    /// Quem chama tem FISCAL_ADJUSTMENT_MANAGE ou ADMIN (o mesmo teste da lista). Sem ele (I2 da revisão final), só pela
    /// carga e só rateando entregas DESTA carga: a tela avulsa, que rateia qualquer entrega do cliente, é da permissão.
    /// </param>
    public async Task<Guid> ExecuteAsync(FiscalAdjustmentCreateRequest request, string userName, bool canManage = true)
    {
        // Regra 1: SAPB1, cobertura ligada e "Ajustes fiscais" ligado. A chave só barra CRIAR (§9).
        await EnsureEnabledAsync();

        // Regra 2.
        if (!request.Type.IsFiscalOnly())
            throw new DefaultException("O ajuste fiscal é complemento ou devolução fiscal.");

        var fiscalReturn = request.Type == SalesInvoiceType.FiscalReturn;

        // M3: o texto cabe na coluna (e no esboço), conferido antes de qualquer gravação e do esboço no SAP.
        if (request.TaxPayerComments?.Trim() is { Length: > TaxPayerCommentsMaxLength })
            throw new DefaultException(
                $"O texto fiscal passa de {TaxPayerCommentsMaxLength.ToString("N0", PtBr)} caracteres.");

        // Regra 3: a NF citada.
        var origin = await db.Context.SalesInvoices.AsNoTracking()
                         .Include(i => i.Items)
                         .FirstOrDefaultAsync(i => i.Key == request.OriginInvoiceKey)
                     ?? throw new NotFoundException("NF citada não encontrada.");
        var number = NoteNumber(origin);
        EnsureCitedNote(origin, number, fiscalReturn);

        // Regra 4: a linha de origem.
        var originLine = OriginLine(origin, request.OriginItemKey, number);

        // Regra 5: a carga, quando vem, é a da NF citada.
        if (request.ShipmentLoadKey is { } loadKey && loadKey != origin.ShipmentLoadKey)
            throw new DefaultException($"A NF {number} não é desta carga.");

        // I2: rateio pedido — sem entrega repetida e, sem a permissão, só entregas da carga.
        await EnsureAllocationsAsync(request, canManage);

        // Regras 6 a 8: o documento montado.
        var invoice = fiscalReturn
            ? await FiscalReturnAsync(request, origin, originLine, number)
            : await ComplementAsync(request, origin, originLine, number);

        // O documento só nasce com esboço no SAP: a filial precisa emitir NF-e pelo Siagro (o mesmo portão do esboço).
        // Antes da transação: sem ele a confirmação gravaria um documento sem nota, que não se edita nem se estorna.
        if (!await issuanceGate.IsActiveForDocumentAsync(invoice.BranchCode, invoice.ShipmentLoadKey, invoice.InvoiceType,
                invoice.TaxDocumentKind, fiscalReturn))
            throw new DefaultException($"A filial {invoice.BranchCode} não emite NF-e pelo Siagro: ajuste fiscal não emitido.");

        var draftCreated = false;
        try
        {
            await db.BeginTransactionAsync();

            // D-B (dois "Emitir" ao mesmo tempo): o teto da devolução lido antes da transação não serializa — as duas
            // requisições liam o mesmo restante e passavam. Trava a linha da NF citada AQUI, antes de qualquer gravação,
            // e relê o restante depois dela: a segunda espera o commit da primeira e enxerga a devolução dela.
            if (fiscalReturn)
            {
                await _lineLock.LockAsync(originLine.Key!.Value);
                await EnsureWithinOriginLineAsync(originLine, invoice.Items.Single().Quantity);
            }

            await create.ExecuteAsync(invoice, userName, CommitMode.Deferred, nfeReturn: fiscalReturn, fiscalAdjustment: true);
            await db.SaveChangesAsync();

            // Confirmação sem efeito físico (ramo só fiscal da confirmação). Em Deferred ela não cria o esboço: é daqui.
            await confirm.ExecuteAsync(invoice.Key, userName, CommitMode.Deferred);

            // Rateio na mesma transação. Deferred: o serviço lê o documento e a linha já gravados acima (AsNoTracking,
            // na transação deste contexto), toma e solta a trava antes desta gravação, e não grava nada sozinho.
            if (request.Allocations.Count > 0)
            {
                await links.AddAsync(invoice.Key, request.Allocations, userName, CommitMode.Deferred);
                await db.SaveChangesAsync();
            }

            // Por último, imediatamente antes do commit: a recusa do SAP desfaz tudo.
            draftCreated = true;
            await erpDraft.CreateAsync(invoice, userName);

            // Defesa: o serviço do esboço sai sem criar nada quando o documento está fora do escopo dele (portão,
            // nota informada). Sem esboço não há como transmitir: desfaz tudo.
            if (invoice.SapDraftEntry is null)
                throw new DefaultException(DraftMissingMessage);

            await db.CommitAsync();
        }
        catch (Exception e)
        {
            // Antes do rollback: esboço criado e transação que falhou depois dele (ex.: no commit) — apaga-o no SAP.
            // Melhor esforço, nunca lança; o que sobrar fica para a limpeza de órfãos.
            if (draftCreated) await erpDraft.CompensateAsync(invoice, userName);
            await db.RollbackAsync();
            if (e is DefaultException)
                logger.LogWarning("Ajuste fiscal não emitido para a NF {Number}: {Message}", number, e.Message);
            else
                logger.LogError(e, "Ajuste fiscal não emitido para a NF {Number}: {Message}", number, e.Message);

            // Conflito com outra transação que ainda escape da trava — concorrência otimista (o título firme da NF citada,
            // compensado por outra operação) ou vítima de impasse 1205 (a trava da linha contra a confirmação de uma
            // devolução física da mesma NF): o esboço já foi apagado e a transação desfeita acima (o rollback da
            // transação zumbi do 1205 não lança: conferido no SQL Server); é recusa de negócio, não 500 sem mensagem.
            if (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
                throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
            throw;
        }

        return invoice.Key;
    }

    /// <summary>
    /// A mesma entrega e contrato duas vezes no pedido é recusada (o rateio de antes somava calado). Sem a permissão de
    /// ajustes fiscais, toda entrega rateada precisa ser da carga informada (a carga gravada na NF da entrega, a mesma que
    /// o vínculo grava): o caminho da carga não pede permissão, então não pode alcançar entregas de outras cargas.
    /// Antes da transação e de qualquer conversa com o SAP.
    /// </summary>
    private async Task EnsureAllocationsAsync(FiscalAdjustmentCreateRequest request, bool canManage)
    {
        var repeated = request.Allocations
            .GroupBy(a => (a.DeliveryItemKey, a.SalesContractKey))
            .FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null)
        {
            var delivery = await db.Context.SalesInvoicesItems.AsNoTracking()
                .Where(i => i.Key == repeated.Key.DeliveryItemKey)
                .Select(i => new { i.SalesInvoice!.TaxDocumentNumber, i.SalesInvoice.InvoiceNumber })
                .FirstOrDefaultAsync();
            var name = delivery is null
                ? repeated.Key.DeliveryItemKey.ToString()
                : string.IsNullOrWhiteSpace(delivery.TaxDocumentNumber) ? delivery.InvoiceNumber : delivery.TaxDocumentNumber;
            throw new DefaultException($"A entrega {name} aparece mais de uma vez no rateio.");
        }

        if (canManage)
            return;

        if (request.ShipmentLoadKey is not { } loadKey)
            throw new ForbiddenException(ForbiddenMessage);

        var keys = request.Allocations.Select(a => (Guid?)a.DeliveryItemKey).Distinct().ToList();
        if (keys.Count == 0)
            return;
        var loads = await db.Context.SalesInvoicesItems.AsNoTracking()
            .Where(i => keys.Contains(i.Key))
            .Select(i => i.SalesInvoice!.ShipmentLoadKey)
            .ToListAsync();
        // Entrega que não existe também é recusada: sem a permissão, nada fora da carga é lido nem respondido.
        if (loads.Count != keys.Count || loads.Any(l => l != loadKey))
            throw new ForbiddenException(ForbiddenMessage);
    }

    private async Task EnsureEnabledAsync()
    {
        if (await FiscalCoverageManualGuard.TrySettingsAsync(db.Context, configuration) is null)
            throw new DefaultException(DisabledMessage);

        var enabled = await db.Context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => s.FiscalAdjustmentsEnabled)
            .FirstOrDefaultAsync();
        if (!enabled)
            throw new DefaultException(DisabledMessage);
    }

    private static void EnsureCitedNote(SalesInvoice origin, string number, bool fiscalReturn)
    {
        if (origin.InvoiceType != SalesInvoiceType.Normal)
            throw new DefaultException($"A NF {number} não é uma nota de venda normal.");

        // Viva: o que a cobertura não mata. Antes do início da cobertura (None) ainda vale como NF citada.
        var (state, reason) = FiscalCoverageRules.StateOf(origin, DateTime.MinValue);
        if (state == CoverageDocumentState.Dead)
            throw new DefaultException(reason == FiscalCoverageRules.ConfirmationReversedReason
                ? $"A NF {number} não está confirmada."
                : $"A NF {number} está cancelada ou com a confirmação estornada.");

        if (fiscalReturn && (origin.SapDraftEntry is null || origin.SapDocEntry is null))
            throw new DefaultException(
                $"A NF {number} não foi emitida pelo Siagro: a devolução fiscal própria precisa de nota emitida por ele.");

        if (origin.SapDocEntry is null)
            throw new DefaultException($"A NF {number} não tem nota no SAP.");
    }

    private static SalesInvoiceItem OriginLine(SalesInvoice origin, Guid? originItemKey, string number)
    {
        if (originItemKey is { } key)
            return origin.Items.FirstOrDefault(i => i.Key == key)
                   ?? throw new DefaultException($"A linha informada não é da NF {number}.");

        return origin.Items.Count == 1 ? origin.Items.Single() : throw new DefaultException(LineRequiredMessage);
    }

    /// <summary>Regra 6: utilização escolhida (existente no SAP), valor, quantidade (zero = só de valor) e condição.</summary>
    private async Task<SalesInvoice> ComplementAsync(FiscalAdjustmentCreateRequest request, SalesInvoice origin,
        SalesInvoiceItem originLine, string number)
    {
        if (request.UsageCode is not { } usageCode)
            throw new DefaultException("Informe a utilização do complemento.");
        if (await usages.GetByIdAsync(usageCode) is null)
            throw new DefaultException($"A utilização {usageCode} não existe no SAP.");

        // M5: nada de arredondar em silêncio — o documento sairia com outro valor/quantidade do que foi pedido.
        var amount = Scaled(request.Amount, 2, AmountScaleMessage);
        var quantity = Scaled(request.Quantity, 3, QuantityScaleMessage);
        if (amount <= 0m)
            throw new DefaultException("Informe o valor do complemento.");
        if (quantity < 0m)
            throw new DefaultException("A quantidade do complemento não pode ser negativa.");

        var paymentCondition = request.PaymentConditionCode ?? origin.PaymentConditionCode
                               ?? throw new DefaultException(PaymentConditionRequiredMessage);

        var valueOnly = quantity == 0m;
        var line = NewLine(originLine, valueOnly ? 1m : quantity, valueOnly ? amount : UnitPrice(amount, quantity), usageCode);
        line.ValueOnly = valueOnly;

        var invoice = NewDocument(request, origin, SalesInvoiceType.Complement,
            $"COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº {number}");
        invoice.PaymentConditionCode = paymentCondition;
        invoice.AddItem(line);
        return invoice;
    }

    /// <summary>O valor com no máximo <paramref name="decimals"/> casas; zeros à direita além delas não contam.</summary>
    private static decimal Scaled(decimal value, int decimals, string message) =>
        decimal.Round(value, decimals) == value ? value : throw new DefaultException(message);

    /// <summary>Casas do preço unitário no SAP (conferido na base real do cliente, 23/12/2026).</summary>
    private const int SapPriceDecimals = 6;

    /// <summary>
    /// Preço = valor ÷ quantidade, nas 6 casas que o SAP guarda (follow-up 3, decisão do usuário sobre o I4/D-C). Antes eram
    /// as 8 da coluna, e o SAP refazia o total com 6: R$ 1.000,00 em 30.000 kg virava 0,033333 × 30.000 = R$ 999,99 na nota,
    /// enquanto o documento e o título ficavam em R$ 1.000,00 (passava pela tolerância do esboço). Agora, se quantidade ×
    /// preço de 6 casas não reproduz o valor pedido, recusa já na montagem — antes de numerar e de chamar o SAP —: nota e
    /// título saem sempre pelo mesmo valor. O complemento só de valor não passa por aqui.
    /// <para>
    /// Follow-up 3b: o produto que termina em meio centavo (1.500,04 / 15.000 → 0,100003 → 1.500,045) dá um valor meio para o
    /// par e outro meio para longe do zero, e como o SAP arredonda esse empate não foi conferido. Só fecha quando os DOIS
    /// arredondamentos dão o valor pedido; a mensagem mostra o que não é o pedido. O <c>Total</c> do documento não muda.
    /// </para>
    /// </summary>
    private static decimal UnitPrice(decimal amount, decimal quantity)
    {
        var price = decimal.Round(amount / quantity, SapPriceDecimals, MidpointRounding.ToEven);
        var product = quantity * price;
        var toEven = decimal.Round(product, 2, MidpointRounding.ToEven);
        var awayFromZero = decimal.Round(product, 2, MidpointRounding.AwayFromZero);
        if (toEven != amount || awayFromZero != amount)
        {
            var total = toEven != amount ? toEven : awayFromZero;
            throw new DefaultException(
                $"O valor R$ {amount.ToString("N2", PtBr)} não fecha com a quantidade {quantity.ToString("N3", PtBr)}: " +
                $"com preço de 6 casas a nota sairia por R$ {total.ToString("N2", PtBr)}. " +
                "Ajuste o valor ou emita um complemento só de valor.");
        }

        return price;
    }

    /// <summary>Regra 7: quantidade até o que resta da linha; preço e utilização da linha; o valor do pedido não vale.</summary>
    private async Task<SalesInvoice> FiscalReturnAsync(FiscalAdjustmentCreateRequest request, SalesInvoice origin,
        SalesInvoiceItem originLine, string number)
    {
        var quantity = Scaled(request.Quantity, 3, QuantityScaleMessage);
        if (quantity <= 0m)
            throw new DefaultException("Informe a quantidade a devolver.");

        // Recusa cedo, sem abrir transação; a conferência que vale é a de dentro da transação, depois da trava.
        await EnsureWithinOriginLineAsync(originLine, quantity);

        var invoice = NewDocument(request, origin, SalesInvoiceType.FiscalReturn,
            $"DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº {number}");

        // Peso da própria devolução, em kg: sem ele o SAP herda na nota de crédito o peso da venda inteira
        // (SapSalesReturnDraftBuilder.BuildBased). Sem fator de kg, fica zero; o rateio recusa depois, se houver.
        var itemComplement = await db.Context.ItemComplements.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ItemCode == originLine.ItemCode);
        if (PurchaseFiscalReconciliationRules.KgFactor(originLine.UnitOfMeasureCode, itemComplement) is { } factor)
            invoice.GrossWeight = invoice.NetWeight = decimal.Round(quantity * factor, 3, MidpointRounding.ToEven);

        invoice.AddItem(NewLine(originLine, quantity, originLine.UnitPrice, originLine.UsageCode));
        return invoice;
    }

    /// <summary>
    /// Teto: a linha menos as devoluções não canceladas dela, físicas e fiscais. Dentro da transação de emissão, só depois
    /// da trava da linha (<see cref="IFiscalAdjustmentLineLock"/>); fora dela, é só a recusa antecipada.
    /// </summary>
    private async Task EnsureWithinOriginLineAsync(SalesInvoiceItem originLine, decimal quantity)
    {
        var returned = await db.Context.SalesInvoicesItems.AsNoTracking()
            .Where(x => x.SalesInvoiceItemOriginKey == originLine.Key)
            // O mesmo "viva" da guarda da devolução física (I1): os dois tetos da linha não divergem.
            .Where(PhysicalReturnFiscalGuard.IsLiveReturn)
            .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
        var remaining = Math.Max(0m, originLine.Quantity - returned);
        if (quantity > remaining + FiscalCoverageRules.QuantityTolerance)
            throw new DefaultException(
                $"A devolução passa do que resta da NF: {remaining.ToString("N3", PtBr)} {originLine.UnitOfMeasureCode}.");
    }

    /// <summary>Regra 8: cabeçalho tirado da NF citada; hoje em Brasília; NF-e; texto informado ou o padrão.</summary>
    private SalesInvoice NewDocument(FiscalAdjustmentCreateRequest request, SalesInvoice origin, SalesInvoiceType type,
        string defaultText) => new()
    {
        Key = Guid.NewGuid(),
        InvoiceType = type,
        CardCode = origin.CardCode,
        CardName = origin.CardName,
        BranchCode = origin.BranchCode,
        SalesInvoiceOriginKey = origin.Key,
        ShipmentLoadKey = request.ShipmentLoadKey,
        InvoiceDate = SapSalesInvoiceIssueService.BrasiliaToday(clock).ToDateTime(TimeOnly.MinValue),
        TaxDocumentKind = TaxDocumentKind.Nfe,
        InvoiceStatus = InvoiceStatus.Pending,
        TaxPayerComments = string.IsNullOrWhiteSpace(request.TaxPayerComments) ? defaultText : request.TaxPayerComments.Trim(),
    };

    private static SalesInvoiceItem NewLine(SalesInvoiceItem originLine, decimal quantity, decimal unitPrice, int? usageCode) => new()
    {
        Key = Guid.NewGuid(),
        ItemCode = originLine.ItemCode,
        ItemName = originLine.ItemName,
        UnitOfMeasureCode = originLine.UnitOfMeasureCode,
        Quantity = quantity,
        UnitPrice = unitPrice,
        UsageCode = usageCode,
        SalesInvoiceItemOriginKey = originLine.Key,
        SalesContractKey = null,
    };

    /// <summary>A NF pelo número fiscal; sem ele, o número do documento.</summary>
    private static string NoteNumber(SalesInvoice invoice) =>
        string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) ? invoice.InvoiceNumber ?? string.Empty : invoice.TaxDocumentNumber;
}
