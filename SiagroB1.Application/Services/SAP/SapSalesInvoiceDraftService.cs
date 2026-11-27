using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Esboço da nota de saída no SAP pela Service Layer (GAC-1226 parte B). Roda dentro da transação de negócio,
/// imediatamente antes do commit: recusa do SAP derruba o faturamento inteiro e nada é gravado no Siagro.
/// </summary>
/// <remarks>
/// Cada gravação no SAP abre antes um pedido em <c>SAP_DOCUMENT_REQUESTS</c> (fora da transação), com uma
/// referência que vai no <c>Comments</c> do esboço. Resultado desconhecido (timeout) nunca é repetido às cegas:
/// procura-se o esboço pela referência e, achando, ele é adotado — uma criação só.
/// <para>
/// O esboço criado aqui fica memorizado nesta instância (escopo da requisição) até o commit: se a transação falhar
/// depois dele, <see cref="CompensateAsync"/> apaga exatamente esse esboço, sem depender do estado desfeito pelo
/// rollback. Esboço que já existia antes da operação nunca é compensado.
/// </para>
/// </remarks>
public class SapSalesInvoiceDraftService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, ILogger<SapSalesInvoiceDraftService> logger,
    NfeNumberReservationService? emissionLock = null) : ISalesInvoiceErpDraft
{
    /// <summary>Diferença aceita entre o total do SAP e o do documento (arredondamento de linha).</summary>
    public const decimal TotalTolerance = 0.01m;

    public const string TimeoutMessage =
        "O SAP não respondeu a tempo e nenhum esboço foi criado. Tente faturar de novo.";

    /// <summary>Esboços criados nesta operação e ainda não confirmados pelo commit, por documento.</summary>
    private readonly Dictionary<Guid, (Guid RequestKey, int DraftEntry)> _created = [];

    public async Task CreateAsync(SalesInvoice invoice, string userName)
    {
        if (invoice.SapDraftEntry is not null || !gate.IsSapB1 || !await gate.IsActiveForDocumentAsync(invoice))
            return;

        SapSalesInvoiceDraftBuilder.EnsureSupported(invoice, await ContractCurrencyAsync(invoice));

        // Leituras ANTES da chamada: entre a resposta do SAP e o commit só cabe gravar o esboço no documento.
        var branch = await db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == invoice.BranchCode);
        var vehicleState = await VehicleStateAsync(invoice.TruckCode);
        var loadCode = await db.Context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == invoice.ShipmentLoadKey).Select(l => l.Code).FirstOrDefaultAsync();

        var reference = SapDocumentRequestLog.NewReference();
        var draft = SapSalesInvoiceDraftBuilder.Build(invoice, branch, vehicleState, reference, loadCode);

        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, reference, userName);

        SapDocumentResult result;
        try
        {
            result = await sap.CreateDraftAsync(draft);
        }
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço {Reference}; procurando pela referência.", reference);
            result = await FindByReferenceAsync(requestKey, reference, draft.CardCode);
        }
        catch (Exception e)
        {
            // Recusa do SAP (ou falha antes de enviar): nada foi criado lá.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, error: e.Message);
            throw;
        }

        // Daqui em diante existe um esboço no SAP: se a transação falhar, ele precisa ser apagado.
        _created[invoice.Key] = (requestKey, result.DocEntry);

        if (Math.Abs(result.DocTotal - invoice.GrandTotal) > TotalTolerance)
        {
            _created.Remove(invoice.Key);
            var message = $"O total calculado pelo SAP ({result.DocTotal:C2}) difere do total do documento ({invoice.GrandTotal:C2}). Faturamento não realizado.";
            await DeleteRefusedDraftAsync(requestKey, result.DocEntry, message);
            throw new DefaultException(message);
        }

        invoice.SapDraftEntry = result.DocEntry;
        var cfop = result.DocumentLines.FirstOrDefault()?.CFOPCode;
        if (!string.IsNullOrWhiteSpace(cfop))
            invoice.Items.Single().Cfop = cfop;

        await db.SaveChangesAsync();

        // Estrito (não "quietly"): a efetivação localiza a referência do esboço por esta linha. Se falhar, o
        // faturamento falha e a compensação apaga o esboço.
        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, draftEntry: result.DocEntry);
    }

    public async Task DeleteAsync(SalesInvoice invoice, string userName)
    {
        if (invoice.SapDraftEntry is not { } draftEntry)
            return;

        // A mesma trava de emissão do "Transmitir NF-e": com a efetivação em andamento, apagar o esboço (ou ler o
        // documento ainda sem a nota) correria junto com ela. Só durante a conferência e a exclusão no SAP.
        await using var _ = await AcquireEmissionLockAsync(invoice.Key);

        // Relido do banco, sem o rastreado: a transmissão pode ter gravado a nota depois que o chamador leu o documento.
        var storedDocEntry = await db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.Key == invoice.Key).Select(i => i.SapDocEntry).FirstOrDefaultAsync();
        if (storedDocEntry is not null)
            throw new DefaultException(SalesInvoiceNfeLock.SapIssuedInvoiceMessage);

        var ambiguousConversion = await EnsureNoAmbiguousConversionAsync(invoice, draftEntry);

        var reference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry) ?? SapDocumentRequestLog.NewReference();
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName);

        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (Exception e)
        {
            var status = e is SapResultUnknownException ? SapRequestStatus.Unknown : SapRequestStatus.Failed;
            await CloseQuietlyAsync(requestKey, status, draftEntry, e.Message);
            throw;
        }

        invoice.SapDraftEntry = null;
        await db.SaveChangesAsync();
        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, draftEntry: draftEntry);

        // O esboço estava aberto e foi apagado: a efetivação incerta não aconteceu (e não acontece mais). Sem isso o
        // pedido Unknown travaria o próximo estorno do documento reconfirmado, cujo esboço novo tem outra referência.
        if (ambiguousConversion is { } conversionKey)
            await CloseQuietlyAsync(conversionKey, SapRequestStatus.Failed, draftEntry,
                $"Esboço {draftEntry} apagado no SAP ainda aberto: a efetivação não aconteceu.");
    }

    public const string ConversionUnconfirmedMessage =
        "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de estornar, cancelar ou excluir.";

    public const string ConvertedInvoiceExistsMessage = "A nota fiscal deste documento já existe no SAP: use Atualizar situação.";

    public const string TransmittingMessage = "A NF-e deste documento está sendo transmitida. Aguarde e tente de novo.";

    private async Task<IAsyncDisposable?> AcquireEmissionLockAsync(Guid key)
    {
        if (emissionLock is null)
            return null;

        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            throw new DefaultException(TransmittingMessage);
        }
    }

    /// <summary>
    /// Última efetivação do documento pendente ou incerta (timeout, busca sem resultado, queda antes de gravar): a nota
    /// pode existir no SAP com o documento ainda sem <c>SapDocEntry</c>. Apagar o esboço "já consumido" responde 404 =
    /// sucesso, o documento voltaria a Pendente e a reconfirmação criaria OUTRO esboço — duas notas. Só segue se o
    /// esboço comprovadamente continua ABERTO no SAP; devolve o pedido incerto para ser encerrado depois da exclusão.
    /// Efetivação recusada (Failed) é recusa definitiva do SAP e não trava.
    /// </summary>
    private async Task<Guid?> EnsureNoAmbiguousConversionAsync(SalesInvoice invoice, int draftEntry)
    {
        var last = await log.LastAsync(invoice.Key, SapRequestOperation.ConvertDraft);
        if (last is null || last.Status is not (SapRequestStatus.Pending or SapRequestStatus.Unknown))
            return null;

        SapDocumentResult? converted;
        SapDocumentResult? openDraft;
        try
        {
            // A referência do próprio pedido incerto: é a que o SAP copiou para a nota, se ela existir.
            converted = await sap.FindInvoiceByReferenceAsync(last.Reference, invoice.CardCode!);
            openDraft = converted is null ? await sap.FindDraftByReferenceAsync(last.Reference, invoice.CardCode!) : null;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a efetivação incerta {Reference} do documento {Key}.", last.Reference, invoice.Key);
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (converted is not null)
            throw new DefaultException(ConvertedInvoiceExistsMessage);

        // Sem nota e sem esboço aberto (ou um esboço que não é este): o SAP pode estar efetivando agora.
        if (openDraft is null || openDraft.DocEntry != draftEntry)
            throw new DefaultException(ConversionUnconfirmedMessage);

        return last.Key;
    }

    public async Task CompensateAsync(SalesInvoice invoice, string userName)
    {
        if (!_created.Remove(invoice.Key, out var created))
            return;

        try
        {
            await sap.DeleteDraftAsync(created.DraftEntry);
        }
        catch (Exception e)
        {
            // Esboço sem documento no Siagro: o pedido fica Succeeded com o esboço, que é o que a limpeza de
            // órfãos da sincronização procura.
            logger.LogError(e, "Faturamento desfeito, mas o esboço {DraftEntry} do documento {Key} não foi apagado no SAP.",
                created.DraftEntry, invoice.Key);
            await CloseQuietlyAsync(created.RequestKey, SapRequestStatus.Succeeded, created.DraftEntry,
                $"Faturamento desfeito, mas o esboço {created.DraftEntry} não foi apagado no SAP: {e.Message}");
            return;
        }

        invoice.SapDraftEntry = null;
        logger.LogWarning("Faturamento desfeito: esboço {DraftEntry} do documento {Key} apagado no SAP.", created.DraftEntry, invoice.Key);
        await CloseQuietlyAsync(created.RequestKey, SapRequestStatus.Failed, created.DraftEntry,
            $"Faturamento desfeito: esboço {created.DraftEntry} apagado no SAP.");
    }

    /// <summary>Timeout na criação: adota o esboço achado pela referência; sem ele, recusa sem repetir a criação.</summary>
    private async Task<SapDocumentResult> FindByReferenceAsync(Guid requestKey, string reference, string cardCode)
    {
        SapDocumentResult? found;
        try
        {
            found = await sap.FindDraftByReferenceAsync(reference, cardCode);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar o esboço {Reference} no SAP.", reference);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown,
                error: $"{TimeoutMessage} A busca pela referência também falhou: {e.Message}");
            throw new DefaultException(TimeoutMessage);
        }

        if (found is null)
        {
            // Unknown, não Failed: um POST lento ainda pode criar o esboço depois desta busca.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, error: TimeoutMessage);
            throw new DefaultException(TimeoutMessage);
        }

        logger.LogInformation("Esboço {DraftEntry} adotado pela referência {Reference} após timeout.", found.DocEntry, reference);
        return found;
    }

    private async Task DeleteRefusedDraftAsync(Guid requestKey, int draftEntry, string message)
    {
        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} de total divergente não foi apagado no SAP.", draftEntry);
            // Esboço existe e o documento não: Succeeded com o esboço deixa-o para a limpeza de órfãos.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Succeeded, draftEntry,
                $"{message} O esboço não foi apagado no SAP: {e.Message}");
            return;
        }

        await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, message);
    }

    private async Task<CurrencyType?> ContractCurrencyAsync(SalesInvoice invoice)
    {
        var item = invoice.Items.First();
        var contractKey = item.SalesContractKey;

        if (contractKey is null && item.SalesShipmentReleaseKey is { } releaseKey)
            contractKey = await db.Context.SalesShipmentReleases.AsNoTracking()
                .Where(r => r.Key == releaseKey).Select(r => (Guid?)r.SalesContractKey).FirstOrDefaultAsync();

        if (contractKey is null)
            return null;

        return await db.Context.SalesContracts.AsNoTracking()
            .Where(c => c.Key == contractKey).Select(c => c.StandardCurrency).FirstOrDefaultAsync();
    }

    private async Task<string?> VehicleStateAsync(string? truckCode)
    {
        if (string.IsNullOrWhiteSpace(truckCode))
            return null;

        var truck = await db.Context.Trucks.AsNoTracking().Include(t => t.State).FirstOrDefaultAsync(t => t.Code == truckCode);
        return truck?.State?.Abbreviation;
    }

    /// <summary>Fecha o pedido sem mascarar o erro original: falha do registro só vai para o log.</summary>
    private async Task CloseQuietlyAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null, string? error = null)
    {
        try
        {
            await log.CloseAsync(requestKey, status, draftEntry, error: error);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível atualizar o pedido {RequestKey} ao SAP para {Status}.", requestKey, status);
        }
    }
}
