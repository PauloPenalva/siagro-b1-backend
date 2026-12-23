using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesInvoices.Factories;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;
using SiagroB1.Application.Services.Nfe;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>Um documento de saída a devolver, e quanto dele.</summary>
public sealed record RefusalLine(Guid SalesInvoiceKey, decimal Quantity);

public sealed record RefusalRequest(
    Guid ShipmentLoadKey,
    IReadOnlyList<RefusalLine> Lines,
    RefusalDestination Destination,
    string? DestinationWarehouseCode,
    string Reason,
    TransitLossReason? TransitLossReason = null);

/// <summary>
/// Resultado da recusa. <c>RefusalKey</c> só quando as devoluções nasceram marcadas para nota (filial que emite pelo
/// fluxo do Siagro, <see cref="RefusalTaxDocumentRule"/>): a recusa gravada, já concluída.
/// </summary>
public sealed record RefusalResult(ShipmentLoad Load, Guid? RefusalKey);

/// <summary>
/// Recusa/devolução de uma carga já faturada: devolve os documentos escolhidos (total ou
/// parcialmente) e, conforme o destino, deixa a carga pronta para refaturamento ou devolve a
/// mercadoria a um armazém.
/// </summary>
/// <remarks>
/// <b>Os quatro destinos e o que os separa</b> (os efeitos físicos de Warehouse, Transshipment e TransitLoss são
/// aplicados por <see cref="ShipmentLoadRefusalEffectsService"/>):
/// <list type="bullet">
/// <item><c>Rebilling</c> — o caminhão segue viagem. As devoluções confirmadas devolvem o saldo
/// da carga e ela reaparece no Faturamento de Expedição. Nada muda no físico: os romaneios
/// continuam montados e o armazém de origem segue debitado.</item>
/// <item><c>Warehouse</c> — a mercadoria é descarregada. Além das devoluções, nasce um romaneio
/// <see cref="StorageTransactionType.SalesShipmentReturn"/> confirmado no armazém escolhido, que
/// credita o saldo dele (é o mesmo tipo que <c>GetWarehouseBalanceAsync</c> já somava) e retira
/// o volume da carga pelo terceiro termo do saldo.</item>
/// <item><c>Transshipment</c> (GAC-1181) — a mercadoria segue para um armazém parceiro para
/// padronização antes de seguir viagem. Além das devoluções, abre uma linha de
/// <see cref="ShipmentLoadTransshipment"/> com o volume recusado — o quarto termo do saldo — e a
/// carga NÃO se encerra: <see cref="ShipmentLoadsRecalculateInvoicedService"/> a resolve como
/// <see cref="ShipmentLoadStatus.InTransshipment"/> enquanto o transbordo estiver aberto. Quem
/// credita o armazém é o <c>ShipmentLoadsTransshipmentRegisterEntryService</c> (Task 5), depois,
/// quando o caminhão for pesado lá — aqui NÃO nasce romaneio 12 nem liberação
/// <c>SalesReturn</c>.</item>
/// <item><c>TransitLoss</c> (GAC-1213) — a mercadoria se perdeu no caminho (avaria, sinistro,
/// roubo). Além das devoluções, nasce um romaneio <see cref="StorageTransactionType.TransitLoss"/>
/// confirmado, fora de todo saldo, que retira o volume da carga pelo quinto termo; a carga fecha
/// em <see cref="ShipmentLoadStatus.TransitLoss"/>. Sem armazém de destino, sem liberação, e a
/// perna de compra segue entregue.</item>
/// </list>
/// <para>
/// <b>Tudo numa transação só, e por isso todos os serviços internos são chamados em
/// <see cref="CommitMode.Deferred"/>.</b> <c>UnitOfWork.CommitAsync</c> comita e zera a
/// transação INCONDICIONALMENTE: um único serviço interno em <c>Auto</c> comitaria a transação
/// daqui no meio da operação, e o resto — a entrada no armazém, o recálculo, os movimentos —
/// rodaria desprotegido, com o commit final estourando NRE. A falha desse jeito é a pior
/// possível: devoluções confirmadas, entrada no armazém faltando, e a carga reaberta para
/// faturamento com a mercadoria fisicamente fora.
/// </para>
/// <para>
/// <b>Uma entrada de armazém por RECUSA, não por documento:</b> a recusa é um evento físico —
/// o caminhão voltou com N kg ao armazém X. A rastreabilidade por documento vive nas próprias
/// devoluções, nos movimentos e no <c>Comments</c> do romaneio.
/// </para>
/// </remarks>
public class ShipmentLoadsRefuseService(
    IUnitOfWork db,
    SalesInvoicesCreateService createService,
    SalesInvoicesConfirmService confirmService,
    ShipmentLoadRefusalEffectsService effects,
    ShipmentLoadsMovementLogService movementLog,
    IWarehouseService warehouseService,
    ILogger<ShipmentLoadsRefuseService> logger,
    RefusalTaxDocumentRule? taxDocumentRule = null,
    SalesInvoiceNfeReturnBuilder? nfeReturnBuilder = null,
    ISalesInvoiceErpDraft? erpDraft = null,
    PhysicalReturnFiscalGuard? fiscalReturnGuard = null)
{
    private const decimal Tolerance = 0.001m;

    public async Task<RefusalResult> ExecuteAsync(RefusalRequest request, string userName)
    {
        var load = await db.Context.ShipmentLoads
                       .FirstOrDefaultAsync(x => x.Key == request.ShipmentLoadKey) ??
                   throw new NotFoundException($"Shipment load not found key {request.ShipmentLoadKey}");

        // TODA a validação antes de qualquer escrita: uma recusa recusada não pode deixar
        // efeito no banco, nem meia devolução criada.
        Validate(load, request, await ShipmentLoadCompletionRules.IsCompletedByTransferAsync(db.Context, load));

        if (request.Destination == RefusalDestination.Transshipment)
        {
            // GAC-1181: a MESMA invariante que ShipmentLoadsTransshipmentStartService usa para
            // abrir um transbordo (Task 4) — reaproveitada aqui, e não reimplementada, porque
            // HasOpenTransshipmentAsync só enxerga o ÚLTIMO por Sequence: um segundo transbordo
            // aberto tornaria o mais antigo invisível para o saldo/situação da carga, em
            // silêncio. Alcançável por aqui pela recusa PARCIAL repetida.
            ShipmentLoadTransshipmentRules.EnsureLoadAcceptsTransshipment(load);
            await ShipmentLoadTransshipmentRules.EnsureIsLastAsync(db.Context, load);
        }

        var warehouse = await ResolveWarehouseAsync(request);
        var lines = await ResolveLinesAsync(load, request);

        // GAC-1226 fatia 2 (spec 2026-11-30 §6.2): um caminho só de conclusão. Na filial que emite pelo fluxo do
        // Siagro, a devolução de documento com NF-e nasce marcada para nota e é CONFIRMADA aqui, como a de qualquer
        // outro documento; a nota (emitida ou informada) vem depois e não movimenta saldo de novo.
        var tracked = taxDocumentRule is not null && await TracksTaxDocumentAsync(lines);

        // Antes de qualquer escrita: origem com NF-e autorizada e devolução montável (natureza de devolução, numeração
        // de itens). Montar aqui, fora da transação, é o que valida.
        var built = tracked ? await BuildTrackedReturnsAsync(load, request, lines, userName) : null;

        // GAC-1226 §7.4: o expedido que cabe a cada NF da carga com NF antecipada, lido ANTES de gravar a devolução —
        // ela tira a NF da base da repartição.
        var shippedShare = ShipmentLoadRefusalRules.MovesGoods(request.Destination)
            ? await ShipmentLoadRefusalRules.AdvanceShippedShareAsync(db.Context, load.Key)
            : null;

        var totalQuantity = decimal.Round(lines.Sum(l => l.Quantity), 3, MidpointRounding.ToEven);
        var firstInvoice = lines[0].Invoice;
        ShipmentLoadRefusal? refusal = null;

        // GAC-1226 §7.1: em SAPB1 cada devolução marcada nasce com o esboço da nota de crédito no SAP.
        var draftsInErp = built is not null && erpDraft is not null && taxDocumentRule!.IssuesThroughSap;
        var returns = new List<SalesInvoice>();

        try
        {
            await db.BeginTransactionAsync();

            // Narrativa da recusa: delta zero (o saldo ainda não mudou), mas com o contexto que
            // o financeiro lê para pagar o frete — cliente, local de entrega e motivo.
            movementLog.Register(
                load.Key,
                ShipmentLoadMovementType.Refused,
                decimal.Zero,
                load.AvailableQuantity,
                $"Recusa registrada em {lines.Count} documento(s) de saída: {totalQuantity:N3}. " +
                $"Documentos: {string.Join(", ", lines.Select(l => l.Invoice.InvoiceNumber))}.",
                userName,
                movementContext: ShipmentLoadMovementContext.FromInvoice(firstInvoice, request.Reason));

            await db.SaveChangesAsync();

            // A recusa marcada para nota guarda o vínculo recusa → devoluções que as telas, o "desfazer" e a reabertura
            // pelo cancelamento da NF-e usam. Nasce CONCLUÍDA, nunca Pendente: a carga não trava, e
            // ShipmentLoadRefusalCompleteService (chamado pela confirmação de cada devolução) só age sobre Pendente.
            if (built is not null)
                refusal = await RegisterCompletedRefusalAsync(load, request, warehouse, userName);

            for (var i = 0; i < lines.Count; i++)
            {
                returns.Add(built is not null
                    ? await ReturnTrackedAsync(built[i], refusal!, userName)
                    : await ReturnAsync(load, lines[i], request.Reason, userName));
            }

            // GAC-1226: o físico do documento divergente devolvido por inteiro é o efetivo, não a NF; com NF antecipada,
            // o expedido que cabe a cada NF.
            var physicalQuantity = await ShipmentLoadRefusalRules.PhysicalQuantityAsync(
                db.Context, request.Destination, totalQuantity,
                lines.Select(l => new RefusedDocument(l.Invoice.Key, l.Quantity, l.RemainingAfterRefusal)).ToList(),
                shippedShare);

            // Os efeitos do destino, UMA vez, aqui — com ou sem acompanhamento de nota. Com NF antecipada e nada mais
            // a mover (o que saiu já voltou por recusas anteriores), só o recálculo e a linha zerada na movimentação.
            var effectsInput = new RefusalEffectsInput(
                load, request.Destination, warehouse?.Code, warehouse?.Name,
                lines.Select(l => l.Invoice).ToList(), physicalQuantity, request.Reason,
                // O tipo da quebra só vale para o próprio destino; nos outros é ignorado.
                request.Destination == RefusalDestination.TransitLoss ? request.TransitLossReason : null,
                returns);

            if (shippedShare is null || physicalQuantity > Tolerance)
                await effects.ApplyAsync(effectsInput, userName);
            else
                await effects.RegisterNothingMovedAsync(effectsInput, userName);

            load.UpdatedAt = DateTime.Now;
            load.UpdatedBy = userName;

            await db.SaveChangesAsync();

            // Por último, imediatamente antes do commit (como o faturamento): os esboços das notas de crédito, um por
            // devolução. Recusa do SAP em qualquer um desfaz a recusa inteira, e os já criados são apagados no catch.
            if (draftsInErp)
            {
                foreach (var returned in returns)
                    await erpDraft!.CreateAsync(returned, userName);
            }

            await db.CommitAsync();
        }
        catch (Exception e)
        {
            // Antes do rollback: os esboços criados nesta recusa (o SAP não desfaz com o rollback) são apagados.
            // Melhor esforço, nunca lança; o que não sair fica registrado para a limpeza de órfãos.
            if (draftsInErp)
            {
                foreach (var returned in returns)
                    await erpDraft!.CompensateAsync(returned, userName);
            }

            await db.RollbackAsync();
            logger.LogError(e, "Erro ao registrar a recusa da carga {Code}", load.Code);
            throw;
        }

        return new RefusalResult(load, refusal?.Key);
    }

    /// <summary>
    /// Monta, sem gravar, a devolução marcada para nota de cada documento (<see cref="SalesInvoiceNfeReturnBuilder"/>:
    /// natureza de devolução, referência à NF-e da origem), na ordem de <paramref name="lines"/>. A origem sem NF-e
    /// autorizada é recusada aqui, com a mensagem de sempre — só alcançável no STANDALONE: em SAPB1 a NF-e autorizada
    /// faz parte da <see cref="RefusalTaxDocumentRule"/>, e a origem sem ela segue a devolução síncrona sem marca.
    /// </summary>
    private async Task<IReadOnlyList<SalesInvoice>> BuildTrackedReturnsAsync(
        ShipmentLoad load, RefusalRequest request, IReadOnlyList<ResolvedLine> lines, string userName)
    {
        var builder = nfeReturnBuilder
                      ?? throw new InvalidOperationException("SalesInvoiceNfeReturnBuilder não registrado.");

        var built = new List<SalesInvoice>();

        foreach (var line in lines)
        {
            if (line.Invoice.NfeStatus == NfeStatus.Cancelled)
                throw new DefaultException(NfeLockRules.CancelledMessage);

            if (line.Invoice.NfeStatus != NfeStatus.Authorized || line.Invoice.ChaveNFe is not { Length: 44 })
                throw new DefaultException(
                    $"O documento {line.Invoice.InvoiceNumber} não tem NF-e autorizada: " +
                    "transmita a NF-e ou cancele o documento.");

            built.Add(await builder.BuildAsync(
                line.Invoice,
                line.QuantitiesByOriginItemKey,
                $"Recusa da carga {load.Code}. {SalesInvoiceNfeReturnBuilder.ReferenceText(line.Invoice)} " +
                $"Motivo: {request.Reason.Trim()}",
                userName,
                issuedThroughSap: taxDocumentRule!.IssuesThroughSap));
        }

        return built;
    }

    /// <summary>
    /// Grava a recusa já <see cref="ShipmentLoadRefusalStatus.Completed"/>, com os mesmos campos que a conclusão em dois
    /// tempos (<c>ShipmentLoadRefusalCompleteService</c>, legado) grava: para a reabertura pelo cancelamento da NF-e
    /// (<c>ShipmentLoadRefusalReopenService</c>) ela é igual a uma concluída pela autorização.
    /// </summary>
    private async Task<ShipmentLoadRefusal> RegisterCompletedRefusalAsync(
        ShipmentLoad load, RefusalRequest request, WarehouseTarget? warehouse, string userName)
    {
        var now = DateTime.Now;
        var refusal = new ShipmentLoadRefusal
        {
            ShipmentLoadKey = load.Key,
            Destination = request.Destination,
            DestinationWarehouseCode = warehouse?.Code,
            DestinationWarehouseName = warehouse?.Name,
            Reason = request.Reason.Trim(),
            // O tipo da quebra só vale para o próprio destino; nos outros nada é guardado.
            TransitLossReason = request.Destination == RefusalDestination.TransitLoss ? request.TransitLossReason : null,
            Status = ShipmentLoadRefusalStatus.Completed,
            CreatedAt = now,
            CreatedBy = userName,
            // Antes dos efeitos, como na conclusão: a reabertura acha o transbordo da recusa a partir daqui.
            CompletedAt = now,
            CompletedBy = userName,
        };

        db.Context.ShipmentLoadRefusals.Add(refusal);
        await db.SaveChangesAsync();

        return refusal;
    }

    /// <summary>
    /// Cria a devolução marcada para nota, liga-a à recusa e a CONFIRMA antes da nota
    /// (<see cref="SalesInvoicesConfirmService.ExecuteAsync"/>), tudo diferido. Em SAPB1 o esboço da nota de crédito
    /// não nasce aqui: a confirmação diferida não fala com o SAP, e <see cref="ExecuteAsync"/> cria os esboços de todas
    /// as devoluções no fim, imediatamente antes do commit.
    /// </summary>
    private async Task<SalesInvoice> ReturnTrackedAsync(SalesInvoice returnInvoice, ShipmentLoadRefusal refusal, string userName)
    {
        await createService.ExecuteAsync(returnInvoice, userName, CommitMode.Deferred, nfeReturn: true);

        // DEPOIS da criação: ela zera o vínculo vindo do corpo (SalesInvoiceNfeLock.ResetIssuanceFields).
        returnInvoice.ShipmentLoadRefusalKey = refusal.Key;

        // A nota precisa EXISTIR no banco antes do confirm: ele a busca por chave.
        await db.SaveChangesAsync();

        await confirmService.ExecuteAsync(returnInvoice.Key, userName, CommitMode.Deferred);

        await db.SaveChangesAsync();

        return returnInvoice;
    }

    /// <summary>
    /// Cria e CONFIRMA a devolução de um documento, na quantidade informada. Os dois passos
    /// juntos, e diferidos: é a confirmação que devolve o saldo à carga, e deixá-la para depois
    /// significaria a carga não voltar a ficar disponível — que é o objetivo do fluxo.
    /// </summary>
    private async Task<SalesInvoice> ReturnAsync(ShipmentLoad load, ResolvedLine line, string reason, string userName)
    {
        var returnInvoice = SalesInvoiceReturnFactory.CreateFrom(
            line.Invoice, userName, line.QuantitiesByOriginItemKey);

        returnInvoice.Comments =
            $"Recusa da carga {load.Code}. Documento de origem {line.Invoice.InvoiceNumber}. " +
            $"Motivo: {reason}";

        await createService.ExecuteAsync(returnInvoice, userName, CommitMode.Deferred);

        // A nota precisa EXISTIR no banco antes do confirm: ele a busca por chave, e a fórmula
        // do saldo da carga agrega no servidor.
        await db.SaveChangesAsync();

        await confirmService.ExecuteAsync(returnInvoice.Key, userName, CommitMode.Deferred);

        await db.SaveChangesAsync();

        return returnInvoice;
    }

    /// <summary>
    /// <see cref="RefusalTaxDocumentRule"/> por documento: todos marcados para nota ou nenhum. A mistura é recusada —
    /// uma recusa é um registro só, com ou sem acompanhamento de nota.
    /// </summary>
    private async Task<bool> TracksTaxDocumentAsync(IReadOnlyList<ResolvedLine> lines)
    {
        var tracked = 0;
        foreach (var line in lines)
            if (await taxDocumentRule!.TracksTaxDocumentAsync(line.Invoice))
                tracked++;

        if (tracked > 0 && tracked < lines.Count)
            throw new DefaultException(RefusalTaxDocumentRule.MixedMessage);

        return tracked == lines.Count;
    }

    private static void Validate(ShipmentLoad load, RefusalRequest request, bool completedByTransfer)
    {
        if (load.Status == ShipmentLoadStatus.Cancelled)
            throw new ApplicationException($"A carga {load.Code} está cancelada e não pode ser recusada.");

        ShipmentLoadRefusalRules.EnsureNoPendingRefusal(load);

        if (load.Status == ShipmentLoadStatus.Planned)
            throw new ApplicationException(
                $"A carga {load.Code} ainda está apenas planejada — não há faturamento a recusar.");

        // GAC-1226 §7.2: a NF antecipada existe, mas nada saiu — a recusa espera o romaneio.
        if (load.Status == ShipmentLoadStatus.AdvanceInvoiced)
            throw new ApplicationException(ShipmentLoadAdvanceBilling.NotShippedMessage(load.Code));

        // GAC-1171: a carga descarregada foi ACEITA no destino — há ticket em toda linha entregue.
        // Uma recusa por cima contradiria o ticket, então o caminho é excluí-lo primeiro.
        if (load.Status is ShipmentLoadStatus.Discharged)
            throw new ApplicationException(
                $"A carga {load.Code} já foi descarregada no destino. " +
                "Exclua o ticket de descarga antes de registrar recusa.");

        // A Concluída Normal também foi aceita, mas tem mensagem própria: excluir o ticket não a
        // desfaz (a Concluída vence a Descarregada). O primeiro passo de volta é estornar a conferência.
        if (load.Status == ShipmentLoadStatus.Completed && load.LoadType == ShipmentLoadType.Normal)
            throw new ApplicationException(
                $"A carga {load.Code} já foi concluída. " +
                $"{ShipmentLoadCompletionRules.UndoHint(load, completedByTransfer)} " +
                "antes de registrar recusa.");

        // GAC-1175: a recusa devolve mercadoria de um documento de SAÍDA, e a carga de remoção
        // não emite nenhum. O caminho de desfazer dela é desvincular a entrada.
        if (load.LoadType == ShipmentLoadType.Removal)
            throw new ApplicationException(
                $"A carga {load.Code} é do tipo Remoção e não possui documentos de saída a recusar.");

        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ApplicationException("Informe o motivo da recusa.");

        if (request.Lines.Count == 0)
            throw new ApplicationException(
                "Informe a quantidade a devolver de ao menos um documento de saída.");

        if (request.Destination is RefusalDestination.Warehouse or RefusalDestination.Transshipment &&
            string.IsNullOrWhiteSpace(request.DestinationWarehouseCode))
        {
            throw new ApplicationException(
                "Informe o armazém de destino da mercadoria devolvida.");
        }

        // GAC-1213: a mercadoria se perdeu no caminho — não há armazém que a receba, e o tipo da
        // quebra é o que o romaneio 18 e o relatório de perdas classificam.
        if (request.Destination == RefusalDestination.TransitLoss)
        {
            if (request.TransitLossReason is null)
                throw new ApplicationException("Informe o tipo da quebra de trajeto.");

            if (!string.IsNullOrWhiteSpace(request.DestinationWarehouseCode))
                throw new ApplicationException("A quebra de trajeto não tem armazém de destino.");

            // O romaneio 18 grava o armazém de ORIGEM (coluna NOT NULL): sem ele, falharia no SaveChanges.
            if (string.IsNullOrWhiteSpace(load.WarehouseCode))
                throw new ApplicationException(ShipmentLoadRefusalRules.MissingOriginWarehouseMessage(load));
        }
    }

    private async Task<WarehouseTarget?> ResolveWarehouseAsync(RefusalRequest request)
    {
        if (request.Destination is not (RefusalDestination.Warehouse or RefusalDestination.Transshipment))
            return null;

        var code = request.DestinationWarehouseCode!.Trim();

        // Resolvido por IWarehouseService, e não pela tabela local: em modo SAPB1 o "armazém" é
        // parceiro de negócio no OCRD e WAREHOUSES está vazia.
        var warehouse = await warehouseService.GetByIdAsync(code)
                        ?? throw new ApplicationException($"Armazém {code} não encontrado.");

        return new WarehouseTarget(warehouse.Code ?? code, warehouse.Name);
    }

    /// <summary>
    /// Casa cada linha pedida com o documento e valida o volume devolvível, ANTES de escrever.
    /// </summary>
    /// <remarks>
    /// A checagem de volume repete o predicado de
    /// <c>SalesInvoicesConfirmService.ValidateLineItemBalance</c> de propósito: aquele é a
    /// última linha de defesa e estoura lá no fundo com mensagem técnica; aqui o usuário recebe
    /// o número que pode digitar.
    /// </remarks>
    private async Task<IReadOnlyList<ResolvedLine>> ResolveLinesAsync(
        ShipmentLoad load, RefusalRequest request)
    {
        var requested = request.Lines
            .Where(l => l.Quantity > decimal.Zero)
            .ToList();

        if (requested.Count == 0)
            throw new ApplicationException(
                "Informe a quantidade a devolver de ao menos um documento de saída.");

        var duplicated = requested
            .GroupBy(l => l.SalesInvoiceKey)
            .FirstOrDefault(g => g.Count() > 1);

        if (duplicated != null)
            throw new ApplicationException("O mesmo documento de saída foi informado duas vezes.");

        var resolved = new List<ResolvedLine>();

        foreach (var line in requested)
        {
            var invoice = await db.Context.SalesInvoices
                              .Include(x => x.Items)
                              .FirstOrDefaultAsync(x => x.Key == line.SalesInvoiceKey) ??
                          throw new NotFoundException(
                              $"Documento de saída {line.SalesInvoiceKey} não encontrado.");

            if (invoice.ShipmentLoadKey != load.Key)
                throw new ApplicationException(
                    $"O documento de saída {invoice.InvoiceNumber} não pertence à carga {load.Code}.");

            if (invoice.InvoiceType != SalesInvoiceType.Normal)
                throw new ApplicationException(invoice.InvoiceType.IsFiscalOnly()
                    ? $"O documento {invoice.InvoiceNumber} é de ajuste fiscal e não pode ser recusado."
                    : $"O documento {invoice.InvoiceNumber} é uma devolução e não pode ser recusado.");

            if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
                throw new ApplicationException(
                    $"O documento de saída {invoice.InvoiceNumber} está em situação " +
                    $"{invoice.InvoiceStatus} — só documentos confirmados podem ser recusados.");

            // GAC-1226 parte B: esboço no SAP sem nota ainda — antes de qualquer escrita, com ou sem nota a acompanhar.
            SalesInvoiceNfeLock.EnsureNoUntransmittedSapDraft(invoice);

            var (quantities, remainingAfterRefusal) = await ResolveItemQuantitiesAsync(invoice, line.Quantity);

            // GAC-1226 I1: a devolução fiscal viva tira da linha o que ela já devolveu na nota (só SAPB1). Recusa cedo,
            // antes de montar devolução ou falar com o SAP; a conferência que vale, sob a trava da linha, é a da
            // confirmação de cada devolução, dentro da transação.
            if (fiscalReturnGuard is not null)
                await fiscalReturnGuard.EnsureWithinAsync(quantities.Select(q => new PhysicalReturnLine(q.Key, q.Value)));

            resolved.Add(new ResolvedLine(invoice, line.Quantity, quantities, remainingAfterRefusal));
        }

        return resolved;
    }

    /// <summary>
    /// Distribui a quantidade recusada do documento entre os itens dele, respeitando o que cada
    /// item ainda tem a devolver.
    /// </summary>
    /// <remarks>
    /// O documento nascido de carga tem UM item — o caso de todo faturamento de expedição —, e aí
    /// a distribuição é direta. O laço existe para o documento de vários itens não ficar sem
    /// resposta: consome na ordem, item a item, e sobra vira erro em vez de silêncio.
    /// </remarks>
    private async Task<(IReadOnlyDictionary<Guid, decimal> Quantities, decimal RemainingAfterRefusal)>
        ResolveItemQuantitiesAsync(SalesInvoice invoice, decimal quantity)
    {
        var quantities = new Dictionary<Guid, decimal>();
        var remaining = quantity;
        // GAC-1226: o que sobra devolvível no documento depois desta recusa — o mesmo "devolvível" que limita a
        // quantidade, menos o que esta recusa leva. Zero = devolução TOTAL, que é o que decide o ajuste do efetivo.
        var remainingAfterRefusal = decimal.Zero;

        foreach (var item in invoice.Items.Where(i => i.Key != null))
        {
            var alreadyReturned = await db.Context.SalesInvoicesItems
                .AsNoTracking()
                .Where(x => x.SalesInvoiceItemOriginKey == item.Key!.Value &&
                            x.SalesInvoice!.InvoiceType == SalesInvoiceType.Return &&
                            x.SalesInvoice.InvoiceStatus != InvoiceStatus.Cancelled)
                .SumAsync(x => (decimal?)x.Quantity) ?? decimal.Zero;

            var refusable = item.Quantity - alreadyReturned;

            if (refusable <= Tolerance)
                continue;

            if (remaining <= Tolerance)
            {
                remainingAfterRefusal += refusable;
                continue;
            }

            var take = Math.Min(remaining, refusable);

            quantities[item.Key!.Value] = decimal.Round(take, 3, MidpointRounding.ToEven);
            remaining -= take;
            remainingAfterRefusal += refusable - take;
        }

        if (remaining > Tolerance)
        {
            var refusableTotal = decimal.Round(quantity - remaining, 3, MidpointRounding.ToEven);

            throw new ApplicationException(
                $"Quantidade a devolver ({quantity:N3}) maior que o saldo devolvível do documento " +
                $"de saída {invoice.InvoiceNumber} ({refusableTotal:N3}).");
        }

        return (quantities, decimal.Round(remainingAfterRefusal, 3, MidpointRounding.ToEven));
    }

    /// <param name="RemainingAfterRefusal">
    /// O que resta devolvível no documento depois desta recusa (GAC-1226: ≤ 0,001 = devolução total).
    /// </param>
    private sealed record ResolvedLine(
        SalesInvoice Invoice,
        decimal Quantity,
        IReadOnlyDictionary<Guid, decimal> QuantitiesByOriginItemKey,
        decimal RemainingAfterRefusal);

    private sealed record WarehouseTarget(string Code, string? Name);
}
