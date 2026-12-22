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
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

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
/// <para>
/// Documento com nota fiscal informada à mão (número ou chave preenchidos sem esboço: faturado antes de a filial ser
/// ligada, ou estornado e com "Informar Nota Fiscal" no Pendente) fica fora do envio ao SAP (R18): não ganha esboço.
/// </para>
/// <para>
/// Antes de apagar o esboço (estorno, cancelamento, exclusão), SEMPRE, a nota é procurada pelo <c>OINV.draftKey</c> (R24,
/// leitura opcional): existindo, recusa — a nota já existe no SAP. Depois a situação do esboço é lida pelo DocEntry (R19):
/// fechado no SAP sem nota achada é esboço fechado fora do Siagro, e a exclusão é recusada. Conferido no SAP real em
/// 27/11/2026: o esboço efetivado fica <c>bost_Close</c>, a nota guarda o draftKey, e o <c>DELETE</c> de um esboço
/// fechado responde 204 e o apaga — o SAP não protege a nota; quem protege é esta conferência.
/// </para>
/// <para>
/// Devolução marcada para nota (GAC-1226 fatia 2, spec §7.1) cuja venda foi emitida pelo Siagro no SAP: o esboço é de
/// NOTA DE CRÉDITO (<see cref="SapSalesReturnDraftBuilder.BuildBased"/>), baseado nas linhas da nota de saída da venda
/// (<c>INV1</c>, achadas pelo item). O pedido é registrado como <see cref="SapRequestDocumentType.SalesReturn"/> e toda
/// busca por referência olha <c>CreditNotes</c> (e os esboços de nota de crédito), nunca <c>Invoices</c>. A busca pelo
/// <c>draftKey</c> (R24) lê a tabela do tipo: <c>ORIN</c> para a devolução, antes e depois de toda exclusão, como a
/// venda com <c>OINV</c>.
/// </para>
/// </remarks>
public class SapSalesInvoiceDraftService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, ILogger<SapSalesInvoiceDraftService> logger,
    NfeNumberReservationService? emissionLock = null, TimeProvider? clock = null,
    SapInvoiceDraftKeyLookup? draftKeyLookup = null, SapErpDbContext? sapErp = null) : ISalesInvoiceErpDraft
{
    public const string TimeoutMessage =
        "O SAP não respondeu a tempo e nenhum esboço foi criado. Tente faturar de novo.";

    /// <summary>
    /// Sem resposta ao criar o esboço da nota de crédito: ele ainda pode aparecer no SAP. Mesmo conselho da tentativa
    /// seguinte (<see cref="SapSalesInvoiceIssueService.ReturnCreateUnconfirmedMessage"/>): aguardar e tentar de novo.
    /// </summary>
    /// <summary>
    /// Sem resposta ao criar o esboço da nota de crédito NA CONFIRMAÇÃO (recusa de carga, confirmação da devolução) e sem o
    /// esboço achado pela referência: a operação é desfeita e ninguém procura o esboço depois (rodada residual 2, Q4).
    /// </summary>
    public const string ReturnConfirmTimeoutMessage =
        "O SAP não respondeu a tempo ao criar o esboço da nota de crédito e a operação foi desfeita: confira no SAP se ficou " +
        "um esboço e registre a recusa (ou confirme a devolução) de novo.";

    public const string ReturnTimeoutMessage =
        "O SAP não respondeu a tempo ao criar o esboço da nota de crédito. Aguarde alguns minutos e tente de novo: o " +
        "Siagro procura o esboço antes de criar outro.";

    public const string SapReadFailedMessage =
        "Não foi possível consultar as notas fiscais no SAP. Tente novamente em instantes.";

    /// <summary>Esboços criados nesta operação e ainda não confirmados pelo commit, por documento.</summary>
    private readonly Dictionary<Guid, (Guid RequestKey, int DraftEntry, SapMarketingDocument Kind)> _created = [];

    /// <summary>Documento do SAP em que o documento de saída nasce: nota de crédito para a devolução marcada.</summary>
    private static SapMarketingDocument KindOf(SalesInvoice invoice) => SapDocumentRequestLog.DocumentKindOf(invoice);

    private static SapRequestDocumentType TypeOf(SapMarketingDocument kind) => SapDocumentRequestLog.TypeOf(kind);

    public Task CreateAsync(SalesInvoice invoice, string userName) => CreateCoreAsync(invoice, userName, null);

    /// <summary>
    /// Esboço já montado (payload e referência), antes de qualquer gravação no SAP: tudo o que pode recusar sem o SAP
    /// (filial, linhas da nota de origem no INV1, linha ambígua, natureza) já recusou.
    /// </summary>
    internal sealed record PreparedDraft(SapDraftRequest Draft, string Reference, SapMarketingDocument Kind,
        DateOnly? ReturnDocumentDate);

    /// <summary>
    /// Monta o esboço baseado da devolução com <c>DocDate</c>/<c>TaxDate</c>/<c>DocDueDate</c> = <paramref name="documentDate"/>
    /// (hoje), pedido pelo "Transmitir NF-e" da devolução (revisão final D1) quando o esboço atual é de outro dia, é o da
    /// nota do cliente ou sumiu. A referência é datada (<see cref="SapDocumentRequestLog.NewDatedReference"/>). Só leitura:
    /// o "Transmitir" monta ANTES de apagar o esboço antigo (rodada residual R1), e qualquer recusa daqui o deixa intacto.
    /// Fora de escopo (sem venda emitida pelo Siagro, filial desligada, nota digitada): nulo.
    /// </summary>
    internal async Task<PreparedDraft?> PrepareDatedReturnDraftAsync(SalesInvoice invoice, DateOnly documentDate)
    {
        if (KindOf(invoice) != SapMarketingDocument.CreditMemo)
            throw new InvalidOperationException("Esboço datado só existe para a devolução marcada para nota.");

        return await PrepareAsync(invoice, documentDate);
    }

    /// <summary>
    /// Cria no SAP o esboço montado por <see cref="PrepareDatedReturnDraftAsync"/>, na devolução já sem esboço. Fora da
    /// transação de negócio: o ponteiro é gravado numa gravação própria e nada fica para compensar.
    /// </summary>
    internal async Task CreatePreparedReturnDraftAsync(SalesInvoice invoice, PreparedDraft prepared, string userName)
    {
        if (invoice.SapDraftEntry is not null)
            throw new InvalidOperationException("A devolução ainda tem esboço: apague-o antes de criar outro.");

        await SendAsync(invoice, prepared, userName);
        _created.Remove(invoice.Key);
    }

    private async Task CreateCoreAsync(SalesInvoice invoice, string userName, DateOnly? returnDocumentDate)
    {
        if (invoice.SapDraftEntry is not null)
            return;

        if (await PrepareAsync(invoice, returnDocumentDate) is { } prepared)
            await SendAsync(invoice, prepared, userName);
    }

    /// <summary>Leituras e montagem do esboço, sem gravar nada no SAP. Fora de escopo: nulo.</summary>
    private async Task<PreparedDraft?> PrepareAsync(SalesInvoice invoice, DateOnly? returnDocumentDate)
    {
        if (!gate.IsSapB1 || !await gate.IsActiveForDocumentAsync(invoice))
            return null;

        // R18: nota informada à mão — o documento já tem a nota dele; um esboço viraria uma segunda nota no "Transmitir".
        if (HasManualTaxDocument(invoice))
            return null;

        var kind = KindOf(invoice);
        var complement = invoice.InvoiceType == SalesInvoiceType.Complement;

        // Devolução: só com a venda emitida pelo Siagro no SAP (esboço e nota) há nota de saída onde se basear.
        var origin = kind == SapMarketingDocument.CreditMemo ? await IssuedOriginAsync(invoice) : null;
        if (kind == SapMarketingDocument.CreditMemo && origin is null)
            return null;

        // Complemento de valor (GAC-1226 parte A): nota de saída que cita a NF original, que precisa ter nota no SAP.
        // Nenhuma outra leitura vale aqui: a moeda do contrato não existe (o documento não tem contrato).
        var cited = complement ? await CitedOriginAsync(invoice) : null;

        if (complement)
            SapSalesComplementDraftBuilder.EnsureSupported(invoice, cited!);
        else if (kind == SapMarketingDocument.Invoice)
            SapSalesInvoiceDraftBuilder.EnsureSupported(invoice, await ContractCurrencyAsync(invoice));

        // Leituras ANTES da chamada: entre a resposta do SAP e o commit só cabe gravar o esboço no documento.
        var branch = await db.Context.Branchs.AsNoTracking().FirstAsync(b => b.Code == invoice.BranchCode);
        var loadCode = await db.Context.ShipmentLoads.AsNoTracking()
            .Where(l => l.Key == invoice.ShipmentLoadKey).Select(l => l.Code).FirstOrDefaultAsync();
        var vehicleState = await VehicleStateAsync(invoice.TruckCode);

        var reference = returnDocumentDate is { } dated
            ? SapDocumentRequestLog.NewDatedReference(dated)
            : SapDocumentRequestLog.NewReference();
        var draft = kind == SapMarketingDocument.CreditMemo
            ? SapSalesReturnDraftBuilder.BuildBased(invoice, origin!, branch,
                await OriginLinesAsync(origin!.SapDocEntry!.Value), reference, loadCode, returnDocumentDate, vehicleState)
            : complement
                ? SapSalesComplementDraftBuilder.Build(invoice, cited!, branch, reference, loadCode)
                : SapSalesInvoiceDraftBuilder.Build(invoice, branch, vehicleState, reference, loadCode);

        return new PreparedDraft(draft, reference, kind, returnDocumentDate);
    }

    private async Task SendAsync(SalesInvoice invoice, PreparedDraft prepared, string userName)
    {
        var (draft, reference, kind, returnDocumentDate) = prepared;

        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.CreateDraft, reference, userName, TypeOf(kind));

        SapDocumentResult result;
        try
        {
            result = await sap.CreateDraftAsync(draft);
        }
        catch (SapResultUnknownException e)
        {
            logger.LogWarning(e, "Resultado desconhecido ao criar o esboço {Reference}; procurando pela referência.", reference);
            result = await FindByReferenceAsync(requestKey, reference, draft.CardCode, kind, returnDocumentDate is not null);
        }
        catch (Exception e)
        {
            // Recusa do SAP (ou falha antes de enviar): nada foi criado lá.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, error: e.Message);
            throw;
        }

        // Daqui em diante existe um esboço no SAP: se a transação falhar, ele precisa ser apagado.
        _created[invoice.Key] = (requestKey, result.DocEntry, kind);

        // Tolerância do preço em 6 casas no SAP, pela soma das quantidades (SapAmountTolerance).
        if (Math.Abs(result.DocTotal - invoice.GrandTotal) > SapAmountTolerance.Of(invoice.Items.Select(i => i.Quantity)))
        {
            _created.Remove(invoice.Key);
            var outcome = returnDocumentDate is not null ? "NF-e não transmitida."
                : kind == SapMarketingDocument.CreditMemo ? "Devolução não confirmada."
                : invoice.InvoiceType == SalesInvoiceType.Complement ? "Complemento não emitido."
                : "Faturamento não realizado.";
            var message = $"O total calculado pelo SAP ({result.DocTotal:C2}) difere do total do documento ({invoice.GrandTotal:C2}). {outcome}";
            await DeleteRefusedDraftAsync(requestKey, result.DocEntry, message);
            throw new DefaultException(message);
        }

        invoice.SapDraftEntry = result.DocEntry;
        if (kind == SapMarketingDocument.Invoice)
        {
            var cfop = result.DocumentLines.FirstOrDefault()?.CFOPCode;
            if (!string.IsNullOrWhiteSpace(cfop))
                invoice.Items.Single().Cfop = cfop;
        }
        else
        {
            // Uma linha do esboço por linha da devolução, na mesma ordem (SapSalesReturnDraftBuilder).
            var items = invoice.Items.ToList();
            for (var i = 0; i < Math.Min(items.Count, result.DocumentLines.Count); i++)
                if (!string.IsNullOrWhiteSpace(result.DocumentLines[i].CFOPCode))
                    items[i].Cfop = result.DocumentLines[i].CFOPCode;
        }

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

        var kind = KindOf(invoice);

        // Em todo caso (esboço aberto, fechado ou inexistente): nota nascida deste esboço = nada se apaga.
        await EnsureNoInvoiceByDraftKeyAsync(invoice, draftEntry, kind);

        var draftReference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry, TypeOf(kind));
        var ambiguous = await EnsureNoAmbiguousConversionAsync(invoice, draftEntry, draftReference, kind);
        await EnsureDraftNotClosedOutsideAsync(invoice, draftEntry, draftReference, kind);

        var reference = draftReference ?? SapDocumentRequestLog.NewReference();
        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.DeleteDraft, reference, userName, TypeOf(kind));

        try
        {
            await sap.DeleteDraftAsync(draftEntry);
        }
        catch (SapResultUnknownException e)
        {
            // O esboço pode ter sido apagado ou não: o pedido fica Unknown e o usuário recebe mensagem de negócio. O
            // "Atualizar situação" (esboço sumido → pendência) e o estorno de novo (404 = apagado) resolvem.
            logger.LogWarning(e, "Resultado desconhecido ao apagar o esboço {DraftEntry} do documento {Key}.", draftEntry,
                invoice.Key);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry, e.Message);
            throw new DefaultException(DeleteUnknownMessage);
        }
        catch (Exception e)
        {
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, e.Message);
            throw;
        }

        if (ambiguous is { } conversion)
            await EnsureNotConvertedMeanwhileAsync(invoice, requestKey, draftEntry, conversion.Reference, kind);

        // Depois de TODA exclusão: a efetivação pode ter terminado no SAP entre a conferência e o DELETE (que apaga até
        // esboço já efetivado, 204). Achou nota pelo draftKey → recusa; o rollback do chamador mantém o esboço no
        // documento e a sincronização adota a nota pelo draftKey.
        await EnsureNoInvoiceAfterDeleteAsync(invoice, requestKey, draftEntry, kind);

        invoice.SapDraftEntry = null;

        // A pendência "o esboço não existe mais" (sincronização, B12) é resolvida justamente por este estorno/
        // cancelamento/exclusão. Só ela (e a do esboço fechado fora do Siagro): outra pendência do documento fica.
        if (invoice.SapCancelPending && SapInvoiceSyncService.IsDraftPendency(invoice.SapCancelPendingReason))
        {
            invoice.SapCancelPending = false;
            invoice.SapCancelPendingReason = null;
            invoice.SapCancelDetectedAt = null;
        }

        await db.SaveChangesAsync();
        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, draftEntry: draftEntry);

        // Só agora, com a nota procurada DEPOIS da exclusão e não achada: a efetivação incerta não aconteceu (e não
        // acontece mais). Sem isso o pedido Unknown travaria o próximo estorno do documento reconfirmado, cujo esboço
        // novo tem outra referência.
        if (ambiguous is { } closed)
            await CloseQuietlyAsync(closed.Key, SapRequestStatus.Failed, draftEntry,
                $"Esboço {draftEntry} apagado no SAP ainda aberto: a efetivação não aconteceu.");
    }

    public const string ConversionUnconfirmedMessage =
        "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de estornar, cancelar ou excluir.";

    public const string ConvertedInvoiceExistsMessage = "A nota fiscal deste documento já existe no SAP: use Atualizar situação.";

    public const string TransmittingMessage = "A NF-e deste documento está sendo transmitida. Aguarde e tente de novo.";

    public const string LockUnavailableMessage = "Não foi possível obter a trava de emissão deste documento. Tente de novo.";

    public const string DraftClosedOutsideMessage =
        "O esboço deste documento foi fechado no SAP fora do Siagro: confira no SAP se a nota foi lançada antes de " +
        "estornar, cancelar ou excluir.";

    public const string DeleteUnknownMessage = "O SAP não respondeu ao apagar o esboço. Use Atualizar situação e tente de novo.";

    /// <summary>
    /// R24: a nota nascida do esboço, pelo <c>draftKey</c> da tabela do tipo (<c>OINV</c>; <c>ORIN</c> para a nota de crédito
    /// da devolução), no banco da própria empresa, sem Service Layer. Achou → "já existe no SAP"; a leitura falhou → nada se
    /// apaga. Sem a leitura (STANDALONE, testes antigos), não confere.
    /// </summary>
    private async Task EnsureNoInvoiceByDraftKeyAsync(SalesInvoice invoice, int draftEntry, SapMarketingDocument kind)
    {
        if (draftKeyLookup is null)
            return;

        SapDocumentResult? converted;
        try
        {
            converted = await draftKeyLookup.FindByDraftKeyAsync(kind, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar pelo draftKey a nota do esboço {DraftEntry} do documento {Key}.",
                draftEntry, invoice.Key);
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (converted is null)
            return;

        logger.LogError("Esboço {DraftEntry} do documento {Key} já virou a nota {DocEntry} no SAP (draftKey); nada apagado.",
            draftEntry, invoice.Key, converted.DocEntry);
        throw new DefaultException(ConvertedInvoiceExistsMessage);
    }

    private async Task EnsureNoInvoiceAfterDeleteAsync(SalesInvoice invoice, Guid deleteRequestKey, int draftEntry,
        SapMarketingDocument kind)
    {
        if (draftKeyLookup is null)
            return;

        SapDocumentResult? converted;
        try
        {
            converted = await draftKeyLookup.FindByDraftKeyAsync(kind, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} apagado, mas a busca da nota pelo draftKey falhou.", draftEntry);
            await CloseQuietlyAsync(deleteRequestKey, SapRequestStatus.Unknown, draftEntry,
                $"{ConversionUnconfirmedMessage} (busca da nota pelo draftKey depois da exclusão falhou: {e.Message})");
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (converted is null)
            return;

        logger.LogError("Esboço {DraftEntry} virou a nota {DocEntry} antes da exclusão (draftKey); estorno recusado.",
            draftEntry, converted.DocEntry);
        await CloseQuietlyAsync(deleteRequestKey, SapRequestStatus.Failed, draftEntry,
            $"O esboço {draftEntry} já tinha virado a nota {converted.DocEntry} no SAP (draftKey).");
        throw new DefaultException(ConvertedInvoiceExistsMessage);
    }

    /// <summary>Nota fiscal informada à mão (número ou chave) — R18: fora do envio ao SAP pelo Siagro.</summary>
    public static bool HasManualTaxDocument(SalesInvoice invoice) =>
        !string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) || !string.IsNullOrWhiteSpace(invoice.ChaveNFe);

    /// <summary>
    /// R19: a situação do esboço pelo DocEntry, sem depender do texto do <c>Comments</c>. Esboço FECHADO no SAP: se a nota
    /// é achada pela referência, "já existe no SAP"; se não (nem pelo draftKey, conferido antes), foi fechado fora do
    /// Siagro — apagar devolveria o documento a Pendente sem saber o que houve no SAP. Inexistente (404) ou aberto: a
    /// exclusão segue como sempre. Sem resposta do SAP, nada se apaga.
    /// </summary>
    private async Task EnsureDraftNotClosedOutsideAsync(SalesInvoice invoice, int draftEntry, string? draftReference,
        SapMarketingDocument kind)
    {
        SapDraftState state;
        try
        {
            state = await sap.GetDraftStateAsync(draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao ler a situação do esboço {DraftEntry} do documento {Key}.", draftEntry, invoice.Key);
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (state != SapDraftState.Closed)
            return;

        SapDocumentResult? converted = null;
        if (draftReference is not null)
        {
            try
            {
                converted = await FindDocumentAsync(kind, draftReference, invoice.CardCode!);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Esboço {DraftEntry} fechado no SAP; a busca da nota {Reference} falhou.", draftEntry,
                    draftReference);
                throw new DefaultException(ConversionUnconfirmedMessage);
            }
        }

        if (converted is not null)
            throw new DefaultException(ConvertedInvoiceExistsMessage);

        logger.LogError("Esboço {DraftEntry} do documento {Key} fechado no SAP sem nota achada pela referência {Reference}.",
            draftEntry, invoice.Key, draftReference);
        throw new DefaultException(DraftClosedOutsideMessage);
    }

    /// <summary>
    /// Tempo mínimo desde a última gravação do pedido de efetivação incerto para aceitar "esboço aberto ⇒ a efetivação
    /// não aconteceu". Unknown costuma ser timeout do lado do Siagro e Pending uma queda no meio da chamada: a Service
    /// Layer pode ainda estar rodando o <c>SaveDraftToDocument</c> (lento com o add-on fiscal).
    /// </summary>
    public static readonly TimeSpan ConversionSettleTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// O pedido já passou do <see cref="ConversionSettleTime"/>? As datas do pedido são gravadas na hora local
    /// (<c>DateTime.Now</c>); o "agora" vem do relógio na mesma hora local.
    /// </summary>
    internal static bool HasSettled(SapDocumentRequest request, TimeProvider clock) =>
        clock.GetLocalNow().DateTime - (request.UpdatedAt ?? request.CreatedAt) >= ConversionSettleTime;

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
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            throw new DefaultException(TransmittingMessage);
        }
        catch (Exception e)
        {
            // Falha de conexão/SQL ao abrir a trava: mensagem de negócio, nunca a SqlException crua.
            logger.LogError(e, "Falha ao obter a trava de emissão do documento {Key}.", key);
            throw new DefaultException(LockUnavailableMessage);
        }
    }

    /// <summary>
    /// Última efetivação do documento pendente ou incerta (timeout, busca sem resultado, queda antes de gravar): a nota
    /// pode existir no SAP com o documento ainda sem <c>SapDocEntry</c>. O SAP apaga o esboço já efetivado sem reclamar (204,
    /// conferido em 27/11/2026; 404 também conta como sucesso), o documento voltaria a Pendente e a reconfirmação criaria
    /// OUTRO esboço — duas notas. Efetivação recusada
    /// (Failed) é recusa definitiva do SAP e não trava.
    /// <list type="bullet">
    /// <item>Pedido de um esboço ANTERIOR (outra referência): se existir nota para aquela referência, recusa (alguém
    /// precisa resolver); sem nota, não trava o esboço atual.</item>
    /// <item>Pedido do esboço atual: só segue com o pedido mais velho que <see cref="ConversionSettleTime"/> e a busca
    /// da nota pela referência dele bem-sucedida e vazia — a Service Layer lê o mesmo banco da empresa, então passado o
    /// tempo mínimo "sem nota" é "não efetivou", com o esboço aberto ou não (apagado à mão no SAP, ou por uma tentativa
    /// anterior cuja conferência falhou). Devolve o pedido para a conferência depois da exclusão.</item>
    /// </list>
    /// </summary>
    private async Task<SapDocumentRequest?> EnsureNoAmbiguousConversionAsync(SalesInvoice invoice, int draftEntry,
        string? draftReference, SapMarketingDocument kind)
    {
        var last = await log.LastAsync(invoice.Key, SapRequestOperation.ConvertDraft, TypeOf(kind));
        if (last is null || last.Status is not (SapRequestStatus.Pending or SapRequestStatus.Unknown))
            return null;

        var earlierDraft = draftReference is not null && last.Reference != draftReference;

        SapDocumentResult? converted;
        try
        {
            // A referência do próprio pedido incerto: é a que o SAP copiou para a nota, se ela existir.
            converted = await FindDocumentAsync(kind, last.Reference, invoice.CardCode!);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir a efetivação incerta {Reference} do documento {Key}.", last.Reference, invoice.Key);
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (converted is not null)
            throw new DefaultException(ConvertedInvoiceExistsMessage);

        // Esboço anterior, sem nota da referência dele: o esboço atual é outro e a efetivação incerta não o tocou.
        if (earlierDraft)
            return null;

        // Pedido recente: a Service Layer pode ainda estar rodando o SaveDraftToDocument (esboço aberto não prova nada).
        // Passado o tempo mínimo, sem nota = não efetivou; a exclusão segue (404 = sucesso se o esboço já sumiu) e a nota
        // é procurada de novo depois dela.
        if (!HasSettled(last, clock ?? TimeProvider.System))
            throw new DefaultException(ConversionUnconfirmedMessage);

        return last;
    }

    /// <summary>
    /// Depois da exclusão do esboço com efetivação incerta: a efetivação pode ter terminado antes do DELETE (que então
    /// respondeu 404 = sucesso). Procura a nota de novo pela mesma referência; achou, recusa — o rollback do chamador
    /// mantém o documento com o esboço, e o pedido de efetivação continua Unknown para o "Transmitir", o "Atualizar
    /// situação" e a sincronização adotarem a nota.
    /// </summary>
    private async Task EnsureNotConvertedMeanwhileAsync(SalesInvoice invoice, Guid deleteRequestKey, int draftEntry,
        string conversionReference, SapMarketingDocument kind)
    {
        SapDocumentResult? converted;
        try
        {
            converted = await FindDocumentAsync(kind, conversionReference, invoice.CardCode!);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} apagado, mas a conferência da nota {Reference} falhou.", draftEntry,
                conversionReference);
            await CloseQuietlyAsync(deleteRequestKey, SapRequestStatus.Unknown, draftEntry,
                $"{ConversionUnconfirmedMessage} (busca da nota depois da exclusão falhou: {e.Message})");
            throw new DefaultException(ConversionUnconfirmedMessage);
        }

        if (converted is null)
            return;

        logger.LogError("Esboço {DraftEntry} efetivado na nota {DocEntry} antes da exclusão; estorno recusado.",
            draftEntry, converted.DocEntry);
        await CloseQuietlyAsync(deleteRequestKey, SapRequestStatus.Failed, draftEntry,
            $"O esboço {draftEntry} já tinha virado a nota {converted.DocEntry} no SAP: nada foi apagado.");
        throw new DefaultException(ConvertedInvoiceExistsMessage);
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
            logger.LogError(e, "{Undone}, mas o esboço {DraftEntry} do documento {Key} não foi apagado no SAP.",
                Undone(created.Kind), created.DraftEntry, invoice.Key);
            await CloseQuietlyAsync(created.RequestKey, SapRequestStatus.Succeeded, created.DraftEntry,
                $"{Undone(created.Kind)}, mas o esboço {created.DraftEntry} não foi apagado no SAP: {e.Message}");
            return;
        }

        invoice.SapDraftEntry = null;
        logger.LogWarning("{Undone}: esboço {DraftEntry} do documento {Key} apagado no SAP.", Undone(created.Kind),
            created.DraftEntry, invoice.Key);
        await CloseQuietlyAsync(created.RequestKey, SapRequestStatus.Failed, created.DraftEntry,
            $"{Undone(created.Kind)}: esboço {created.DraftEntry} apagado no SAP.");
    }

    private static string Undone(SapMarketingDocument kind) =>
        kind == SapMarketingDocument.CreditMemo ? "Confirmação da devolução desfeita" : "Faturamento desfeito";

    /// <summary>
    /// Nota (de saída ou de crédito) pela referência. A nota de saída segue pelo método de sempre do cliente (os
    /// clientes de teste antigos só implementam esse).
    /// </summary>
    private Task<SapDocumentResult?> FindDocumentAsync(SapMarketingDocument kind, string reference, string? cardCode) =>
        kind == SapMarketingDocument.Invoice
            ? sap.FindInvoiceByReferenceAsync(reference, cardCode)
            : sap.FindDocumentByReferenceAsync(kind, reference, cardCode);

    /// <summary>
    /// Venda de origem da devolução, só quando emitida pelo Siagro no SAP (esboço e nota): é a nota de saída em que a
    /// nota de crédito se baseia. Fora disso, nula (a devolução fica sem esboço).
    /// </summary>
    private async Task<SalesInvoice?> IssuedOriginAsync(SalesInvoice returnInvoice)
    {
        if (returnInvoice.SalesInvoiceOriginKey is not { } originKey)
            return null;

        var origin = await db.Context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == originKey);
        return origin is { SapDraftEntry: not null, SapDocEntry: not null } ? origin : null;
    }

    /// <summary>NF citada pelo complemento de valor (a nota original). Sem ela, não há como citar: recusa.</summary>
    private async Task<SalesInvoice> CitedOriginAsync(SalesInvoice complement)
    {
        var origin = complement.SalesInvoiceOriginKey is { } originKey
            ? await db.Context.SalesInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == originKey)
            : null;
        return origin ?? throw new DefaultException("O complemento não tem a NF citada.");
    }

    /// <summary>Linhas da nota de saída no SAP (INV1): o <c>BaseLine</c> de cada linha da nota de crédito.</summary>
    private async Task<IReadOnlyList<SapInvoiceLineRef>> OriginLinesAsync(int docEntry)
    {
        var sapContext = sapErp ?? throw new InvalidOperationException("SapErpDbContext não registrado (modo SAPB1).");
        try
        {
            return await sapContext.SapInvoiceLines.AsNoTracking()
                .Where(l => l.DocEntry == docEntry)
                .OrderBy(l => l.LineNum)
                .Select(l => new SapInvoiceLineRef(l.LineNum, l.ItemCode, l.Quantity))
                .ToListAsync();
        }
        catch (Exception e) when (e is System.Data.Common.DbException or TimeoutException)
        {
            logger.LogError(e, "Falha ao ler as linhas da nota {DocEntry} no SAP.", docEntry);
            throw new DefaultException(SapReadFailedMessage);
        }
    }

    /// <summary>Timeout na criação: adota o esboço achado pela referência; sem ele, recusa sem repetir a criação.</summary>
    /// <param name="laterLookup">O esboço será procurado de novo pela próxima tentativa (o "Transmitir" da devolução):
    /// texto de aguardar. Na confirmação, nada procura depois: texto de conferir no SAP e refazer.</param>
    private async Task<SapDocumentResult> FindByReferenceAsync(Guid requestKey, string reference, string cardCode,
        SapMarketingDocument kind, bool laterLookup)
    {
        var timeout = kind != SapMarketingDocument.CreditMemo ? TimeoutMessage
            : laterLookup ? ReturnTimeoutMessage : ReturnConfirmTimeoutMessage;
        SapDocumentResult? found;
        try
        {
            found = kind == SapMarketingDocument.Invoice
                ? await sap.FindDraftByReferenceAsync(reference, cardCode)
                : await sap.FindDraftByReferenceAsync(reference, cardCode, kind);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao procurar o esboço {Reference} no SAP.", reference);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown,
                error: $"{timeout} A busca pela referência também falhou: {e.Message}");
            throw new DefaultException(timeout);
        }

        if (found is null)
        {
            // Unknown, não Failed: um POST lento ainda pode criar o esboço depois desta busca.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, error: timeout);
            throw new DefaultException(timeout);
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
