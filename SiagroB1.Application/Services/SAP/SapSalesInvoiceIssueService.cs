using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// "Transmitir NF-e" em SAPB1 (GAC-1226 parte B, spec §8.5): efetiva o esboço do documento em nota no SAP pela Service
/// Layer. O add-on fiscal do SAP (InvOne) transmite a nota à SEFAZ sozinho; a situação volta pela sincronização.
/// <para>
/// A devolução marcada para nota (GAC-1226 fatia 2) passa pelo MESMO fluxo: o esboço dela é de nota de crédito, e toda
/// busca vai à entidade/tabela do tipo (<c>CreditNotes</c>/<c>ORIN</c>) e aos pedidos do tipo
/// <see cref="SapRequestDocumentType.SalesReturn"/>. O tipo é decidido por <see cref="SapDocumentRequestLog.DocumentKindOf"/>,
/// o mesmo que criou o esboço. A trava de emissão é a mesma (<c>AcquireEmissionLockAsync(Key)</c>, recurso
/// <c>nfe:{Key}</c>): quem troca o esboço da devolução precisa tomá-la também.
/// </para>
/// </summary>
/// <remarks>
/// <b>Uma efetivação a mais é uma NF-e a mais na base do cliente.</b> Por isso:
/// <list type="bullet">
/// <item>a trava de emissão do documento (a mesma <c>sp_getapplock</c> do STANDALONE) segura o duplo clique: duas
/// requisições simultâneas nunca chegam juntas à efetivação;</item>
/// <item>a efetivação responde 204 sem corpo: a nota é achada pela referência que o SAP copiou do <c>Comments</c> do
/// esboço — a mesma do pedido que criou o esboço;</item>
/// <item>se o último pedido de efetivação do documento não terminou em <c>Succeeded</c> (pendente de uma queda,
/// incerto ou recusado), a nota é procurada (pela referência e pelo draftKey) ANTES de efetivar de novo e, achada, é
/// adotada sem nova efetivação; não achada depois de um pedido pendente/incerto, espera o tempo mínimo e só efetiva de
/// novo se o esboço continua ABERTO no SAP; se a própria busca falhar, nada é efetivado;</item>
/// <item>o documento é lido do banco só DEPOIS da trava (a requisição tem escopo próprio, nada rastreado antes): o
/// estorno/cancelamento/exclusão, que tomam a mesma trava para apagar o esboço, nunca correm junto;</item>
/// <item>a nota deixada por uma tentativa anterior é adotada ANTES da conferência da data (no dia seguinte a tela não
/// pode mandar estornar com a nota viva no SAP); a data só vale para uma efetivação NOVA;</item>
/// <item><b>o SAP NÃO recusa efetivar esboço já efetivado</b> (conferido na base de teste em 27/11/2026: o
/// <c>SaveDraftToDocument</c> sobre esboço <c>bost_Close</c> responde 204 e cria uma SEGUNDA nota, com o mesmo draftKey).
/// Por isso, imediatamente antes de TODA efetivação: a nota é procurada pelo <c>OINV.draftKey</c> (achou, adota) e o
/// esboço é lido pelo DocEntry — só efetiva se estiver ABERTO; fechado sem nota achada recusa ("fechado no SAP fora do
/// Siagro"), inexistente recusa ("não tem esboço"), sem resposta recusa ("não confirmou").</item>
/// </list>
/// <para>
/// Sem transação de negócio: a gravação no Siagro é a atualização de uma linha só, num <c>SaveChanges</c> só, depois
/// das chamadas ao SAP (como no STANDALONE, que também grava sem transação). Segurar uma transação aberta durante as
/// chamadas HTTP só travaria a linha sem proteger nada — o SAP não desfaz a nota com o rollback do Siagro. O que
/// protege a queda entre a resposta do SAP e a gravação é o pedido, que fica não-<c>Succeeded</c> e faz a próxima
/// tentativa adotar a nota.
/// </para>
/// </remarks>
public class SapSalesInvoiceIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, TimeProvider clock, ILogger<SapSalesInvoiceIssueService> logger,
    NfeNumberReservationService emissionLock, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    ISalesInvoiceErpDraft? basedDraft = null) : ISalesInvoiceNfeIssuer
{
    public const string NoDraftMessage = "Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.";

    /// <summary>
    /// Devolução sem esboço da nota de crédito que o Siagro não conseguiu recriar. Não manda estornar (a devolução de recusa
    /// de carga não estorna) nem registrar a recusa de novo: o "Transmitir" recria o esboço (revisão final D1).
    /// </summary>
    public const string ReturnNoDraftMessage =
        "Esta devolução não tem esboço da nota de crédito no SAP: use Transmitir NF-e (o Siagro recria o esboço) ou " +
        "informe a nota do cliente.";
    public const string AlreadyIssuedMessage = "A nota fiscal deste documento já existe no SAP.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de transmitir de novo.";
    public const string UnconfirmedReturnMessage = "Confirme a devolução antes de transmitir.";
    public const string SentReason = "Nota enviada ao SAP. Aguardando autorização.";

    public const string ManualTaxDocumentMessage =
        "Este documento tem nota fiscal informada à mão e não é transmitido pelo Siagro.";

    public const string SaveFailedMessage =
        "A nota foi criada no SAP, mas o Siagro não conseguiu gravá-la no documento. Transmita de novo para concluir: " +
        "a nota existente é adotada, sem criar outra.";

    public bool RequiresSeries => false;

    public async Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series)
    {
        // Antes de ler o documento: a segunda requisição de um duplo clique leria o documento ainda sem a nota.
        await using var _ = await emissionLock.AcquireEmissionLockAsync(key);

        // Com as linhas: a adoção compara o total da nota do SAP com o do documento.
        var invoice = await db.Context.SalesInvoices.Include(i => i.Items).FirstOrDefaultAsync(i => i.Key == key)
            ?? throw new NotFoundException("Documento de saída não encontrado.");

        await EnsurePreconditionsAsync(invoice);

        // Devolução (revisão final D1): o esboço é garantido baseado e de hoje antes de efetivar.
        if (KindOf(invoice) == SapMarketingDocument.CreditMemo)
            return await IssueReturnAsync(invoice, userName);

        var draftEntry = invoice.SapDraftEntry!.Value;

        var reference = await log.FindDraftReferenceAsync(invoice.Key, draftEntry, TypeOf(invoice))
            ?? throw new DefaultException(NoDraftMessageFor(invoice));

        // Esboço da nota do CLIENTE ("Informar Nota Fiscal" interrompido no meio): efetivá-lo aqui daria à nota do cliente
        // o tratamento de NF-e própria (aguardar o add-on, que não a transmite). Só o "Informar" o conclui.
        if (SapDocumentRequestLog.IsExternalReference(reference))
            throw new DefaultException(ExternalDraftMessage);

        // A data só vale para uma efetivação NOVA (a adoção da nota de uma tentativa anterior não depende do dia).
        var (requestKey, found) = await ConvertDraftAsync(invoice, draftEntry, reference, userName,
            EnsureNewConversionAllowedAsync);

        return await StoreAsync(invoice, requestKey, draftEntry, found, userName);
    }

    public const string ExternalDraftMessage =
        "Esta devolução tem a nota do cliente em lançamento no SAP: conclua pelo Informar Nota Fiscal.";

    public const string ReturnDeleteUnconfirmedMessage =
        "O SAP não respondeu ao apagar o esboço da nota de crédito. Aguarde alguns minutos e transmita de novo.";

    public const string ReturnCreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da nota de crédito. Aguarde alguns minutos e transmita de novo.";

    /// <summary>
    /// "Transmitir NF-e" da devolução acompanhada (revisão final D1). O esboço nasce na confirmação com o <c>DocDate</c> da
    /// devolução, e a devolução de recusa não estorna: exigir "data do documento = hoje" a travaria para sempre no dia
    /// seguinte. Por isso, sob a mesma trava e com a mesma troca do "Informar" (<see cref="SapSalesReturnDraftSwap"/>), o
    /// esboço é garantido BASEADO e de HOJE antes de efetivar:
    /// <list type="bullet">
    /// <item>baseado aberto de hoje → efetiva;</item>
    /// <item>baseado aberto de outro dia, externo aberto (Informar que falhou), aberto sem referência → apagado (com a
    /// nota procurada de novo depois do DELETE) e trocado por um baseado com <c>DocDate</c>/<c>TaxDate</c>/<c>DocDueDate</c>
    /// = hoje, que é efetivado;</item>
    /// <item>sem esboço (queda no meio de uma troca, esboço sumido) → cria o baseado de hoje e efetiva;</item>
    /// <item>esboço que já virou nota de crédito → adotado se é o baseado (a NF-e própria); recusado se é o externo (a nota
    /// do cliente se conclui pelo Informar). Nunca apagado e recriado.</item>
    /// </list>
    /// O <c>InvoiceDate</c> da devolução no Siagro não muda: vale a data do esboço. A venda não passa por aqui.
    /// </summary>
    private async Task<NfeIssueOutcomeDto> IssueReturnAsync(SalesInvoice invoice, string userName)
    {
        var swap = new SapSalesReturnDraftSwap(db, sap, log, this, basedDraft, clock, logger,
            new SapSalesReturnDraftSwap.Texts(UnconfirmedMessage, ReturnDeleteUnconfirmedMessage,
                ReturnCreateUnconfirmedMessage));
        var today = BrasiliaToday(clock);

        // Criação incerta de uma tentativa anterior (esboço sem ponteiro): achada antes de qualquer outra criação.
        await swap.AdoptPendingCreatedDraftAsync(invoice);

        if (invoice.SapDraftEntry is not null)
        {
            var current = await swap.ProbeCurrentAsync(invoice);

            if (current.Existing?.Found is { } found)
                return await AdoptReturnDocumentAsync(invoice, current.DraftEntry, current.Reference,
                    current.Existing.RequestKey, found, userName);

            if (current.Existing is { DraftState: SapDraftState.Open } open && IsBasedDraftOf(current.Reference, invoice, today))
            {
                var (requestKey, converted) = await ConvertProbedAsync(invoice, current.DraftEntry, current.Reference!,
                    userName, open, EnsureReturnConversionAllowedAsync);
                return await StoreAsync(invoice, requestKey, current.DraftEntry, converted, userName);
            }

            // Troca: tudo o que pode recusar sem o SAP vem ANTES do DELETE (rodada residual R1) — venda de origem emitida
            // pelo Siagro, período do estoque fiscal, linhas do INV1 e a montagem do novo esboço. Recusa = esboço intacto.
            var prepared = await PrepareReturnDraftAsync(swap, invoice, today);
            if (await swap.ReleaseProbedAsync(invoice, current, userName) is { } previous)
                return await AdoptReturnDocumentAsync(invoice, previous.DraftEntry, previous.Reference, previous.RequestKey,
                    previous.Found, userName);

            return await CreateAndConvertReturnDraftAsync(swap, invoice, prepared, userName);
        }

        return await CreateAndConvertReturnDraftAsync(swap, invoice, await PrepareReturnDraftAsync(swap, invoice, today),
            userName);
    }

    /// <summary>As conferências e a montagem que antecedem toda criação do esboço baseado de hoje — sem gravar no SAP.</summary>
    private async Task<SapSalesInvoiceDraftService.PreparedDraft> PrepareReturnDraftAsync(SapSalesReturnDraftSwap swap,
        SalesInvoice invoice, DateOnly today)
    {
        await swap.IssuedOriginAsync(invoice);
        await EnsureReturnConversionAllowedAsync(invoice);
        return await swap.PrepareBasedDraftAsync(invoice, today);
    }

    private async Task<NfeIssueOutcomeDto> CreateAndConvertReturnDraftAsync(SapSalesReturnDraftSwap swap,
        SalesInvoice invoice, SapSalesInvoiceDraftService.PreparedDraft prepared, string userName)
    {
        var (draftEntry, reference) = await swap.CreateBasedDraftAsync(invoice, userName, prepared);

        var (newRequestKey, newFound) = await ConvertDraftAsync(invoice, draftEntry, reference, userName);
        return await StoreAsync(invoice, newRequestKey, draftEntry, newFound, userName);
    }

    /// <summary>
    /// Esboço baseado (não externo, com referência conhecida) cujo <c>DocDate</c> é <paramref name="today"/>: o datado
    /// pela referência (<see cref="SapDocumentRequestLog.DateOfReference"/>), o da confirmação pela data da devolução (a que
    /// <see cref="SapSalesReturnDraftBuilder.BuildBased"/> escreveu).
    /// </summary>
    private static bool IsBasedDraftOf(string? reference, SalesInvoice invoice, DateOnly today)
    {
        if (reference is null || SapDocumentRequestLog.IsExternalReference(reference))
            return false;

        var draftDate = SapDocumentRequestLog.DateOfReference(reference)
                        ?? (invoice.InvoiceDate is { } date ? DateOnly.FromDateTime(date) : null);
        return draftDate == today;
    }

    /// <summary>
    /// O esboço atual da devolução já virou nota de crédito. Baseado: é a NF-e própria — adotada como a efetivação faria.
    /// Externo: é a nota do cliente, que só o "Informar" conclui. Sem referência: não há como saber de qual se trata.
    /// </summary>
    private async Task<NfeIssueOutcomeDto> AdoptReturnDocumentAsync(SalesInvoice invoice, int draftEntry, string? reference,
        Guid? requestKey, SapDocumentResult found, string userName)
    {
        if (SapDocumentRequestLog.IsExternalReference(reference))
            throw new DefaultException(ExternalDraftMessage);
        if (reference is null)
            throw new DefaultException(SapSalesInvoiceDraftService.ConvertedInvoiceExistsMessage);

        var adoption = requestKey ?? await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference, userName,
            TypeOf(invoice));
        return await StoreAsync(invoice, adoption, draftEntry, found, userName);
    }

    /// <summary>
    /// Efetivação NOVA da devolução: só o período do estoque fiscal, NA DATA DE HOJE — a nota de crédito sai com a data do
    /// dia e é por ela que a devolução entra no estoque fiscal (como no STANDALONE). A regra "data do documento = hoje" não
    /// vale (D1). (A versão anterior conferia a data fiscal do documento, que na devolução sem nota é nula: não conferia nada.)
    /// </summary>
    private async Task EnsureReturnConversionAllowedAsync(SalesInvoice invoice)
    {
        var guard = new FiscalStockPeriodGuard(db);
        if (await guard.SalesMovesStockAsync(invoice.Key))
            await guard.EnsureOpenIfDatedAsync(invoice.BranchCode, BrasiliaToday(clock).ToDateTime(TimeOnly.MinValue));
    }

    /// <summary>
    /// Nota que existe (ou pode existir) no SAP para o esboço, sem efetivar nada: a de uma tentativa anterior incerta
    /// (<see cref="AdoptPreviousAsync"/>), a do <c>draftKey</c> ou, com o esboço fechado, a da referência. Sem nota:
    /// <paramref name="DraftState"/> diz se o esboço está aberto ou não existe. Recusa (sem efetivar) quando não dá para
    /// saber: pedido incerto recente, esboço fechado sem nota achada, falha de leitura.
    /// </summary>
    /// <param name="SettledUncertain">O último pedido de efetivação deste esboço ficou pendente/incerto e só foi superado
    /// porque passou o tempo mínimo sem nota achada. Quem APAGAR o esboço precisa procurar a nota de novo depois do DELETE
    /// (<see cref="FindAfterDeleteAsync"/>): o SAP apaga até esboço já efetivado.</param>
    internal sealed record ExistingDocument(Guid? RequestKey, SapDocumentResult? Found, SapDraftState DraftState,
        SapDocumentRequest? SettledUncertain = null);

    /// <summary>
    /// A sonda que antecede toda efetivação do esboço <paramref name="draftEntry"/>, também usada por quem precisa
    /// APAGAR o esboço com a trava de emissão já tomada (o "Informar Nota Fiscal" da devolução em SAPB1): só apaga o que
    /// ela devolve como aberto e sem nota.
    /// </summary>
    internal async Task<ExistingDocument> FindExistingDocumentAsync(SalesInvoice invoice, int draftEntry, string reference)
    {
        var (requestKey, found, settled) = await AdoptPreviousAsync(invoice, draftEntry, reference);
        if (found is not null)
            return new ExistingDocument(requestKey, found, SapDraftState.Closed);

        // P5: o SAP efetiva de novo um esboço já efetivado e cria a segunda nota. A nota pelo draftKey e a situação do
        // esboço decidem.
        var (byDraft, state) = await FindBeforeConvertingAsync(invoice, draftEntry, reference);
        return new ExistingDocument(null, byDraft, state, byDraft is null ? settled : null);
    }

    /// <summary>
    /// Depois de apagar um esboço cuja efetivação incerta foi superada pelo tempo mínimo
    /// (<see cref="ExistingDocument.SettledUncertain"/>): a efetivação pode ter terminado entre a sonda e o DELETE. A nota
    /// é procurada pelas mesmas fontes da sonda (referência na entidade do tipo e draftKey). Falha da busca → "não
    /// confirmou" (nada mais é gravado no SAP).
    /// </summary>
    internal async Task<SapDocumentResult?> FindAfterDeleteAsync(SalesInvoice invoice, int draftEntry, string reference)
    {
        try
        {
            return await FindByReferenceAsync(invoice, reference) ?? await FindByDraftKeyAsync(invoice, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} apagado, mas a busca da nota {Reference} depois da exclusão falhou.",
                draftEntry, reference);
            throw new DefaultException(UnconfirmedMessage);
        }
    }

    /// <summary>
    /// Depois de TODA exclusão do esboço (sem efetivação incerta a conferir): só o <c>draftKey</c> da tabela do tipo, como a
    /// venda faz depois de todo DELETE (<c>SapSalesInvoiceDraftService.EnsureNoInvoiceAfterDeleteAsync</c>) — a efetivação
    /// pode ter terminado no SAP entre a sonda e o DELETE. Sem a leitura do banco do SAP, nada. Falha → "não confirmou".
    /// </summary>
    internal async Task<SapDocumentResult?> FindByDraftKeyAfterDeleteAsync(SalesInvoice invoice, int draftEntry)
    {
        try
        {
            return await FindByDraftKeyAsync(invoice, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} apagado, mas a busca da nota pelo draftKey depois da exclusão falhou.",
                draftEntry);
            throw new DefaultException(UnconfirmedMessage);
        }
    }

    /// <summary>
    /// Núcleo guardado da efetivação (o mesmo do "Transmitir" e do "Informar Nota Fiscal" da devolução em SAPB1). Chamado
    /// com a trava de emissão do documento tomada. Adota a nota de uma tentativa anterior ou achada pelo draftKey/esboço
    /// fechado; senão, com o esboço ABERTO, roda <paramref name="beforeNewConversion"/>, abre o pedido, efetiva e acha a
    /// nota. Não grava nada no documento: quem chama grava a nota e fecha o pedido devolvido.
    /// </summary>
    internal async Task<(Guid RequestKey, SapDocumentResult Found)> ConvertDraftAsync(SalesInvoice invoice, int draftEntry,
        string reference, string userName, Func<SalesInvoice, Task>? beforeNewConversion = null) =>
        await ConvertProbedAsync(invoice, draftEntry, reference, userName,
            await FindExistingDocumentAsync(invoice, draftEntry, reference), beforeNewConversion);

    /// <summary>
    /// <see cref="ConvertDraftAsync"/> com a sonda (<see cref="FindExistingDocumentAsync"/>) já feita por quem chama — a
    /// devolução sonda o esboço uma vez para decidir entre efetivá-lo e trocá-lo (<see cref="IssueReturnAsync"/>).
    /// </summary>
    private async Task<(Guid RequestKey, SapDocumentResult Found)> ConvertProbedAsync(SalesInvoice invoice, int draftEntry,
        string reference, string userName, ExistingDocument existing, Func<SalesInvoice, Task>? beforeNewConversion)
    {
        if (existing.Found is { } found)
        {
            // Nota achada sem pedido de efetivação incerto (esboço efetivado no SAP fora do Siagro): o pedido registra a
            // adoção e quem chama o fecha com a nota.
            var adoption = existing.RequestKey ?? await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft,
                reference, userName, TypeOf(invoice));
            return (adoption, found);
        }

        if (existing.DraftState != SapDraftState.Open)
            throw new DefaultException(NoDraftMessageFor(invoice));

        if (beforeNewConversion is not null)
            await beforeNewConversion(invoice);

        var requestKey = await log.OpenAsync(invoice.Key, SapRequestOperation.ConvertDraft, reference, userName,
            TypeOf(invoice));
        return (requestKey, await ConvertAndFindAsync(invoice, requestKey, draftEntry, reference));
    }

    /// <summary>
    /// Imediatamente antes de efetivar: nota pelo <c>OINV.draftKey</c> (quando a leitura existe) → adota; senão o esboço
    /// pelo DocEntry: aberto → sem nota, estado aberto (a efetivação pode seguir); fechado → nota pela referência (achou,
    /// adota; não achou, recusa como "fechado fora do Siagro"); inexistente → sem nota, estado inexistente (quem efetiva
    /// recusa "não tem esboço"). Falha de leitura → nada é efetivado.
    /// </summary>
    private async Task<(SapDocumentResult? Found, SapDraftState State)> FindBeforeConvertingAsync(SalesInvoice invoice,
        int draftEntry, string reference)
    {
        SapDocumentResult? found = null;
        SapDraftState state;
        try
        {
            var byDraftKey = await FindByDraftKeyAsync(invoice, draftEntry);
            if (byDraftKey is not null)
                return (byDraftKey, SapDraftState.Closed);

            state = await sap.GetDraftStateAsync(draftEntry);
            if (state == SapDraftState.Closed)
                found = await FindByReferenceAsync(invoice, reference);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Falha ao conferir o esboço {DraftEntry} do documento {Key} antes de efetivar.", draftEntry,
                invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        switch (state)
        {
            case SapDraftState.Closed when found is not null:
                logger.LogWarning(
                    "Esboço {DraftEntry} do documento {Key} já efetivado na nota {DocEntry}: adotada, sem nova efetivação.",
                    draftEntry, invoice.Key, found.DocEntry);
                return (found, state);
            case SapDraftState.Closed:
                logger.LogError("Esboço {DraftEntry} do documento {Key} fechado no SAP sem nota achada; não efetivado.",
                    draftEntry, invoice.Key);
                throw new DefaultException(SapInvoiceSyncService.DraftClosedOutsideMessage);
            default:
                // Aberto ou inexistente: quem chama decide (efetivar só o aberto).
                return (null, state);
        }
    }

    /// <summary>
    /// Documento do SAP em que o documento nasce (nota de saída; nota de crédito para a devolução marcada). Decidido no
    /// mesmo lugar que o esboço (<see cref="SapDocumentRequestLog.DocumentKindOf"/>): o Transmitir procura onde o
    /// esboço foi criado.
    /// </summary>
    private static SapMarketingDocument KindOf(SalesInvoice invoice) => SapDocumentRequestLog.DocumentKindOf(invoice);

    /// <summary>Texto de "sem esboço" do tipo: a venda manda estornar; a devolução, cancelar ou informar a nota.</summary>
    private static string NoDraftMessageFor(SalesInvoice invoice) =>
        KindOf(invoice) == SapMarketingDocument.CreditMemo ? ReturnNoDraftMessage : NoDraftMessage;

    /// <summary>Tipo dos pedidos do documento: as consultas ao registro nunca misturam venda e devolução.</summary>
    private static SapRequestDocumentType TypeOf(SalesInvoice invoice) => SapDocumentRequestLog.TypeOf(KindOf(invoice));

    /// <summary>
    /// Nota pela referência do esboço: em <c>Invoices</c> para a venda (pela chamada de sempre), em <c>CreditNotes</c>
    /// para a devolução.
    /// </summary>
    private Task<SapDocumentResult?> FindByReferenceAsync(SalesInvoice invoice, string reference) =>
        KindOf(invoice) == SapMarketingDocument.CreditMemo
            ? sap.FindDocumentByReferenceAsync(SapMarketingDocument.CreditMemo, reference, invoice.CardCode!)
            : sap.FindInvoiceByReferenceAsync(reference, invoice.CardCode!);

    /// <summary>
    /// Nota pelo <c>draftKey</c> na tabela do tipo (<c>OINV</c> para a venda, <c>ORIN</c> para a devolução); sem a
    /// leitura (STANDALONE, testes antigos), nada.
    /// </summary>
    internal async Task<SapDocumentResult?> FindByDraftKeyAsync(SalesInvoice invoice, int draftEntry)
    {
        if (draftKeyLookup is null)
            return null;

        var found = await draftKeyLookup.FindByDraftKeyAsync(KindOf(invoice), draftEntry);
        if (found is not null)
            logger.LogWarning("Nota {DocEntry} do esboço {DraftEntry} (documento {Key}) achada pelo draftKey.",
                found.DocEntry, draftEntry, invoice.Key);
        return found;
    }

    private async Task EnsurePreconditionsAsync(SalesInvoice invoice)
    {
        // Devolução com a nota do cliente informada não transmite NF-e própria (GAC-1226 §6.4); antes de qualquer chamada.
        if (invoice.TaxDocumentIssuedByThirdParty)
            throw new DefaultException(SiagroB1.Application.Services.SalesInvoices.SalesReturnInformTaxDocumentService.AlreadyInformedMessage);

        if (!gate.IsSapB1 || !await gate.IsActiveAsync(invoice.BranchCode))
            throw new DefaultException($"A filial {invoice.BranchCode} não emite NF-e pelo Siagro.");

        // Em SAPB1 o esboço da nota de crédito da devolução só nasce na confirmação.
        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed && KindOf(invoice) == SapMarketingDocument.CreditMemo)
            throw new DefaultException(UnconfirmedReturnMessage);

        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException("Só documento Confirmado pode ter a NF-e transmitida: confirme o documento antes.");

        if (!await gate.IsActiveForDocumentAsync(invoice))
        {
            // Mesmos textos do STANDALONE para o tipo; o resto do alcance (documento de carga, Normal, sem devolução)
            // é da regra da filial.
            throw new DefaultException(invoice.TaxDocumentKind switch
            {
                TaxDocumentKind.Nfse => "Documento do tipo NFS não é transmitido como NF-e.",
                not TaxDocumentKind.Nfe => "Documento do tipo Outro não é transmitido como NF-e.",
                _ => $"A filial {invoice.BranchCode} não emite NF-e pelo Siagro.",
            });
        }

        if (invoice.SapDraftEntry is null)
        {
            // R18: nota digitada (faturado antes de ligar a filial, ou "Informar Nota Fiscal" no Pendente).
            if (SapSalesInvoiceDraftService.HasManualTaxDocument(invoice))
                throw new DefaultException(ManualTaxDocumentMessage);
            // Devolução sem esboço (queda no meio de uma troca, esboço sumido): o Transmitir cria o baseado de hoje (D1).
            if (KindOf(invoice) != SapMarketingDocument.CreditMemo)
                throw new DefaultException(NoDraftMessageFor(invoice));
        }

        // Em qualquer NfeStatus, inclusive Rejeitada: depois da nota no SAP, rejeição é tratada pelo Fiscal no SAP.
        if (invoice.SapDocEntry is not null || invoice.NfeStatus != NfeStatus.None)
            throw new DefaultException(AlreadyIssuedMessage);
    }

    /// <summary>Hoje em Brasília pelo relógio (o dia da NF-e e do lançamento no SAP).</summary>
    internal static DateOnly BrasiliaToday(TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), NfeIssueInputAssembler.BrasiliaZone).DateTime);

    /// <summary>Só para uma efetivação NOVA (a adoção da nota de tentativa anterior vem antes e não passa por aqui).</summary>
    private async Task EnsureNewConversionAllowedAsync(SalesInvoice invoice)
    {
        // Mesma conferência do STANDALONE (NfeIssueServiceBase): hoje em Brasília, e a data gravada no fuso do servidor
        // (o do relógio) convertida para Brasília. O texto é outro: em SAPB1 o Siagro não recalcula impostos.
        var brasilia = NfeIssueInputAssembler.BrasiliaZone;
        var today = BrasiliaToday(clock);
        DateOnly? invoiceDay = invoice.InvoiceDate is { } stored
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
                DateTime.SpecifyKind(stored, DateTimeKind.Unspecified), clock.LocalTimeZone, brasilia))
            : null;

        if (invoiceDay != today)
            throw new DefaultException(
                $"A data do documento ({invoiceDay:dd/MM/yyyy}) precisa ser a de hoje para transmitir a NF-e: " +
                "estorne a confirmação, altere a data e confirme de novo.");

        await new FiscalStockPeriodGuard(db).EnsureOpenAsync(invoice);
    }

    /// <summary>
    /// Último pedido de efetivação sem <c>Succeeded</c>: a nota pode existir no SAP sem estar no documento (queda
    /// entre a resposta e a gravação, timeout). Procura antes de efetivar; achou, adota pelo mesmo pedido.
    /// </summary>
    private async Task<(Guid? RequestKey, SapDocumentResult? Found, SapDocumentRequest? Settled)> AdoptPreviousAsync(
        SalesInvoice invoice,
        int draftEntry, string reference)
    {
        var previous = await log.LastAsync(invoice.Key, SapRequestOperation.ConvertDraft, TypeOf(invoice));
        // Pedido de um esboço anterior (outra referência) não diz nada sobre o esboço atual: a nota dele, se existisse,
        // teria recusado o estorno que apagou aquele esboço (SapSalesInvoiceDraftService.DeleteAsync).
        if (previous is null || previous.Status == SapRequestStatus.Succeeded || previous.Reference != reference)
            return (null, null, null);

        SapDocumentResult? found;
        try
        {
            // Pela referência e, sem nota por ela, pelo draftKey (o Comments pode ter sido editado no SAP).
            found = await FindByReferenceAsync(invoice, reference)
                    ?? await FindByDraftKeyAsync(invoice, draftEntry);
        }
        catch (Exception e)
        {
            // Sem saber se a nota existe, efetivar de novo poderia criar a segunda.
            logger.LogError(e, "Falha ao procurar a nota {Reference} do documento {Key} antes de efetivar de novo.",
                reference, invoice.Key);
            throw new DefaultException(UnconfirmedMessage);
        }

        if (found is null)
        {
            // Pendente/incerto sem nota achada não basta: o SAP pode estar atrasado ou ainda efetivando (esboço aberto só
            // prova que a efetivação não terminou AINDA). Mesmo tempo mínimo do estorno. Recusa (Failed) é definitiva.
            if (previous.Status != SapRequestStatus.Failed && !SapSalesInvoiceDraftService.HasSettled(previous, clock))
                throw new DefaultException(UnconfirmedMessage);

            // Passado o tempo mínimo e sem nota por nenhuma das fontes, a efetivação não aconteceu. Se pode efetivar de
            // novo quem decide é a situação do esboço pelo DocEntry, lida logo antes da efetivação
            // (FindBeforeConvertingAsync): aberto efetiva; fechado recusa como fechado fora do Siagro; inexistente manda
            // estornar (o estorno segue nesse caso e a reconfirmação cria outro esboço).
            // Pendente/incerto superado pelo tempo: quem apagar o esboço confere de novo depois do DELETE.
            return (null, null, previous.Status == SapRequestStatus.Failed ? null : previous);
        }

        logger.LogWarning("Nota {DocEntry} do documento {Key} adotada (referência {Reference}), sem nova efetivação.",
            found.DocEntry, invoice.Key, reference);
        return (previous.Key, found, null);
    }

    private async Task<SapDocumentResult> ConvertAndFindAsync(SalesInvoice invoice, Guid requestKey, int draftEntry,
        string reference)
    {
        try
        {
            await sap.ConvertDraftAsync(draftEntry);
        }
        catch (DefaultException e)
        {
            // Recusa definitiva do SAP (ex.: estoque insuficiente): nada foi efetivado. O documento segue Confirmado
            // com o esboço, e o erro fica no pedido para a tela mostrar.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Failed, draftEntry, error: e.Message);
            throw;
        }
        catch (Exception e)
        {
            // Timeout/queda (SapResultUnknownException) ou qualquer falha que não seja recusa: a nota pode ter sido
            // criada. Unknown faz a próxima tentativa procurar antes de efetivar.
            logger.LogWarning(e, "Resultado desconhecido ao efetivar o esboço {DraftEntry} ({Reference}).", draftEntry, reference);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry, error: $"{UnconfirmedMessage} ({e.Message})");
            throw new DefaultException(UnconfirmedMessage);
        }

        SapDocumentResult? found;
        try
        {
            found = await FindByReferenceAsync(invoice, reference)
                    ?? await FindByDraftKeyAsync(invoice, draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Esboço {DraftEntry} efetivado, mas a busca da nota {Reference} falhou.", draftEntry, reference);
            found = null;
        }

        if (found is null)
        {
            // A efetivação ACONTECEU (204): Unknown, nunca Failed — a próxima tentativa adota a nota, não efetiva.
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry,
                error: $"{UnconfirmedMessage} (esboço efetivado; nota ainda não localizada pela referência {reference})");
            throw new DefaultException(UnconfirmedMessage);
        }

        return found;
    }

    private async Task<NfeIssueOutcomeDto> StoreAsync(SalesInvoice invoice, Guid requestKey, int draftEntry,
        SapDocumentResult found, string userName)
    {
        // Mesma gravação da adoção pela sincronização ("Atualizar situação"): um lugar só.
        await WarnRepeatedNumberAsync(db.Context, invoice, found, logger);
        AdoptFoundInvoice(invoice, found, userName, logger, await InvoicesOfDraftAsync(invoice, draftEntry));

        try
        {
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            // A nota existe no SAP e o documento não a tem: o pedido fica Unknown (com a nota), e a próxima tentativa
            // a acha pela referência e adota — nunca efetiva de novo.
            logger.LogError(e, "Nota {DocEntry} criada no SAP, mas o documento {Key} não foi gravado.", found.DocEntry, invoice.Key);
            await CloseQuietlyAsync(requestKey, SapRequestStatus.Unknown, draftEntry, found.DocEntry,
                $"{SaveFailedMessage} ({e.Message})");
            throw new DefaultException(SaveFailedMessage);
        }

        // Quietly: o documento já tem a nota e é ele quem bloqueia uma nova transmissão; o pedido é só registro.
        await CloseQuietlyAsync(requestKey, SapRequestStatus.Succeeded, draftEntry, found.DocEntry);

        return NfeIssueOutcomeDto.From(invoice);
    }

    /// <summary>
    /// Todas as notas vivas do esboço pelo draftKey, para a conferência de duplicidade na adoção. A nota já existe e vai
    /// ser gravada: falha desta leitura só vai para o log (sem a conferência), nunca impede a adoção.
    /// </summary>
    private async Task<SapDraftKeyMatch?> InvoicesOfDraftAsync(SalesInvoice invoice, int draftEntry)
    {
        if (draftKeyLookup is null)
            return null;

        try
        {
            return await draftKeyLookup.FindAllByDraftKeyAsync(KindOf(invoice), draftEntry);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Nota do documento {Key} adotada sem conferir notas duplicadas do esboço {DraftEntry}.",
                invoice.Key, draftEntry);
            return null;
        }
    }

    /// <summary>Pendência de nota duplicada do esboço (prefixo estável; o texto varia com as notas).</summary>
    public static bool IsDuplicateInvoicesPendency(string? reason) => SapInvoicePendencies.IsDuplicateInvoices(reason);

    /// <summary>
    /// Grava no documento a nota achada no SAP pela referência do esboço ou pelo <c>OINV.draftKey</c>: a do "Transmitir" e
    /// a da adoção pela sincronização (esboço efetivado pelo SAP sem o Siagro saber). Só altera a entidade; quem chama grava.
    /// </summary>
    /// <remarks>
    /// A nota achada pode ser uma original já cancelada no SAP (a busca a devolve se for a única). Grava assim mesmo:
    /// com SapDocEntry, a sincronização acompanha o cancelamento (CancelAfterNfeAsync). Cancelar não é daqui.
    /// <para>
    /// Total da nota diferente do total do documento (as linhas precisam estar carregadas): grava assim mesmo — a nota
    /// existe — e marca a pendência para conferir no SAP. As limpezas automáticas de pendência comparam o próprio texto
    /// delas e não a tiram. Total desconhecido (DocTotal nulo no SAP): a conferência é pulada, com aviso no log.
    /// </para>
    /// <para>
    /// Mais de uma nota viva para o esboço (<paramref name="draftInvoices"/>, pelo draftKey): grava a achada e marca a
    /// pendência de duplicidade dizendo qual NF ficou e quais cancelar; ela vence a do total divergente (a conferência do
    /// total volta a rodar quando a duplicidade se resolve). Pendências pela regra de <see cref="SapInvoicePendencies"/>.
    /// </para>
    /// </remarks>
    internal static void AdoptFoundInvoice(SalesInvoice invoice, SapDocumentResult found, string userName, ILogger logger,
        SapDraftKeyMatch? draftInvoices = null)
    {
        // A pendência do esboço (sumiu / fechado fora do Siagro) é resolvida pela própria adoção — no Transmitir e na
        // sincronização. Sai ANTES da do total divergente, que, se houver, é gravada abaixo e fica.
        if (invoice.SapCancelPending && SapInvoiceSyncService.IsDraftPendency(invoice.SapCancelPendingReason))
        {
            invoice.SapCancelPending = false;
            invoice.SapCancelPendingReason = null;
            invoice.SapCancelDetectedAt = null;
        }

        var duplicate = invoice.SapDraftEntry is { } draftEntry
            ? SapInvoicePendencies.DuplicateReason(draftEntry, found.DocEntry, found.SequenceSerial, draftInvoices)
            : null;

        if (duplicate is not null)
        {
            logger.LogError("Nota {DocEntry} do SAP adotada no documento {Key}, mas há outras notas do mesmo esboço: {Reason}",
                found.DocEntry, invoice.Key, duplicate);
            SapInvoicePendencies.TrySet(invoice, duplicate, logger);
        }
        else if (found.TotalUnknown)
        {
            logger.LogWarning("Nota {DocEntry} do SAP adotada no documento {Key} sem total no SAP: total não conferido.",
                found.DocEntry, invoice.Key);
        }
        else if (Math.Abs(found.DocTotal - invoice.GrandTotal) > SapSalesInvoiceDraftService.TotalTolerance)
        {
            var reason = TotalMismatchMessage(found.DocTotal, invoice.GrandTotal);
            logger.LogWarning("Nota {DocEntry} do SAP adotada no documento {Key} com total divergente: {Reason}",
                found.DocEntry, invoice.Key, reason);
            SapInvoicePendencies.TrySet(invoice, reason, logger);
        }

        invoice.SapDocEntry = found.DocEntry;
        invoice.SapDocNum = found.DocNum;
        invoice.TaxDocumentNumber = found.SequenceSerial is { } serial ? SapTaxDocumentFormat.Number(serial) : null;
        invoice.TaxDocumentSeries = found.SeriesString is null ? null : SapTaxDocumentFormat.Series(found.SeriesString);
        invoice.NfeStatus = NfeStatus.Processing;
        invoice.NfeStatusCode = null;
        invoice.NfeStatusReason = SentReason;
        invoice.UpdatedBy = userName;
        invoice.UpdatedAt = DateTime.Now;
    }

    /// <summary>
    /// Pendência da nota do SAP com total diferente do documento. Mesma formatação da recusa do total do esboço
    /// (<c>C2</c> na cultura corrente, pt-BR no servidor).
    /// </summary>
    public static string TotalMismatchMessage(decimal sapTotal, decimal siagroTotal) =>
        $"O total da nota no SAP ({sapTotal:C2}) difere do total do documento ({siagroTotal:C2}): confira a nota no SAP.";

    /// <summary>
    /// Número repetido na filial não impede: a nota já existe no SAP e o documento tem de apontar para ela. A trava
    /// de duplicidade (SalesInvoiceTaxDocumentDuplicateGuard) é chamada por quem informa à mão, não no SaveChanges,
    /// então de propósito não é chamada aqui; só o aviso.
    /// </summary>
    internal static async Task WarnRepeatedNumberAsync(AppDbContext context, SalesInvoice invoice, SapDocumentResult found,
        ILogger logger)
    {
        var number = found.SequenceSerial is { } serial ? SapTaxDocumentFormat.Number(serial) : null;
        var series = found.SeriesString is null ? null : SapTaxDocumentFormat.Series(found.SeriesString);

        if (number is not null && series is not null && await context.SalesInvoices.AsNoTracking().AnyAsync(x =>
                x.BranchCode == invoice.BranchCode && x.TaxDocumentNumber == number && x.TaxDocumentSeries == series &&
                x.Key != invoice.Key && x.InvoiceStatus != InvoiceStatus.Cancelled && x.InvoiceStatus != InvoiceStatus.Returned))
        {
            logger.LogWarning("NF {Number} série {Series} da nota {DocEntry} do SAP já está em outro documento da filial {Branch}.",
                number, series, found.DocEntry, invoice.BranchCode);
        }
    }

    /// <summary>Fecha o pedido sem mascarar o erro original: falha do registro só vai para o log.</summary>
    private async Task CloseQuietlyAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null,
        int? docEntry = null, string? error = null)
    {
        try
        {
            await log.CloseAsync(requestKey, status, draftEntry, docEntry, error);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Não foi possível atualizar o pedido {RequestKey} ao SAP para {Status}.", requestKey, status);
        }
    }
}
