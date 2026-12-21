using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Situação de uma A/R Invoice no SAP (OINV) lida pela sincronização.</summary>
public class SapInvoiceStatus
{
    public int DocEntry { get; set; }
    public int? BranchId { get; set; }

    /// <summary>OINV.CANCELED: 'Y' cancelada, 'N' normal, 'C' é o documento de cancelamento.</summary>
    public string? Canceled { get; set; }

    /// <summary>OINV.Serial: número da NF-e.</summary>
    public int? Serial { get; set; }

    /// <summary>OINV.SeriesStr: série da NF-e.</summary>
    public string? SeriesStr { get; set; }
}

/// <summary>
/// Acompanha, no Siagro, o cancelamento no SAP das invoices vinculadas a documentos de saída (GAC-1226) e
/// preenche a chave de acesso dos documentos vinculados que nasceram sem ela. Só em SAPB1.
/// </summary>
/// <remarks>
/// O Hangfire dispara o job a cada minuto, por empresa; quem decide se o intervalo da empresa venceu é este
/// serviço (<see cref="SapIntegrationSettings"/>). Cada documento é tratado em escopo de DI PRÓPRIO: um
/// cancelamento que falha no meio deixa o contexto com entidades sujas e ele não pode ser reaproveitado.
/// <para>
/// Armadilha: escopo novo do <see cref="IServiceScopeFactory"/> NÃO herda a empresa do escopo da requisição (no
/// HTTP ela é só explícita, sem <see cref="CompanyAmbient"/>) e cairia no banco padrão. Todo escopo filho passa por
/// <see cref="RunInCompanyScopeAsync"/>, que repete a empresa (mesmo padrão do CompanyScopedJobRunner/CmaCompanyScope).
/// </para>
/// <para>
/// GAC-1226 parte B: o documento EMITIDO pelo Siagro (<c>SapDraftEntry</c> preenchido) segue ramos próprios — situação
/// da NF-e vinda do add-on (autorizada/rejeitada), cancelamento pelo caminho pós-NF-e (<c>CancelAfterNfeAsync</c>) e,
/// enquanto o esboço não foi efetivado, a adoção da nota criada no SAP ou a pendência do esboço que sumiu. O documento
/// do vínculo manual antigo (<c>SapDocEntry</c> sem <c>SapDraftEntry</c>) segue o código de antes, sem mudança. As
/// perguntas sobre o esboço vão pela Service Layer (<c>serviceLayer</c>/<c>requests</c>, opcionais): sem elas o ramo do
/// esboço e a limpeza de órfãos não rodam. Com a guarda de ambiente fechada (<c>WriteBlockReason</c>, ex.: CompanyDB
/// diferente do banco lido por SQL) também não: a Service Layer responderia pela outra empresa.
/// </para>
/// <para>
/// Esboço não efetivado cuja nota não é achada pela referência é procurado também pelo <c>OINV.draftKey</c> (R24,
/// <see cref="SapInvoiceDraftKeyLookup"/>, opcional): achou, adota igual. Sem nota por nenhuma das duas fontes (nem esboço
/// aberto pela referência), o esboço é lido pelo DocEntry (R19): fechado = fechado fora do Siagro sem nota (pendência
/// própria); inexistente = sumiu (pendência de estornar); aberto = o texto do <c>Comments</c> mudou, nada a fazer.
/// Conferido no SAP real em 27/11/2026: o esboço efetivado fica <c>bost_Close</c> e a nota guarda o draftKey.
/// </para>
/// <para>
/// GAC-1226 fatia 2: a devolução marcada nasce como NOTA DE CRÉDITO (<see cref="SapDocumentRequestLog.DocumentKindOf(SalesInvoice)"/>).
/// Os mesmos ramos valem para ela, escolhidos pelo tipo: CreditNotes/ORIN em vez de Invoices/OINV, pedidos do tipo
/// <c>SalesReturn</c>. A nota de crédito da nota do CLIENTE (esboço externo, referência "X") nunca segue os ramos da NF-e
/// própria: não é adotada pela sincronização, não consulta o add-on e não gera pendência de esboço.
/// </para>
/// </remarks>
public class SapInvoiceSyncService(
    AppDbContext context,
    SapErpDbContext sap,
    ISapFiscalDocumentSource fiscal,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<SapInvoiceSyncService> logger,
    ICompanyContext companyContext,
    ISapInvoiceSyncLock syncLock,
    ISapServiceLayerClient? serviceLayer = null,
    SapDocumentRequestLog? requests = null,
    SapServiceLayerOptions? serviceLayerOptions = null,
    SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapSalesInvoiceCancelService? siagroCancel = null,
    ITaxPlusApiClient? taxPlus = null)
{
    /// <summary>Resposta do "Sincronizar agora" quando outra execução da mesma empresa está em andamento.</summary>
    public const string BusyMessage = "Já existe uma sincronização em andamento. Tente novamente em instantes.";

    /// <summary>"Atualizar situação" quando outra edição gravou a carga (ou o documento) no meio: nada desta gravação ficou.</summary>
    public const string ConcurrentChangeMessage =
        "A carga ou o documento foi alterado por outra operação durante a atualização. Nada foi gravado: atualize de novo.";

    /// <summary>Resposta do "Sincronizar agora" quando a trava da empresa não pôde nem ser pedida (banco fora do ar).</summary>
    public const string LockUnavailableMessage = "Não foi possível iniciar a sincronização. Tente novamente em instantes.";

    /// <summary>Usuário gravado nos cancelamentos feitos pela sincronização.</summary>
    public const string SyncUser = "sap-sync";

    public const string NotIssuedBySiagroMessage =
        "Este documento não foi emitido pelo Siagro no SAP: não há situação a atualizar.";

    public const string SapUnavailableMessage = "Não foi possível consultar o SAP agora. Tente novamente em instantes.";

    /// <summary>Pendência do esboço não efetivado que não existe mais no SAP (nem virou nota).</summary>
    public const string VanishedDraftMessage =
        "O esboço deste documento não existe mais no SAP: estorne a confirmação e confirme de novo.";

    /// <summary>
    /// Pendência do esboço da NOTA DE CRÉDITO que não existe mais no SAP (devolução, GAC-1226 fatia 2). Não manda estornar
    /// nem recriar a recusa: o "Transmitir NF-e" recria o esboço (revisão final D1), ou a nota do cliente é informada (mesma
    /// família do texto do "Transmitir", <see cref="SapSalesInvoiceIssueService.ReturnNoDraftMessage"/>).
    /// </summary>
    public const string ReturnVanishedDraftMessage =
        "O esboço da nota de crédito desta devolução não existe mais no SAP: use Transmitir NF-e (o Siagro recria o " +
        "esboço) ou informe a nota do cliente.";

    /// <summary>
    /// Pendência da nota do CLIENTE lançada no SAP (nota de crédito do esboço externo, referência "X") sem a nota gravada no
    /// Siagro: o "Informar Nota Fiscal" parou entre a efetivação e a gravação. A sincronização não completa o Siagro sozinha
    /// (não sabe se o que o usuário digitou foi salvo); o próximo "Informar" com os mesmos dados conclui sem lançar de novo.
    /// </summary>
    public const string IncompleteCustomerNoteMessage =
        "A nota do cliente foi lançada no SAP, mas não foi concluída no Siagro: informe a nota novamente com os mesmos dados.";

    /// <summary>Pendência do esboço FECHADO no SAP sem nota achada pela referência (efetivado/fechado fora do Siagro).</summary>
    public const string DraftClosedOutsideMessage =
        "O esboço deste documento foi fechado no SAP fora do Siagro: localize a nota no SAP.";

    /// <summary>
    /// Pendências do esboço não efetivado (sumiu / fechado fora do Siagro): saem quando a situação se resolve (esboço
    /// achado aberto, nota adotada, esboço apagado pelo estorno). Comparação pelo texto exato: outra pendência fica.
    /// </summary>
    public static bool IsDraftPendency(string? reason) =>
        reason is VanishedDraftMessage or ReturnVanishedDraftMessage or LegacyReturnVanishedDraftMessage
            or DraftClosedOutsideMessage;

    /// <summary>Texto anterior de <see cref="ReturnVanishedDraftMessage"/> (até a rodada residual R4), ainda gravado em bancos de teste.</summary>
    private const string LegacyReturnVanishedDraftMessage =
        "O esboço da nota de crédito desta devolução não existe mais no SAP: cancele a devolução e registre a recusa de " +
        "novo, ou informe a nota do cliente.";

    /// <summary>Motivo gravado na autorização quando o add-on não informa um (texto do cStat 100 da SEFAZ).</summary>
    public const string AuthorizedReason = "Autorizado o uso da NF-e.";

    public const string RejectedWithoutReasonMessage = "NF-e rejeitada na SEFAZ. Veja o motivo no add-on fiscal do SAP.";

    /// <summary>
    /// Pendência quando só o add-on fiscal diz cancelada (R15): o DBInvOne é compartilhado com a empresa de teste, cópia da
    /// de produção (mesmo CNPJ, série, DocEntry e numeração), e a linha cancelada da outra empresa passa pela conferência
    /// da chave. Cancelar o documento automaticamente só com OINV.CANCELED = 'Y' da base da própria empresa. Texto neutro
    /// (vale para InvOne e TaxPlus); o nome da constante ficou o de antes.
    /// </summary>
    public const string InvOneOnlyCancelledMessage =
        "O add-on fiscal indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.";

    /// <summary>
    /// Texto anterior de <see cref="InvOneOnlyCancelledMessage"/>, ainda gravado em documentos antigos: continua
    /// reconhecido pela limpeza e pela prioridade (<see cref="SapInvoicePendencies"/>).
    /// </summary>
    public const string LegacyInvOneOnlyCancelledMessage =
        "O InvOne indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.";

    /// <summary>Pendência "cancelada só no add-on", no texto atual ou no anterior (comparação pelo texto exato).</summary>
    public static bool IsAddonOnlyCancelledPendency(string? reason) =>
        reason is InvOneOnlyCancelledMessage or LegacyInvOneOnlyCancelledMessage;

    /// <summary>Motivo do cancelamento da NF-e gravado quando a sincronização acompanha a nota cancelada no SAP.</summary>
    public const string CancelledInSapReason = "Cancelada no SAP";

    /// <summary>
    /// Fonte fiscal por nota (<see cref="ISapFiscalDocumentSource.QueriesPerDocument"/>): a rodada só pergunta pelas
    /// autorizadas há no máximo estes dias, contados de <c>NfeAuthorizedAt</c> (vínculo manual antigo: da data do
    /// documento). O cancelamento no SAP (OINV) continua lido para todas.
    /// </summary>
    public const int PerDocumentAuthorizedWindowDays = 7;

    /// <summary>Tamanho do lote de DocEntry nas consultas (limite de parâmetros).</summary>
    private const int ChunkSize = 1_000;

    private const int ReasonMaxLength = 500;
    private const int AccessKeyLength = 44;
    private const int ProtocolMaxLength = 20;

    /// <summary>Empresa da execução corrente, repetida em cada escopo filho.</summary>
    private CompanyInfo _company = null!;

    /// <param name="DraftEntry">Preenchido = documento emitido pelo Siagro (ramos novos); nulo = vínculo manual antigo.</param>
    /// <param name="PendingReason">Motivo da pendência <c>SapCancelPending</c>, quando marcada.</param>
    /// <param name="NfeAuthorizedAt">Autorização da NF-e (janela da fonte por nota, documento emitido).</param>
    /// <param name="InvoiceDate">Data do documento (janela da fonte por nota, vínculo manual antigo).</param>
    /// <param name="Kind">Documento do SAP em que o documento nasce (<see cref="SapDocumentRequestLog.DocumentKindOf(SalesInvoiceType, bool)"/>):
    /// nota de saída (OINV) ou, para a devolução marcada, nota de crédito (ORIN). O DocEntry de cada um é sequência própria.</param>
    /// <param name="CustomerNoteInformed">Devolução com a nota do cliente informada (<c>TaxDocumentIssuedByThirdParty</c>).</param>
    private sealed record LinkedInvoice(Guid Key, int DocEntry, InvoiceStatus Status, string? AccessKey, string? BranchCode,
        int? DraftEntry = null, NfeStatus NfeStatus = NfeStatus.None, string? TaxDocumentNumber = null,
        string? TaxDocumentSeries = null, string? PendingReason = null, DateTime? NfeAuthorizedAt = null,
        DateTime? InvoiceDate = null, SapMarketingDocument Kind = SapMarketingDocument.Invoice,
        bool CustomerNoteInformed = false)
    {
        public SapDocKey DocKey => new(Kind, DocEntry);

        /// <summary>
        /// Devolução cuja nota de crédito é a nota do CLIENTE (sequência externa, sem NF-e nossa): informada, ou ainda sem
        /// situação de NF-e — a nota de crédito da NF-e própria só entra no documento pela adoção, que já a põe em
        /// processamento (<c>AdoptFoundInvoice</c>); a do cliente nunca recebe situação de NF-e (Task 12). Nunca consulta a
        /// fonte fiscal nem segue os ramos de NF-e própria.
        /// </summary>
        public bool IsCustomerNote =>
            Kind == SapMarketingDocument.CreditMemo && (CustomerNoteInformed || NfeStatus == NfeStatus.None);
    }

    /// <summary>Documento do SAP pelo tipo e DocEntry: OINV e ORIN repetem DocEntry, nunca se misturam.</summary>
    private readonly record struct SapDocKey(SapMarketingDocument Kind, int DocEntry);

    /// <summary>
    /// Leitura do SAP e do add-on: <paramref name="Infos"/> (linha única, a de sempre) para o vínculo antigo e
    /// <paramref name="AllInfos"/> (todas as linhas) para o documento emitido pelo Siagro. Só a invoice presente nelas teve
    /// resposta do add-on: a não perguntada (fonte por nota, fora da janela) e a perguntada sem resposta (503, timeout,
    /// entidade não resolvida) ficam de fora.
    /// </summary>
    /// <param name="AddonUnanswered">Só na consulta na hora (<see cref="RefreshManyAsync"/>): o add-on de uma chamada por
    /// nota FALHOU numa nota (<see cref="ISapFiscalDocumentSource.LastFailedDocEntries"/>), e as seguintes nem foram
    /// perguntadas. "Não encontrada" é resposta.</param>
    private sealed record SapRead(
        Dictionary<SapDocKey, SapInvoiceStatus> Rows,
        Dictionary<SapDocKey, SapFiscalDocumentInfo> Infos,
        Dictionary<SapDocKey, IReadOnlyList<SapFiscalDocumentInfo>> AllInfos,
        bool AddonUnanswered = false);

    /// <summary>
    /// Documentos que <see cref="CheckLiveSiblingAsync"/> segurou nesta execução por haver outra nota viva do esboço (não
    /// pela busca que falhou). Só <see cref="RefreshManyAsync"/> lê; ele limpa ao começar.
    /// </summary>
    private readonly HashSet<Guid> _heldWithLiveSibling = [];

    /// <summary>Resposta de <see cref="RefreshManyAsync"/>.</summary>
    /// <param name="Answered">SAP e add-on responderam por todas as notas e toda nota cancelada no SAP terminou tratada:
    /// documento cancelado agora, marcado com a nota morta (agora ou antes) ou segurado pela outra nota viva do esboço.</param>
    /// <param name="HeldWithLiveSibling">Nota adotada cancelada no SAP com outra nota viva do mesmo esboço: o documento
    /// continua vivo, com a pendência gravada (§ "Hold" de <see cref="CheckLiveSiblingAsync"/>).</param>
    public sealed record RefreshManyResult(bool Answered, IReadOnlyList<Guid> HeldWithLiveSibling);

    /// <summary>Documento emitido pelo Siagro com esboço ainda não efetivado em nota.</summary>
    private sealed record DraftOnlyInvoice(Guid Key, int DraftEntry, SapMarketingDocument Kind = SapMarketingDocument.Invoice);

    /// <param name="ct">Cancelamento.</param>
    /// <param name="force">"Sincronizar agora": ignora o liga/desliga e o intervalo.</param>
    public async Task ExecuteAsync(CancellationToken ct, bool force = false)
    {
        // Sem empresa resolvida os escopos filhos cancelariam no banco padrão: melhor falhar.
        _company = companyContext.Current
                   ?? throw new InvalidOperationException(
                       "Sincronização das invoices do SAP sem empresa definida: não pode rodar no banco padrão.");

        // Manual x agendado da mesma empresa nunca ao mesmo tempo. O agendado volta no próximo minuto.
        IAsyncDisposable? acquired;
        try
        {
            acquired = await syncLock.TryAcquireAsync(_company.Code, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            // Banco da empresa fora do ar ao pedir a trava: o agendado pula sem carimbar a última execução (o
            // próximo minuto tenta de novo); o "Sincronizar agora" recebe mensagem de negócio, não o erro cru.
            logger.LogWarning(e, "Sincronização das invoices do SAP da empresa {Company}: trava indisponível; pulada.",
                _company.Code);
            if (force)
                throw new DefaultException(LockUnavailableMessage);
            return;
        }

        await using var held = acquired;
        if (held is null)
        {
            if (force)
                throw new DefaultException(BusyMessage);

            logger.LogInformation("Sincronização das invoices do SAP da empresa {Company} já em andamento; pulada.",
                _company.Code);
            return;
        }

        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync(ct);
        var now = clock.GetLocalNow().DateTime;

        if (!force && !IsDue(settings, now))
            return;

        var withServiceLayer = serviceLayer is not null && requests is not null;

        // Guarda de ambiente fechada: a Service Layer pode estar apontada para outra empresa (CompanyDB diferente do
        // SapDB) — perguntar a ela marcaria pendências falsas ou adotaria a nota errada. Um log por rodada.
        if (withServiceLayer && serviceLayerOptions?.WriteBlockReason is { } blocked)
        {
            logger.LogWarning(
                "Service Layer bloqueada pela guarda de ambiente: esboços e limpeza de órfãos ficam fora desta rodada. {Reason}",
                blocked);
            withServiceLayer = false;
        }

        // Conectividade ou login recusado nos esboços: a limpeza de órfãos também fica para a próxima rodada.
        var serviceLayerDown = false;

        // Esboços primeiro: o documento cuja nota é adotada agora já tem a situação lida do add-on nesta rodada.
        if (withServiceLayer)
        {
            var drafts = await LoadDraftOnlyInvoicesAsync(ct);
            for (var i = 0; i < drafts.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    // Service Layer fora do ar: os demais esboços ficam para a próxima rodada, com um log só.
                    if (await SyncDraftAsync(drafts[i], interactive: false, ct) is { } unreachable)
                    {
                        logger.LogWarning(unreachable,
                            "Service Layer indisponível: {Count} esboço(s) de documento de saída e a limpeza de órfãos ficam para a próxima rodada.",
                            drafts.Count - i);
                        serviceLayerDown = true;
                        break;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Falha ao conferir o esboço {DraftEntry} do documento de saída {Key}.",
                        drafts[i].DraftEntry, drafts[i].Key);
                }
            }
        }

        // Cancelamento pedido pelo Siagro ao TaxPlus: continua primeiro (consulta própria, sem a janela da fonte por
        // nota). O documento cujo pedido CONTINUA em aberto fica fora do tratamento normal nesta rodada — que marcaria
        // "cancelada só no add-on" ou cancelaria por outro caminho; o pedido encerrado agora volta ao tratamento normal
        // já nesta rodada. O passo que chama o SAP respeita a Service Layer da rodada; o que só consulta o TaxPlus segue.
        HashSet<Guid> siagroCancellations;
        try
        {
            (siagroCancellations, var stopped) =
                await ContinueSiagroCancellationsAsync(callSap: withServiceLayer && !serviceLayerDown, ct);
            serviceLayerDown |= stopped;
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            // Como a leitura do SAP: sem carimbar a última execução, o próximo minuto tenta de novo.
            logger.LogWarning(e, "Sincronização das invoices do SAP adiada: pedidos de cancelamento do Siagro indisponíveis.");
            // O ramo do Documento de Entrada não depende disso (K3): roda assim mesmo; a rodada segue sem carimbo, como sempre.
            await SyncPurchaseInvoicesAsync(serviceLayerDown, withServiceLayer, ct);
            await RunFiscalCoverageAsync(settings, ct);
            return;
        }

        var linked = (await LoadLinkedInvoicesAsync(ct)).Where(x => !siagroCancellations.Contains(x.Key)).ToList();

        SapRead read;

        try
        {
            read = await ReadSapAsync(linked, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            // Sem carimbar a última execução: o próximo minuto tenta de novo.
            logger.LogWarning(e, "Sincronização das invoices do SAP adiada: SAP ou add-on fiscal indisponível.");
            // O ramo do Documento de Entrada não depende da leitura da venda (K3): roda assim mesmo, sem carimbo.
            await SyncPurchaseInvoicesAsync(serviceLayerDown, withServiceLayer, ct);
            await RunFiscalCoverageAsync(settings, ct);
            return;
        }

        foreach (var item in linked)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await SyncOneAsync(item, read, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Um documento com problema não pode parar os demais.
                logger.LogError(e, "Falha ao sincronizar o documento de saída {Key} (invoice SAP {DocEntry}).",
                    item.Key, item.DocEntry);
            }
        }

        // GAC-1226 fatia 3: o Documento de Entrada lançado no SAP (nota cancelada no SAP, nota viva de tentativa anterior).
        // A Service Layer fora no cancelamento da contra-nota também adia a limpeza de órfãos.
        serviceLayerDown = await SyncPurchaseInvoicesAsync(serviceLayerDown, withServiceLayer, ct);

        if (withServiceLayer && !serviceLayerDown)
            await CleanOrphanDraftsAsync(ct);

        await RunFiscalCoverageAsync(settings, ct);

        if (settings is null)
        {
            settings = new SapIntegrationSettings();
            context.SapIntegrationSettings.Add(settings);
        }

        settings.InvoiceSyncLastRunAt = now;
        await context.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Documentos com cancelamento pedido pelo Siagro em aberto (<see cref="SapSalesInvoiceCancelService.IsRequestOpen"/>):
    /// cada um continua no próprio escopo. O serviço (<c>siagroCancel</c>, opcional) só existe com a API do TaxPlus; sem
    /// ele, nada. Falha num documento (inclusive a trava tomada pelo "Cancelar" em andamento) só vai para o log.
    /// </summary>
    /// <param name="callSap">A rodada pode chamar a Service Layer. Falha dela que vale para a rodada (login recusado, não
    /// configurada, sem resposta) desliga o passo do SAP para os documentos seguintes.</param>
    /// <returns>Os documentos cujo pedido continua em aberto depois desta rodada (ficam fora do tratamento normal) e se
    /// a Service Layer ficou indisponível.</returns>
    private async Task<(HashSet<Guid> StillOpen, bool ServiceLayerDown)> ContinueSiagroCancellationsAsync(bool callSap,
        CancellationToken ct)
    {
        if (siagroCancel is null)
            return ([], false);

        var open = (await siagroCancel.FindOpenRequestsAsync(ct)).ToHashSet();
        if (open.Count == 0)
            return (open, false);

        var serviceLayerDown = await ContinueEachAsync(open, callSap,
            (sp, key, sapAllowed) => sp.GetRequiredService<SapSalesInvoiceCancelService>().ContinueInRoundAsync(key, sapAllowed, ct),
            "do documento de saída", ct);

        // Relido depois: o pedido encerrado nesta rodada (cancelado, rejeitado, prazo vencido) volta ao tratamento normal.
        return ((await siagroCancel.FindOpenRequestsAsync(ct)).ToHashSet(), serviceLayerDown);
    }

    /// <summary>
    /// "Cancelar NF-e" da contra-nota em aberto (GAC-1226 fatia 4): cada um continua no próprio escopo, pelo
    /// <see cref="SapPurchaseInvoiceCancelService"/> resolvido do escopo (opcional: só existe com a API do TaxPlus). Banco
    /// fora do ar ao procurar os pedidos só adia esta parte; falha num documento só vai para o log. Roda antes do ramo da
    /// contra-nota (<see cref="SapPurchaseInvoiceSyncService"/>), que de todo modo deixa o pedido em aberto para cá
    /// (<see cref="SapCounterNoteStatusApplier"/>).
    /// </summary>
    /// <returns>A Service Layer ficou indisponível ao cancelar uma nota de entrada.</returns>
    private async Task<bool> ContinuePurchaseCancellationsAsync(bool callSap, CancellationToken ct)
    {
        IReadOnlyList<Guid> open = [];
        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                if (sp.GetService<SapPurchaseInvoiceCancelService>() is { } service)
                    open = await service.FindOpenRequestsAsync(ct);
            });
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Cancelamentos da contra-nota pedidos pelo Siagro adiados: pedidos indisponíveis.");
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Não pode parar a rodada (o ramo do Documento de Entrada vem logo depois).
            logger.LogError(e, "Falha ao procurar os cancelamentos da contra-nota pedidos pelo Siagro.");
            return false;
        }

        return await ContinueEachAsync(open, callSap,
            (sp, key, sapAllowed) => sp.GetRequiredService<SapPurchaseInvoiceCancelService>().ContinueInRoundAsync(key, sapAllowed, ct),
            "da contra-nota", ct);
    }

    /// <summary>
    /// Continua, cada um no próprio escopo, os cancelamentos pedidos pelo Siagro em <paramref name="keys"/> (venda ou
    /// contra-nota). Trava do documento tomada por outra operação: normal, fica para a próxima rodada. Falha num documento
    /// só vai para o log. A Service Layer indisponível desliga o passo do SAP para os documentos seguintes.
    /// </summary>
    /// <param name="continueOne">A continuação de um documento no escopo dado, com o SAP liberado ou não.</param>
    /// <param name="document">Como o documento aparece no log ("do documento de saída", "da contra-nota").</param>
    /// <returns>A Service Layer ficou indisponível nesta rodada.</returns>
    private async Task<bool> ContinueEachAsync(IEnumerable<Guid> keys, bool callSap,
        Func<IServiceProvider, Guid, bool, Task<SiagroCancellationContinuation>> continueOne, string document,
        CancellationToken ct)
    {
        var serviceLayerDown = false;
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sapAllowed = callSap && !serviceLayerDown;
                SiagroCancellationContinuation? result = null;
                await RunInCompanyScopeAsync(async sp => result = await continueOne(sp, key, sapAllowed));
                if (sapAllowed && result?.ServiceLayerUnavailable == true)
                {
                    logger.LogWarning(
                        "Service Layer indisponível ao cancelar a nota {Document} {Key}: os demais cancelamentos pedidos pelo Siagro não chamam o SAP nesta rodada.",
                        document, key);
                    serviceLayerDown = true;
                }
            }
            catch (DefaultException e) when (e.Message == SapSalesInvoiceCancelService.BusyMessage)
            {
                // Cancelar/Transmitir/Atualizar em andamento: normal, fica para a próxima rodada.
                logger.LogInformation(
                    "Cancelamento pedido pelo Siagro {Document} {Key}: documento em uso por outra operação; fica para a próxima rodada.",
                    document, key);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Falha ao continuar o cancelamento pedido pelo Siagro {Document} {Key}.", document, key);
            }
        }

        return serviceLayerDown;
    }

    /// <summary>
    /// Situação no SAP (OINV) e no add-on fiscal das invoices, em lotes. Lança <see cref="DbException"/> ou
    /// <see cref="TimeoutException"/> com o SAP/add-on fora do ar.
    /// </summary>
    /// <param name="applyWindow">Rodada periódica: com a fonte por nota, o add-on só é perguntado pelas invoices de
    /// <see cref="NeedsFiscalQuery"/>. O "Atualizar situação" pergunta sempre. O OINV é lido para todas.</param>
    /// <param name="stopAtFirstUnanswered">Consulta na hora (<see cref="RefreshManyAsync"/>): com a fonte por nota, cada nota
    /// vai sozinha e a primeira sem resposta encerra as perguntas — a consulta já ficou "sem resposta", e cada pergunta à
    /// API pendurada esperaria o timeout inteiro (o mesmo que o "Atualizar situação" aceita para uma nota).</param>
    private async Task<SapRead> ReadSapAsync(IReadOnlyCollection<LinkedInvoice> linked, CancellationToken ct,
        bool applyWindow = true, bool stopAtFirstUnanswered = false)
    {
        var sapRows = new Dictionary<SapDocKey, SapInvoiceStatus>();
        var infos = new Dictionary<SapDocKey, SapFiscalDocumentInfo>();
        var allInfos = new Dictionary<SapDocKey, IReadOnlyList<SapFiscalDocumentInfo>>();
        var queried = new HashSet<SapDocKey>();

        // Cada tipo na sua tabela (OINV / ORIN). Sem devolução na rodada, o ORIN nem é lido.
        foreach (var group in linked.GroupBy(x => x.Kind))
            foreach (var chunk in group.Select(x => x.DocEntry).Distinct().Chunk(ChunkSize))
                foreach (var row in group.Key == SapMarketingDocument.CreditMemo
                             ? await ReadSapCreditMemoChunkAsync(chunk, ct)
                             : await ReadSapChunkAsync(chunk, ct))
                    sapRows[new SapDocKey(group.Key, row.DocEntry)] = row;

        // Fonte por nota (uma chamada HTTP por invoice): só as que ainda podem mudar no add-on. Fora dela, todas, como
        // sempre (inclusive com o add-on indisponível: o comportamento de antes fica igual).
        if (applyWindow && fiscal.QueriesPerDocument)
        {
            var windowStart = clock.GetLocalNow().DateTime.AddDays(-PerDocumentAuthorizedWindowDays);
            queried.UnionWith(linked.Where(x => NeedsFiscalQuery(x, windowStart)).Select(x => x.DocKey));
            queried.IntersectWith(sapRows.Keys);
        }
        else
            queried.UnionWith(sapRows.Keys);

        // A nota do cliente não tem NF-e nossa: o add-on nunca é perguntado por ela (nem pela janela, nem no "Atualizar").
        queried.ExceptWith(linked.Where(x => x.IsCustomerNote).Select(x => x.DocKey));

        // A fonte de banco (InvOne) responde em lote e falha inteira (exceção). A de uma chamada por nota (TaxPlus) engole a
        // falha de cada nota e a informa à parte: na consulta na hora, só essa falha é "sem resposta" — a nota que a API
        // disse não conhecer (vínculo manual antigo, por exemplo) é resposta, como na rodada.
        var perNote = stopAtFirstUnanswered && fiscal.QueriesPerDocument;
        var chunkSize = perNote ? 1 : ChunkSize;
        var unanswered = false;

        if (fiscal.IsAvailable)
        {
            var issued = linked.Where(x => x.DraftEntry is not null).Select(x => x.DocKey).ToHashSet();
            bool Asked(SapDocKey key, SapMarketingDocument kind, bool issuedBySiagro) =>
                key.Kind == kind && queried.Contains(key) && issued.Contains(key) == issuedBySiagro;
            bool Missing<T>(KeyValuePair<SapDocKey, SapInvoiceStatus>[] chunk, IReadOnlyDictionary<int, T> found) =>
                perNote && chunk.Any(r => !found.ContainsKey(r.Key.DocEntry)
                                          && fiscal.LastFailedDocEntries.Contains(r.Key.DocEntry));

            // Vínculo antigo: a linha única de sempre (só nota de saída: a devolução nasce sempre com esboço).
            foreach (var chunk in sapRows.Where(r => Asked(r.Key, SapMarketingDocument.Invoice, false)).Chunk(chunkSize))
            {
                if (unanswered) break;
                var found = await fiscal.GetForInvoicesAsync(
                    chunk.Select(r => new SapInvoiceRef(r.Key.DocEntry, r.Value.BranchId)).ToList(), ct);
                foreach (var (docEntry, info) in found)
                    infos[new SapDocKey(SapMarketingDocument.Invoice, docEntry)] = info;
                unanswered = Missing(chunk, found);
            }

            // Emitido pelo Siagro: todas as linhas; a escolha é pela chave da nota (R16).
            foreach (var chunk in sapRows.Where(r => Asked(r.Key, SapMarketingDocument.Invoice, true)).Chunk(chunkSize))
            {
                if (unanswered) break;
                var found = await fiscal.GetAllForInvoicesAsync(
                    chunk.Select(r => new SapInvoiceRef(r.Key.DocEntry, r.Value.BranchId)).ToList(), ct);
                foreach (var (docEntry, rows) in found)
                    allInfos[new SapDocKey(SapMarketingDocument.Invoice, docEntry)] = rows;
                unanswered = Missing(chunk, found);
            }

            // Nota de crédito da NF-e própria da devolução: a fonte de nota de crédito (TaxPlus tipo 14, InvOne DocType
            // 14), nunca a de nota de saída — o DocEntry de ORIN é outra sequência. A linha devolvida entra como a única
            // linha da nota; a escolha pela chave (BelongsToDocument) continua valendo.
            foreach (var chunk in sapRows.Where(r => Asked(r.Key, SapMarketingDocument.CreditMemo, true)).Chunk(chunkSize))
            {
                if (unanswered) break;
                var found = await fiscal.GetForCreditMemosAsync(
                    chunk.Select(r => new SapInvoiceRef(r.Key.DocEntry, r.Value.BranchId)).ToList(), ct);
                foreach (var (docEntry, info) in found)
                    allInfos[new SapDocKey(SapMarketingDocument.CreditMemo, docEntry)] = [info];
                unanswered = Missing(chunk, found);
            }
        }

        return new SapRead(sapRows, infos, allInfos, unanswered);
    }

    /// <summary>
    /// Com a fonte por nota, a rodada pergunta ao add-on só por: documento emitido pelo Siagro ainda não autorizado
    /// (aguardando retorno, rejeitado...); autorizado a partir de <paramref name="windowStart"/> (sem data de
    /// autorização = fora da janela); vínculo manual antigo sem a chave (a rodada a preenche) ou com a data do
    /// documento na janela.
    /// </summary>
    private static bool NeedsFiscalQuery(LinkedInvoice item, DateTime windowStart)
    {
        if (item.DraftEntry is not null)
            return item.NfeStatus != NfeStatus.Authorized || item.NfeAuthorizedAt >= windowStart;

        // A data do documento não tem hora: a janela conta em dias inteiros.
        return item.AccessKey is null || item.InvoiceDate?.Date >= windowStart.Date;
    }

    /// <summary>Lê a situação das invoices no SAP. Costura de teste: permite simular o SAP fora do ar.</summary>
    protected virtual Task<List<SapInvoiceStatus>> ReadSapChunkAsync(int[] docEntries, CancellationToken ct) =>
        sap.SapInvoices.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry))
            .Select(i => new SapInvoiceStatus
            {
                DocEntry = i.DocEntry, BranchId = i.BPLId, Canceled = i.Canceled, Serial = i.Serial, SeriesStr = i.SeriesStr,
            })
            .ToListAsync(ct);

    /// <summary>
    /// O mesmo para as notas de crédito das devoluções (ORIN), pelo DocEntry delas. O estorno (<c>CANCELED = 'C'</c>) tem
    /// DocEntry próprio e nunca é o da devolução: só a linha da nota adotada é lida.
    /// </summary>
    protected virtual Task<List<SapInvoiceStatus>> ReadSapCreditMemoChunkAsync(int[] docEntries, CancellationToken ct) =>
        sap.SapCreditMemos.AsNoTracking()
            .Where(i => docEntries.Contains(i.DocEntry))
            .Select(i => new SapInvoiceStatus
            {
                DocEntry = i.DocEntry, BranchId = i.BPLId, Canceled = i.Canceled, Serial = i.Serial, SeriesStr = i.SeriesStr,
            })
            .ToListAsync(ct);

    private static bool IsDue(SapIntegrationSettings? settings, DateTime now)
    {
        // Sem linha valem os padrões da entidade.
        settings ??= new SapIntegrationSettings();

        if (!settings.InvoiceSyncEnabled)
            return false;

        return settings.InvoiceSyncLastRunAt is not { } last
               || now - last >= TimeSpan.FromMinutes(settings.InvoiceSyncIntervalMinutes);
    }

    /// <summary>Documentos vinculados vivos (Pendente ou Confirmado), inclusive os já marcados como pendentes.</summary>
    /// <param name="keys">Só estes documentos (consulta na hora); nulo = todos (a rodada).</param>
    private async Task<List<LinkedInvoice>> LoadLinkedInvoicesAsync(CancellationToken ct, IReadOnlyCollection<Guid>? keys = null)
    {
        var query = context.SalesInvoices.AsNoTracking()
            .Where(x => x.SapDocEntry != null
                        && (x.InvoiceStatus == InvoiceStatus.Pending || x.InvoiceStatus == InvoiceStatus.Confirmed));
        if (keys is not null)
            query = query.Where(x => keys.Contains(x.Key));

        var rows = await query
            .OrderBy(x => x.SapDocEntry)
            .Select(x => new
            {
                x.Key, DocEntry = x.SapDocEntry!.Value, x.InvoiceStatus, x.ChaveNFe, x.BranchCode, x.SapDraftEntry,
                x.NfeStatus, x.TaxDocumentNumber, x.TaxDocumentSeries, x.SapCancelPending, x.SapCancelPendingReason,
                x.NfeAuthorizedAt, x.InvoiceDate, x.InvoiceType, x.IsNfeReturn, x.TaxDocumentIssuedByThirdParty,
            })
            .ToListAsync(ct);

        return rows.Select(x => new LinkedInvoice(x.Key, x.DocEntry, x.InvoiceStatus!.Value, x.ChaveNFe, x.BranchCode,
            x.SapDraftEntry, x.NfeStatus, x.TaxDocumentNumber, x.TaxDocumentSeries,
            x.SapCancelPending ? x.SapCancelPendingReason : null, x.NfeAuthorizedAt, x.InvoiceDate,
            SapDocumentRequestLog.DocumentKindOf(x.InvoiceType, x.IsNfeReturn), x.TaxDocumentIssuedByThirdParty)).ToList();
    }

    /// <summary>
    /// Documentos emitidos pelo Siagro ainda sem nota no SAP: Confirmados, com esboço e sem SapDocEntry. A devolução marcada
    /// entra com o tipo dela: esboço de nota de crédito, procurado em CreditNotes/ORIN (GAC-1226 fatia 2, spec §7.4).
    /// </summary>
    private async Task<List<DraftOnlyInvoice>> LoadDraftOnlyInvoicesAsync(CancellationToken ct)
    {
        var rows = await context.SalesInvoices.AsNoTracking()
            .Where(x => x.SapDraftEntry != null && x.SapDocEntry == null && x.InvoiceStatus == InvoiceStatus.Confirmed)
            .OrderBy(x => x.SapDraftEntry)
            .Select(x => new { x.Key, DraftEntry = x.SapDraftEntry!.Value, x.InvoiceType, x.IsNfeReturn })
            .ToListAsync(ct);

        return rows.Select(x => new DraftOnlyInvoice(x.Key, x.DraftEntry,
            SapDocumentRequestLog.DocumentKindOf(x.InvoiceType, x.IsNfeReturn))).ToList();
    }

    private async Task SyncOneAsync(
        LinkedInvoice item,
        SapRead read,
        CancellationToken ct)
    {
        var sapRows = read.Rows;
        var infos = read.Infos;

        // Invoice ausente do SAP NÃO é cancelamento (base errada, filtro de empresa...): só avisa.
        if (!sapRows.TryGetValue(item.DocKey, out var row))
        {
            logger.LogWarning("Invoice {DocEntry} do documento de saída {Key} não foi encontrada no SAP.",
                item.DocEntry, item.Key);
            return;
        }

        // Seguro barato: a linha do SAP só é deste documento se a filial bate (OINV.BPLId é o Branch.Code, como
        // texto). Filial diferente com o mesmo DocEntry = base ou vínculo errado: não cancela nada, só avisa.
        if (!string.Equals(row.BranchId?.ToString(), item.BranchCode?.Trim(), StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Invoice {DocEntry} do SAP é da filial {SapBranch}, mas o documento de saída {Key} é da filial {Branch}; ignorada.",
                item.DocEntry, row.BranchId, item.Key, item.BranchCode);
            return;
        }

        // GAC-1226 parte B: documento emitido pelo Siagro segue os ramos próprios.
        if (item.DraftEntry is not null)
        {
            await SyncIssuedAsync(item, row, read.AllInfos.GetValueOrDefault(item.DocKey) ?? [],
                read.AllInfos.ContainsKey(item.DocKey), ct);
            return;
        }

        // A devolução marcada nasce sempre com esboço (Task 10): nota de crédito sem esboço não segue o vínculo antigo,
        // que é de nota de saída. Só avisa.
        if (item.Kind == SapMarketingDocument.CreditMemo)
        {
            logger.LogWarning("Nota de crédito {DocEntry} do documento {Key} sem esboço do Siagro; não sincronizada.",
                item.DocEntry, item.Key);
            return;
        }

        infos.TryGetValue(item.DocKey, out var info);

        if (row.Canceled == "Y" || info?.Cancelled == true)
        {
            await FollowSapCancellationAsync(item, sapNoteCancelled: row.Canceled == "Y", ct);
            return;
        }

        if (item.AccessKey is null && !string.IsNullOrWhiteSpace(info?.AccessKey))
            await BackfillAccessKeyAsync(item, info.AccessKey.Trim(), ct);
    }

    /// <param name="sapNoteCancelled">A nota está cancelada no SAP (<c>OINV.CANCELED = 'Y'</c>), não só a NF-e no add-on:
    /// com a cobertura fiscal ligada, o cancelamento avisa a carga e a recusa grava <c>SapNoteCancelledAt</c> (GAC-1226 §8).</param>
    private async Task FollowSapCancellationAsync(LinkedInvoice item, bool sapNoteCancelled, CancellationToken ct)
    {
        try
        {
            // O cancelamento limpa a pendência por conta própria; a exclusão leva o documento junto.
            var deleteRefused = false;
            await RunInCompanyScopeAsync(async sp =>
            {
                if (item.Status != InvoiceStatus.Confirmed)
                {
                    try
                    {
                        await sp.GetRequiredService<SalesInvoicesDeleteService>().ExecuteAsync(item.Key, SyncUser);
                        return;
                    }
                    catch (DefaultException e) when (e.Message == FiscalCoverageDeleteGuard.DocumentMessage)
                    {
                        // GAC-1226: o documento que já teve vínculo de cobertura não se exclui (o vínculo nunca é apagado):
                        // sai pelo cancelamento, senão a pendência se repetiria a cada rodada. O contexto da exclusão
                        // não chegou a marcar nada (a guarda vem antes), mas o cancelamento vai em escopo novo.
                        deleteRefused = true;
                        return;
                    }
                }

                var cancel = sp.GetRequiredService<SalesInvoicesCancelService>();
                await (sapNoteCancelled
                    ? cancel.CancelForSapCancelledNoteAsync(item.Key, SyncUser)
                    : cancel.ExecuteAsync(item.Key, SyncUser));
            });

            if (deleteRefused)
                await RunInCompanyScopeAsync(sp =>
                {
                    var cancel = sp.GetRequiredService<SalesInvoicesCancelService>();
                    return sapNoteCancelled
                        ? cancel.CancelForSapCancelledNoteAsync(item.Key, SyncUser)
                        : cancel.ExecuteAsync(item.Key, SyncUser);
                });
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            // Recusa de regra de negócio (título baixado, devolução...): o documento fica intacto e a
            // tentativa se repete na próxima rodada. O contexto do cancelamento está sujo: escopo novo.
            await MarkCancelPendingAsync(item.Key, e.Message, ct, sapNoteCancelled);
        }
    }

    /// <summary>Passos da cobertura fiscal no fim da rodada: conferência das chaves informadas à mão, varredura e recuperação.</summary>
    private async Task RunFiscalCoverageAsync(SapIntegrationSettings? settings, CancellationToken ct)
    {
        await VerifyHandKeysAsync(settings, ct);
        await AlignFiscalCoverageToSapAsync(settings, ct);
        await SweepFiscalCoverageAsync(settings, ct);
        await BackfillFiscalCoverageAsync(settings, ct);
    }

    /// <summary>
    /// GAC-1226 §5.3: confere no TaxPlus a chave das notas informadas à mão (até 20 por rodada). Só com a cobertura ligada e
    /// a API do TaxPlus registrada; escopo próprio e nunca derruba a rodada.
    /// </summary>
    private async Task VerifyHandKeysAsync(SapIntegrationSettings? settings, CancellationToken ct)
    {
        // Sem a API do TaxPlus registrada nem se abre escopo.
        if (taxPlus is null || settings is not { FiscalCoverageEnabled: true })
            return;

        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                await ActivatorUtilities.GetServiceOrCreateInstance<FiscalKeyVerificationService>(sp).VerifyPendingAsync(ct);
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Falha na conferência das chaves da cobertura fiscal; a rodada segue.");
        }
    }

    /// <summary>
    /// GAC-1226, conferência real de 21/12/2026: grava nas linhas o total da linha da nota do SAP (OINV/ORIN já adotada), e
    /// o interceptor refaz o vínculo no valor da nota ("Fiscal = valor das NFs"). Escopo próprio; falha só vai para o log.
    /// </summary>
    private async Task AlignFiscalCoverageToSapAsync(SapIntegrationSettings? settings, CancellationToken ct)
    {
        if (settings is not { FiscalCoverageEnabled: true })
            return;

        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                var filled = await ActivatorUtilities.GetServiceOrCreateInstance<FiscalCoverageSapAmountService>(sp)
                    .ExecuteAsync(ct);
                if (filled > 0)
                    logger.LogInformation("Cobertura fiscal: valor da nota do SAP gravado em {Count} linha(s).", filled);
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Falha ao ler o valor das notas do SAP para a cobertura fiscal; a rodada segue.");
        }
    }

    /// <summary>
    /// GAC-1226 cobertura fiscal (Review Focus 1): no fim da rodada, mesmo depois de falha num documento, estorna o vínculo
    /// vigente que sobrou em documento morto. Escopo próprio (contexto limpo); falha dela só vai para o log.
    /// </summary>
    private async Task SweepFiscalCoverageAsync(SapIntegrationSettings? settings, CancellationToken ct)
    {
        if (settings is not { FiscalCoverageEnabled: true })
            return;

        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                var reversed = await ActivatorUtilities.GetServiceOrCreateInstance<FiscalCoverageSweepService>(sp)
                    .ExecuteAsync(ct);
                if (reversed > 0)
                    logger.LogWarning("Cobertura fiscal: {Count} vínculo(s) vigente(s) de documento morto estornado(s) pela varredura.",
                        reversed);
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Falha na varredura da cobertura fiscal; a rodada segue.");
        }
    }

    /// <summary>
    /// GAC-1226 B1: no fim da rodada, o documento que ficou sem o vínculo que o interceptor teria gravado (confirmado antes
    /// de a cobertura ser ligada, NF autorizada com ela desligada) o recebe. Escopo próprio; falha só vai para o log.
    /// Em regime, a consulta dos candidatos volta vazia: o tempo a mais com a trava da rodada é o de uma leitura.
    /// </summary>
    private async Task BackfillFiscalCoverageAsync(SapIntegrationSettings? settings, CancellationToken ct)
    {
        if (settings is not { FiscalCoverageEnabled: true })
            return;

        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                var created = await ActivatorUtilities.GetServiceOrCreateInstance<FiscalCoverageBackfillService>(sp)
                    .ExecuteAsync(ct);
                if (created > 0)
                    logger.LogWarning("Cobertura fiscal: {Count} vínculo(s) que faltavam criado(s) ou ativado(s) pela varredura.",
                        created);
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Falha na recuperação dos vínculos da cobertura fiscal; a rodada segue.");
        }
    }

    /// <summary>Escopo de DI novo na empresa da execução: ambiente + explícita, como no CompanyScopedJobRunner.</summary>
    private async Task RunInCompanyScopeAsync(Func<IServiceProvider, Task> work)
    {
        using var _ = CompanyAmbient.Use(_company.Code);
        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ICompanyContext>().Set(_company);
        await work(scope.ServiceProvider);
    }

    /// <param name="sapNoteCancelled">Só os três caminhos da nota cancelada no SAP (GAC-1226 §5.3): com a cobertura fiscal
    /// ligada, a primeira recusa grava <c>SapNoteCancelledAt</c> (o interceptor estorna os vínculos) e o aviso na carga, no
    /// mesmo SaveChanges da pendência. As rodadas seguintes não reescrevem o aviso (o usuário pode tê-lo dispensado).</param>
    private Task MarkCancelPendingAsync(Guid key, string reason, CancellationToken ct, bool sapNoteCancelled = false) =>
        RunInCompanyScopeAsync(sp =>
            MarkCancelPendingAsync(sp.GetRequiredService<AppDbContext>(), key, reason, ct, sapNoteCancelled));

    private async Task MarkCancelPendingAsync(AppDbContext db, Guid key, string reason, CancellationToken ct,
        bool sapNoteCancelled = false)
    {
        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);

        // Já cancelado/devolvido por outro caminho no meio da rodada: nada a sinalizar.
        if (invoice is null || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
            return;

        var changed = false;

        // Prioridade num lugar só (SapInvoicePendencies): a pendência mais importante fica, e a rodada não alterna textos.
        if (!SapInvoicePendencies.CanReplace(invoice.SapCancelPending, invoice.SapCancelPendingReason, reason))
        {
            logger.LogInformation("Pendência SAP do documento {Key} mantida (\"{Current}\" vence \"{Reason}\").", key,
                invoice.SapCancelPendingReason, reason);
        }
        else
        {
            // Nunca troca uma pendência por outra em silêncio (ex.: a do total divergente da nota adotada).
            if (invoice.SapCancelPending && invoice.SapCancelPendingReason is { } previous && previous != reason)
                logger.LogWarning("Pendência SAP do documento {Key} substituída: \"{Previous}\" → \"{Reason}\".", key,
                    previous, reason);

            invoice.SapCancelPending = true;
            invoice.SapCancelPendingReason = reason.Length > ReasonMaxLength ? reason[..ReasonMaxLength] : reason;
            // A primeira detecção é a que vale para o usuário, mesmo que a recusa se repita.
            invoice.SapCancelDetectedAt ??= clock.GetLocalNow().DateTime;
            changed = true;
        }

        // A nota não existe mais, mesmo que outra pendência tenha ficado no texto: a marca vale do mesmo jeito. O motivo
        // do aviso é a pendência gravada — a mesma que a recusa de faturamento cita.
        if (sapNoteCancelled && invoice.SapNoteCancelledAt is null
                             && await SapNoteCancellation.CoverageStartAsync(db, ct) is { } coverageStart)
        {
            var now = clock.GetLocalNow().DateTime;
            invoice.SapNoteCancelledAt = now;
            await SapNoteCancellation.WriteAlertAsync(db, invoice,
                SapNoteCancellation.PendingAlert(SapNoteCancellation.NoteNumber(invoice), invoice.InvoiceNumber,
                    invoice.SapCancelPendingReason, SapNoteCancellation.HadLinks(invoice, coverageStart)), now);
            changed = true;
        }

        // Grava documento e carga juntos: se outra edição gravou a carga no meio (RowVersion), cai tudo, inclusive a
        // marca desta rodada; a próxima rodada refaz (o "Atualizar situação" responde ConcurrentChangeMessage).
        if (changed)
            await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Grava a chave do add-on no documento vinculado que nasceu sem ela. Escrita direta do serviço: a trava
    /// <c>SalesInvoiceNfeLock.RestoreIssuanceFields</c> só age no PATCH.
    /// </summary>
    private async Task BackfillAccessKeyAsync(LinkedInvoice item, string accessKey, CancellationToken ct)
    {
        if (accessKey.Length != AccessKeyLength || !accessKey.All(char.IsAsciiDigit))
        {
            logger.LogWarning("Chave de acesso do add-on inválida para a invoice {DocEntry}; ignorada.", item.DocEntry);
            return;
        }

        await RunInCompanyScopeAsync(sp => BackfillAccessKeyAsync(sp, item, accessKey, ct));
    }

    private async Task BackfillAccessKeyAsync(IServiceProvider sp, LinkedInvoice item, string accessKey, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();

        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == item.Key, ct);

        if (invoice is null || invoice.ChaveNFe is not null)
            return;

        try
        {
            await sp.GetRequiredService<SalesInvoiceTaxDocumentDuplicateGuard>()
                .EnsureUniqueAsync(invoice.BranchCode ?? string.Empty, null, null, accessKey, invoice.Key);
        }
        catch (ApplicationException e)
        {
            logger.LogWarning("Chave da invoice {DocEntry} não gravada no documento {Key}: {Reason}",
                item.DocEntry, item.Key, e.Message);
            return;
        }

        invoice.ChaveNFe = accessKey;
        await db.SaveChangesAsync(ct);
    }

    // ---------- GAC-1226 parte B (B12): documento emitido pelo Siagro ----------

    /// <summary>
    /// "Atualizar situação": a mesma lógica da rodada, só para este documento, sem olhar o liga/desliga nem o intervalo
    /// (e sem carimbar a última execução). Devolve o desfecho no formato do "Transmitir NF-e".
    /// </summary>
    /// <remarks>
    /// Toma a mesma trava da empresa que a rodada: a rodada e o "Atualizar" juntos cancelariam o documento duas vezes
    /// (duas devoluções de saldo). Com outra execução em andamento, recusa com a mensagem do "Sincronizar agora".
    /// </remarks>
    public async Task<NfeIssueOutcomeDto> RefreshOneAsync(Guid invoiceKey, CancellationToken ct = default)
    {
        _company = companyContext.Current
                   ?? throw new InvalidOperationException(
                       "Atualizar situação sem empresa definida: não pode rodar no banco padrão.");

        var document = await LoadRefreshDocumentAsync(invoiceKey, ct)
                       ?? throw new NotFoundException("Documento de saída não encontrado.");

        if (document.SapDraftEntry is not { } draftEntry)
            throw new DefaultException(NotIssuedBySiagroMessage);

        IAsyncDisposable? acquired;
        try
        {
            acquired = await syncLock.TryAcquireAsync(_company.Code, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Atualizar situação do documento {Key}: trava indisponível.", invoiceKey);
            throw new DefaultException(LockUnavailableMessage);
        }

        await using (var held = acquired)
        {
            if (held is null)
                throw new DefaultException(BusyMessage);

            // Cancelamento pedido pelo Siagro em aberto: continua primeiro (como na rodada). Pedido encerrado agora (cancelado,
            // rejeitado, prazo vencido): o documento segue o tratamento normal nesta mesma atualização, relido.
            if (siagroCancel is not null && await siagroCancel.HasOpenRequestAsync(document.Key, ct))
            {
                var callSap = serviceLayer is not null && requests is not null;
                await RunInCompanyScopeAsync(sp =>
                    sp.GetRequiredService<SapSalesInvoiceCancelService>().ContinueAsync(document.Key, ct, callSap));

                if (await siagroCancel.HasOpenRequestAsync(document.Key, ct))
                    document = null;
                else
                    document = await LoadRefreshDocumentAsync(invoiceKey, ct);
            }

            if (document is not null && document.InvoiceStatus is InvoiceStatus.Pending or InvoiceStatus.Confirmed)
            {
                var kind = SapDocumentRequestLog.DocumentKindOf(document.InvoiceType, document.IsNfeReturn);
                if (document.SapDocEntry is { } docEntry)
                {
                    var item = new LinkedInvoice(document.Key, docEntry, document.InvoiceStatus.Value,
                        document.ChaveNFe, document.BranchCode, draftEntry, document.NfeStatus,
                        document.TaxDocumentNumber, document.TaxDocumentSeries,
                        document.SapCancelPending ? document.SapCancelPendingReason : null,
                        Kind: kind, CustomerNoteInformed: document.TaxDocumentIssuedByThirdParty);

                    SapRead read;
                    try
                    {
                        read = await ReadSapAsync([item], ct, applyWindow: false);
                    }
                    catch (Exception e) when (e is DbException or TimeoutException)
                    {
                        logger.LogWarning(e, "Atualizar situação do documento {Key}: SAP ou add-on fiscal indisponível.", invoiceKey);
                        throw new DefaultException(SapUnavailableMessage);
                    }

                    try
                    {
                        await SyncOneAsync(item, read, ct);
                    }
                    catch (DbUpdateConcurrencyException e)
                    {
                        logger.LogWarning(e, "Atualizar situação do documento {Key}: gravação concorrente.", invoiceKey);
                        throw new DefaultException(ConcurrentChangeMessage);
                    }

                    await ReconcileDuplicateInvoicesAsync(document.Key, draftEntry, kind, interactive: true, ct);
                }
                else if (document.InvoiceStatus == InvoiceStatus.Confirmed)
                {
                    if (serviceLayer is null || requests is null)
                        throw new DefaultException(SapUnavailableMessage);

                    // Mesma guarda da rodada: com a Service Layer de outra empresa a resposta não vale nada.
                    if (serviceLayerOptions?.WriteBlockReason is { } blocked)
                    {
                        logger.LogWarning("Atualizar situação do documento {Key}: Service Layer bloqueada. {Reason}",
                            invoiceKey, blocked);
                        throw new DefaultException(SapUnavailableMessage);
                    }

                    await SyncDraftAsync(new DraftOnlyInvoice(document.Key, draftEntry, kind), interactive: true, ct);
                }
            }
        }

        var current = await context.SalesInvoices.AsNoTracking().FirstAsync(x => x.Key == invoiceKey, ct);
        return NfeIssueOutcomeDto.From(current);
    }

    /// <summary>
    /// Consulta na hora (GAC-1226 §8, <c>SapFiscalDocumentLiveCheck</c>): a lógica da rodada só para estes documentos, sem
    /// olhar o liga/desliga nem o intervalo e sem carimbar a última execução. O OINV/ORIN é lido em lote; o add-on, pela
    /// janela da rodada quando <paramref name="applyWindow"/> (só as autorizadas há até
    /// <see cref="PerDocumentAuthorizedWindowDays"/> dias), senão por todas. O cancelamento achado é aplicado em escopo
    /// próprio, como na rodada.
    /// </summary>
    /// <remarks>
    /// Mesma trava da empresa que a rodada e o "Atualizar situação". Documento sem <c>SapDocEntry</c> fica de fora; sem
    /// nenhum, nada é consultado. Documento com cancelamento pedido pelo Siagro em aberto também fica de fora: quem o
    /// continua é a rodada (ou o "Atualizar"). Recusa com <see cref="DefaultException"/> quando nada pôde ser lido (trava
    /// ocupada ou indisponível, SAP ou add-on fora do ar); depois da leitura devolve <see cref="RefreshManyResult.Answered"/>
    /// falso quando o add-on de uma chamada por nota falhou numa nota, houve gravação concorrente ou uma nota cancelada no
    /// SAP ficou com o documento vivo sem tratamento. O que já foi aplicado fica gravado.
    /// </remarks>
    /// <param name="skipOpenCancellationRule">Só o "Cancelar" do próprio documento: o documento com cancelamento pedido
    /// pelo Siagro em aberto fica de fora sem nem ler o SAP (a máquina do cancelamento o retoma e conclui).</param>
    public async Task<RefreshManyResult> RefreshManyAsync(IReadOnlyCollection<Guid> invoiceKeys, bool applyWindow,
        CancellationToken ct, bool skipOpenCancellationRule = false)
    {
        _company = companyContext.Current
                   ?? throw new InvalidOperationException(
                       "Consulta das notas no SAP sem empresa definida: não pode rodar no banco padrão.");
        _heldWithLiveSibling.Clear();
        var nothing = new RefreshManyResult(true, []);

        if (invoiceKeys.Count == 0)
            return nothing;

        var linked = await LoadLinkedInvoicesAsync(ct, invoiceKeys);
        if (linked.Count == 0)
            return nothing;

        IAsyncDisposable? acquired;
        try
        {
            acquired = await syncLock.TryAcquireAsync(_company.Code, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Consulta na hora das notas no SAP: trava indisponível.");
            throw new DefaultException(LockUnavailableMessage);
        }

        await using var held = acquired;
        if (held is null)
            throw new DefaultException(BusyMessage);

        // Cancelamento pedido pelo Siagro em aberto: o documento é da máquina do cancelamento e não é tratado aqui. A linha
        // dele no SAP é lida mesmo assim: nota já cancelada lá, com o documento vivo, deixa a consulta sem resposta (nunca
        // "válida"); nota viva no SAP não muda nada. Só o "Cancelar" do próprio documento pula a regra.
        List<LinkedInvoice> openCancellations = [];
        if (siagroCancel is not null)
        {
            var open = (await siagroCancel.FindOpenRequestsAsync(ct)).ToHashSet();
            if (!skipOpenCancellationRule)
                openCancellations = linked.Where(x => open.Contains(x.Key)).ToList();
            linked = linked.Where(x => !open.Contains(x.Key)).ToList();
            if (linked.Count == 0 && openCancellations.Count == 0)
                return nothing;
        }

        SapRead read;
        Dictionary<SapDocKey, SapInvoiceStatus> openRows;
        try
        {
            read = linked.Count == 0
                ? new SapRead([], [], [])
                : await ReadSapAsync(linked, ct, applyWindow, stopAtFirstUnanswered: true);
            openRows = await ReadSapRowsAsync(openCancellations, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Consulta na hora das notas no SAP: SAP ou add-on fiscal indisponível.");
            throw new DefaultException(SapUnavailableMessage);
        }

        // Todas as notas lidas são tratadas, mesmo com o add-on sem resposta numa delas: o cancelamento no SAP vale sozinho.
        var answered = !read.AddonUnanswered;
        foreach (var item in linked)
        {
            try
            {
                await SyncOneAsync(item, read, ct);
            }
            catch (DbUpdateConcurrencyException e)
            {
                logger.LogWarning(e, "Consulta na hora do documento {Key}: gravação concorrente.", item.Key);
                answered = false;
            }
        }

        var heldKeys = _heldWithLiveSibling.Where(k => linked.Any(x => x.Key == k)).ToList();

        if (openCancellations.Any(x => IsCancelledInSap(x, openRows)))
        {
            logger.LogWarning(
                "Consulta na hora: nota cancelada no SAP com cancelamento pedido pelo Siagro ainda em aberto; sem resposta.");
            answered = false;
        }

        // Toda nota cancelada no SAP (desta filial, num caminho que cancela) termina de um jeito só entre três: documento
        // cancelado agora, marcado com a nota morta (agora ou antes) ou "sem resposta". Viva sem a marca — trava do
        // documento ocupada, busca das outras notas do esboço falhou —, mesmo com outra pendência sem relação gravada, é
        // "sem resposta": a consulta nunca diz "válida". A exceção é a nota adotada com outra nota viva do esboço: ela
        // volta em HeldWithLiveSibling, e cada fluxo decide.
        var cancelledInSap = linked
            .Where(x => IsCancelledInSap(x, read.Rows) && !heldKeys.Contains(x.Key))
            .Select(x => x.Key).ToList();
        if (answered && cancelledInSap.Count > 0 && await context.SalesInvoices.AsNoTracking()
                .AnyAsync(x => cancelledInSap.Contains(x.Key) && x.SapNoteCancelledAt == null
                               && (x.InvoiceStatus == InvoiceStatus.Pending || x.InvoiceStatus == InvoiceStatus.Confirmed), ct))
        {
            logger.LogWarning("Consulta na hora: nota cancelada no SAP com o documento ainda vivo e sem tratamento; sem resposta.");
            answered = false;
        }

        return new RefreshManyResult(answered, heldKeys);
    }

    /// <summary>Nota cancelada no SAP (desta filial, num caminho que cancela o documento): a regra da guarda da consulta.</summary>
    private static bool IsCancelledInSap(LinkedInvoice x, IReadOnlyDictionary<SapDocKey, SapInvoiceStatus> rows) =>
        rows.TryGetValue(x.DocKey, out var row) && row.Canceled == "Y"
        && string.Equals(row.BranchId?.ToString(), x.BranchCode?.Trim(), StringComparison.Ordinal)
        && (x.DraftEntry is not null || x.Kind == SapMarketingDocument.Invoice);

    /// <summary>Só as linhas do OINV/ORIN dos documentos, sem o add-on: a dos pedidos de cancelamento em aberto.</summary>
    private async Task<Dictionary<SapDocKey, SapInvoiceStatus>> ReadSapRowsAsync(IReadOnlyCollection<LinkedInvoice> items,
        CancellationToken ct)
    {
        var rows = new Dictionary<SapDocKey, SapInvoiceStatus>();
        foreach (var group in items.GroupBy(x => x.Kind))
            foreach (var chunk in group.Select(x => x.DocEntry).Distinct().Chunk(ChunkSize))
                foreach (var row in group.Key == SapMarketingDocument.CreditMemo
                             ? await ReadSapCreditMemoChunkAsync(chunk, ct)
                             : await ReadSapChunkAsync(chunk, ct))
                    rows[new SapDocKey(group.Key, row.DocEntry)] = row;
        return rows;
    }

    /// <summary>Documento do "Atualizar situação", sem rastreio (relido depois de continuar o pedido do Siagro).</summary>
    private sealed record RefreshDocument(Guid Key, int? SapDocEntry, int? SapDraftEntry, InvoiceStatus? InvoiceStatus,
        string? ChaveNFe, string? BranchCode, NfeStatus NfeStatus, string? TaxDocumentNumber, string? TaxDocumentSeries,
        bool SapCancelPending, string? SapCancelPendingReason, SalesInvoiceType InvoiceType, bool IsNfeReturn,
        bool TaxDocumentIssuedByThirdParty);

    private Task<RefreshDocument?> LoadRefreshDocumentAsync(Guid invoiceKey, CancellationToken ct) =>
        context.SalesInvoices.AsNoTracking()
            .Where(x => x.Key == invoiceKey)
            .Select(x => new RefreshDocument(x.Key, x.SapDocEntry, x.SapDraftEntry, x.InvoiceStatus, x.ChaveNFe,
                x.BranchCode, x.NfeStatus, x.TaxDocumentNumber, x.TaxDocumentSeries, x.SapCancelPending,
                x.SapCancelPendingReason, x.InvoiceType, x.IsNfeReturn, x.TaxDocumentIssuedByThirdParty))
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Nota duplicada do esboço (pelo draftKey) do documento com a nota já adotada. Roda no "Atualizar situação" e, na
    /// rodada periódica, só para o documento que já carrega a pendência de duplicidade (uma consulta por documento emitido
    /// a cada rodada seria cara).
    /// <list type="bullet">
    /// <item>A adotada e outras vivas → pendência de duplicidade (qual NF ficou e quais cancelar), pela prioridade de
    /// <see cref="SapInvoicePendencies"/>.</item>
    /// <item>Só a adotada viva, com a pendência de duplicidade → a pendência sai e a conferência do total, pulada na
    /// adoção por causa da duplicidade, roda agora.</item>
    /// </list>
    /// Banco do SAP fora do ar: mensagem de negócio no "Atualizar situação"; na rodada, só log.
    /// </summary>
    private async Task ReconcileDuplicateInvoicesAsync(Guid key, int draftEntry, SapMarketingDocument kind, bool interactive,
        CancellationToken ct)
    {
        if (draftKeyLookup is null)
            return;

        SapDraftKeyMatch? match;
        try
        {
            match = await draftKeyLookup.FindAllByDraftKeyAsync(kind, draftEntry, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Documento {Key}: notas do esboço {DraftEntry} não conferidas pelo draftKey.", key, draftEntry);
            if (interactive)
                throw new DefaultException(SapUnavailableMessage);
            return;
        }

        await RunInCompanyScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            // Com as linhas: a conferência do total depende delas.
            var invoice = await db.SalesInvoices.Include(x => x.Items).FirstOrDefaultAsync(x => x.Key == key, ct);
            if (invoice is null || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed)
                                || invoice.SapDocEntry is not { } adopted || invoice.SapDraftEntry != draftEntry)
                return;

            int? adoptedSerial = int.TryParse(invoice.TaxDocumentNumber?.Trim(), out var number) ? number : null;
            if (SapInvoicePendencies.DuplicateReason(draftEntry, adopted, adoptedSerial, match) is { } duplicate)
            {
                // Erro só quando a pendência nasce ou muda de texto; enquanto o estado persiste, cada rodada só registra.
                if (invoice.SapCancelPending && invoice.SapCancelPendingReason == duplicate)
                {
                    logger.LogDebug("Documento {Key}: pendência mantida — {Reason}", key, duplicate);
                    return;
                }

                logger.LogError("Documento {Key}: {Reason}", key, duplicate);
                if (SapInvoicePendencies.TrySet(invoice, duplicate, logger, ReasonMaxLength))
                    await db.SaveChangesAsync(ct);
                return;
            }

            var live = match?.LiveInvoices ?? [];
            if (!invoice.SapCancelPending || !SapInvoicePendencies.IsDuplicateInvoices(invoice.SapCancelPendingReason)
                || live.Count != 1 || live[0].DocEntry != adopted)
                return;

            logger.LogWarning("Documento {Key}: só a nota {DocEntry} do esboço {DraftEntry} segue viva; pendência de duplicidade resolvida.",
                key, adopted, draftEntry);
            SapInvoicePendencies.Clear(invoice);

            // A conferência do total que a duplicidade pulou na adoção.
            if (match!.Invoice is { TotalUnknown: false } kept && kept.DocEntry == adopted
                && Math.Abs(kept.DocTotal - invoice.GrandTotal) > SapAmountTolerance.Of(invoice.Items.Select(i => i.Quantity)))
                SapInvoicePendencies.TrySet(invoice,
                    SapSalesInvoiceIssueService.TotalMismatchMessage(kept.DocTotal, invoice.GrandTotal), logger, ReasonMaxLength);

            await db.SaveChangesAsync(ct);
        });
    }

    /// <summary>
    /// Nota adotada cancelada no SAP: antes de cancelar o documento, outra nota viva do mesmo esboço (draftKey) impede —
    /// cancelar devolveria os saldos com uma nota viva no SAP. Vira pendência. Busca falhou: o documento fica para a
    /// próxima rodada, sem cancelar.
    /// </summary>
    private async Task<SiblingCheck> CheckLiveSiblingAsync(LinkedInvoice item, SapInvoiceStatus row, CancellationToken ct)
    {
        if (draftKeyLookup is null || item.DraftEntry is not { } draftEntry)
            return SiblingCheck.NotChecked;

        SapDraftKeyMatch? match;
        try
        {
            match = await draftKeyLookup.FindAllByDraftKeyAsync(item.Kind, draftEntry, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "Nota {DocEntry} do documento {Key} cancelada no SAP; notas do esboço não conferidas: documento não cancelado nesta rodada.",
                item.DocEntry, item.Key);
            return SiblingCheck.Hold;
        }

        var others = match?.LiveInvoices.Where(i => i.DocEntry != item.DocEntry).ToList() ?? [];
        if (others.Count == 0)
            return SiblingCheck.NoLiveSibling;

        _heldWithLiveSibling.Add(item.Key);
        var reason = SapInvoicePendencies.AdoptedCancelledWithSiblingMessage(
            SapInvoicePendencies.InvoiceLabel(item.DocEntry, row.Serial),
            others.Select(o => SapInvoicePendencies.InvoiceLabel(o.DocEntry, o.Serial)));
        // Erro só quando a pendência nasce ou muda de texto; enquanto o estado persiste, cada rodada só registra.
        if (item.PendingReason != reason)
        {
            logger.LogError("Documento {Key}: {Reason}", item.Key, reason);
            await MarkCancelPendingAsync(item.Key, reason, ct);
        }
        else
            logger.LogDebug("Documento {Key}: pendência mantida — {Reason}", item.Key, reason);
        return SiblingCheck.Hold;
    }

    /// <summary>Resultado da conferência das outras notas do esboço quando a adotada foi cancelada no SAP.</summary>
    private enum SiblingCheck
    {
        /// <summary>Sem busca por draftKey (fonte indisponível neste modo, ou documento sem esboço): nada se confirma.</summary>
        NotChecked,
        /// <summary>Busca feita: nenhuma outra nota viva do esboço.</summary>
        NoLiveSibling,
        /// <summary>Outra nota viva, ou busca falhou: o documento não é cancelado nesta rodada.</summary>
        Hold,
    }

    /// <summary>
    /// Documento emitido pelo Siagro com a nota já no SAP. Do add-on só valem as linhas cuja chave é DESTA nota: o
    /// DBInvOne é compartilhado entre a empresa de produção e a de teste, e a linha casa só por DocEntry e filial. Entre
    /// as linhas desta nota, a autorizada vence (R16).
    /// </summary>
    /// <remarks>
    /// Cancelamento automático só com OINV.CANCELED = 'Y' (base da própria empresa). Cancelada só no InvOne vira
    /// pendência para conferir no SAP (R15): a empresa de teste é cópia da de produção, mesma chave inclusive.
    /// </remarks>
    /// <param name="answered">O add-on RESPONDEU por esta invoice. A não perguntada (fonte por nota, fora da janela) e a
    /// perguntada sem resposta (503, timeout, entidade não resolvida) não são "o add-on deixou de indicar cancelada": a
    /// pendência fica.</param>
    private async Task SyncIssuedAsync(LinkedInvoice item, SapInvoiceStatus row, IReadOnlyList<SapFiscalDocumentInfo> infos,
        bool answered, CancellationToken ct)
    {
        // Cancelada no SAP: em qualquer NfeStatus. OINV é da base certa (filial conferida em SyncOneAsync).
        if (row.Canceled == "Y")
        {
            var sibling = await CheckLiveSiblingAsync(item, row, ct);
            if (sibling == SiblingCheck.Hold)
                return;

            // Sem nota viva confirmada: a pendência da família da duplicidade ficou velha. Sai ANTES de cancelar, senão
            // ela venceria a recusa (prioridade 4 > 3) e o usuário leria "outra nota viva" sobre nota já cancelada.
            if (sibling == SiblingCheck.NoLiveSibling && SapInvoicePendencies.IsDuplicateFamily(item.PendingReason))
                await RunInCompanyScopeAsync(sp => ClearDuplicateFamilyPendencyAsync(sp, item.Key, ct));

            if (item.Kind == SapMarketingDocument.CreditMemo)
                await FollowCreditMemoCancellationAsync(item, ct);
            else
                await FollowIssuedCancellationAsync(item, ct);
            return;
        }

        // Rodada periódica: a duplicidade só é conferida de novo para quem já tem a pendência (pode ter sido resolvida).
        // O "Atualizar situação" confere sempre, depois daqui.
        if (SapInvoicePendencies.IsDuplicateInvoices(item.PendingReason))
            await ReconcileDuplicateInvoicesAsync(item.Key, item.DraftEntry!.Value, item.Kind, interactive: false, ct);

        // Nota do cliente (devolução): nada de NF-e própria — sem situação do add-on, sem "cancelada só no add-on".
        if (item.IsCustomerNote)
        {
            await SyncCustomerNoteAsync(item, ct);
            return;
        }

        var mine = infos.Where(i => BelongsToDocument(i, item, row)).ToList();

        if (infos.Count > 0 && mine.Count == 0)
            logger.LogWarning(
                "Situação do add-on fiscal para a invoice {DocEntry} ignorada: nenhuma chave ({AccessKeys}) é da NF {Number} série {Series} do documento de saída {Key}.",
                item.DocEntry, string.Join(", ", infos.Select(i => i.AccessKey)), item.TaxDocumentNumber ?? row.Serial?.ToString(),
                item.TaxDocumentSeries ?? row.SeriesStr, item.Key);

        var authorized = mine.FirstOrDefault(i => i.Authorized);
        // Rejeição sem chave (ex.: "Erro Interno" antes de gerar a chave) só vale quando a fonte escolheu a linha pela
        // empresa do InvOne deste banco do SAP (CompanyScoped): aí o par (empresa, DocEntry) já identifica a nota.
        // Autorizada e cancelada continuam exigindo a chave da nota.
        var rejected = mine.FirstOrDefault(i => i.Rejected && !i.Authorized)
                       ?? infos.FirstOrDefault(i => i.Rejected && !i.Authorized && i.CompanyScoped && i.AccessKey is null);

        // Rejeitada pode ser corrigida e reenviada pelo Fiscal no SAP: a autorização posterior também é acompanhada.
        if (authorized is not null && item.NfeStatus is NfeStatus.Processing or NfeStatus.Rejected)
            await RunInCompanyScopeAsync(sp => AuthorizeAsync(sp, item, row, authorized, ct));
        else if (authorized is null && rejected is not null && item.NfeStatus == NfeStatus.Processing)
            await RunInCompanyScopeAsync(sp => RejectAsync(sp, item, rejected, ct));

        if (mine.Any(i => i.Cancelled))
        {
            if (item.PendingReason is null)
                await MarkCancelPendingAsync(item.Key, InvOneOnlyCancelledMessage, ct);
        }
        else if (answered && IsAddonOnlyCancelledPendency(item.PendingReason))
        {
            // A condição sumiu (o add-on deixou de indicar cancelada): a pendência some junto.
            await RunInCompanyScopeAsync(sp => ClearPendencyAsync(sp, item.Key, item.PendingReason!, ct));
        }
    }

    /// <summary>Limpa a pendência só se ainda for da família da duplicidade (outra pendência fica).</summary>
    private async Task ClearDuplicateFamilyPendencyAsync(IServiceProvider sp, Guid key, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (invoice is null || !invoice.SapCancelPending || !SapInvoicePendencies.IsDuplicateFamily(invoice.SapCancelPendingReason))
            return;

        logger.LogInformation("Documento {Key}: nenhuma outra nota viva do esboço; pendência \"{Reason}\" resolvida.", key,
            invoice.SapCancelPendingReason);
        SapInvoicePendencies.Clear(invoice);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Limpa a pendência só se ainda for a do <paramref name="reason"/> (outra pendência fica).</summary>
    private static async Task ClearPendencyAsync(IServiceProvider sp, Guid key, string reason, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (invoice is null || !invoice.SapCancelPending || invoice.SapCancelPendingReason != reason)
            return;

        invoice.SapCancelPending = false;
        invoice.SapCancelPendingReason = null;
        invoice.SapCancelDetectedAt = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A chave do add-on é da nota do documento? nNF (9 dígitos a partir da posição 26) igual ao número do documento,
    /// comparado como número (o documento guarda com zeros à esquerda); série (3 dígitos a partir da posição 23)
    /// conferida quando conhecida. Sem número conhecido, ou sem chave válida, nada se confirma.
    /// </summary>
    private static bool BelongsToDocument(SapFiscalDocumentInfo info, LinkedInvoice item, SapInvoiceStatus row) =>
        BelongsToDocument(info,
            !string.IsNullOrWhiteSpace(item.TaxDocumentNumber) ? item.TaxDocumentNumber : row.Serial?.ToString(),
            !string.IsNullOrWhiteSpace(item.TaxDocumentSeries) ? item.TaxDocumentSeries : row.SeriesStr);

    /// <summary>
    /// A regra de <see cref="BelongsToDocument(SapFiscalDocumentInfo, LinkedInvoice, SapInvoiceStatus)"/> com o número e a
    /// série já escolhidos por quem chama (também a contra-nota da nota de entrada, GAC-1226 fatia 4).
    /// </summary>
    internal static bool BelongsToDocument(SapFiscalDocumentInfo info, string? number, string? series)
    {
        var key = info.AccessKey?.Trim();
        if (key is not { Length: AccessKeyLength } || !key.All(char.IsAsciiDigit))
            return false;

        if (!long.TryParse(number?.Trim(), out var expectedNumber) || long.Parse(key.Substring(25, 9)) != expectedNumber)
            return false;

        if (string.IsNullOrWhiteSpace(series))
            return true;

        return int.TryParse(series.Trim(), out var expectedSeries) && int.Parse(key.Substring(22, 3)) == expectedSeries;
    }

    private async Task AuthorizeAsync(IServiceProvider sp, LinkedInvoice item, SapInvoiceStatus row,
        SapFiscalDocumentInfo info, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == item.Key, ct);

        // Relido no escopo novo: outro caminho pode ter mudado o documento depois da leitura da rodada.
        if (invoice is null || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed)
                            || invoice.SapDocEntry != item.DocEntry
                            || invoice.NfeStatus is not (NfeStatus.Processing or NfeStatus.Rejected))
            return;

        var accessKey = info.AccessKey!.Trim();
        try
        {
            await sp.GetRequiredService<SalesInvoiceTaxDocumentDuplicateGuard>()
                .EnsureUniqueAsync(invoice.BranchCode ?? string.Empty, null, null, accessKey, invoice.Key);
        }
        catch (ApplicationException e)
        {
            logger.LogWarning("Autorização da invoice {DocEntry} não gravada no documento {Key}: {Reason}",
                item.DocEntry, item.Key, e.Message);
            return;
        }

        invoice.NfeStatus = NfeStatus.Authorized;
        invoice.ChaveNFe = accessKey;
        invoice.NfeProtocol = Cut(info.Protocol?.Trim(), ProtocolMaxLength);
        // Data do add-on (InvOne: Process.DataDeAutorizacao, conferida no banco real em 27/11/2026); sem ela, vale a hora
        // da sincronização que viu a nota autorizada.
        invoice.NfeAuthorizedAt = info.AuthorizedAt ?? clock.GetLocalNow().DateTime;
        invoice.NfeStatusReason = Cut(info.StatusReason ?? AuthorizedReason, ReasonMaxLength);

        if (string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber) && row.Serial is { } serial)
            invoice.TaxDocumentNumber = SapTaxDocumentFormat.Number(serial);
        if (string.IsNullOrWhiteSpace(invoice.TaxDocumentSeries) && !string.IsNullOrWhiteSpace(row.SeriesStr))
            invoice.TaxDocumentSeries = SapTaxDocumentFormat.Series(row.SeriesStr);

        invoice.UpdatedBy = SyncUser;
        invoice.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
    }

    private async Task RejectAsync(IServiceProvider sp, LinkedInvoice item, SapFiscalDocumentInfo info, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == item.Key, ct);

        if (invoice is null || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed)
                            || invoice.SapDocEntry != item.DocEntry || invoice.NfeStatus != NfeStatus.Processing)
            return;

        invoice.NfeStatus = NfeStatus.Rejected;
        invoice.NfeStatusReason = Cut(string.IsNullOrWhiteSpace(info.StatusReason) ? RejectedWithoutReasonMessage : info.StatusReason.Trim(),
            ReasonMaxLength);
        invoice.UpdatedBy = SyncUser;
        invoice.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Nota do Siagro cancelada no SAP: NfeStatus = Cancelled e o cancelamento pós-NF-e (<c>CancelAfterNfeAsync</c>),
    /// que cancela o documento e devolve os saldos de carga e contrato. O <c>ExecuteAsync</c> do cancelamento não serve:
    /// recusa documento com a nota já no SAP (trava de B10). NfeStatus e cancelamento no MESMO escopo e SaveChanges:
    /// recusa de regra de negócio não grava nada e vira pendência (escopo novo, o contexto do cancelamento está sujo).
    /// </summary>
    private async Task FollowIssuedCancellationAsync(LinkedInvoice item, CancellationToken ct)
    {
        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                // A trava do documento (a do Transmitir e do cancelamento pelo Siagro): cancelar por dois caminhos ao
                // mesmo tempo devolveria o saldo duas vezes. Ocupada: fica para a próxima rodada.
                var (acquired, emissionLock) = await TryLockDocumentAsync(sp, item.Key);
                if (!acquired)
                {
                    logger.LogInformation(
                        "Nota do documento de saída {Key} cancelada no SAP, mas o documento está em uso por outra operação; fica para a próxima rodada.",
                        item.Key);
                    return;
                }

                await using var _ = emissionLock;

                var db = sp.GetRequiredService<AppDbContext>();
                var invoice = await db.SalesInvoices.FirstOrDefaultAsync(x => x.Key == item.Key, ct);
                if (invoice is null || invoice.InvoiceStatus is not (InvoiceStatus.Pending or InvoiceStatus.Confirmed))
                    return;

                invoice.NfeStatus = NfeStatus.Cancelled;
                invoice.NfeCancelledAt ??= clock.GetLocalNow().DateTime;
                invoice.NfeCancellationReason ??= CancelledInSapReason;
                // O último retorno era o da autorização ("Autorizado o uso da NF-e."): não vale mais para a cancelada.
                invoice.NfeStatusReason = CancelledInSapReason;

                // Mesmo AppDbContext do escopo: o cancelamento lê a entidade rastreada, já com o NfeStatus novo.
                await sp.GetRequiredService<SalesInvoicesCancelService>().CancelAfterSapNoteCancelledAsync(item.Key, SyncUser);
            });
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            await MarkCancelPendingAsync(item.Key, e.Message, ct, sapNoteCancelled: true);
        }
    }

    /// <summary>
    /// Nota de crédito da devolução cancelada no SAP (<c>ORIN.CANCELED = 'Y'</c> da nota adotada; o estorno 'C' tem DocEntry
    /// próprio e nunca é lido como a nota da devolução). NF-e própria em processamento, autorizada ou já marcada cancelada:
    /// exatamente o caminho da venda (<see cref="FollowIssuedCancellationAsync"/>; o cancelamento pós-NF-e reabre a recusa).
    /// Nota pendente (sem NF-e autorizada, rejeitada, denegada) ou nota do cliente: o caminho do "Cancelar" da devolução com
    /// a nota pendente, pela entrada própria da sincronização (<c>CancelForSapCancelledCreditMemoAsync</c>), que tira a nota
    /// informada junto. Recusa de regra de negócio vira pendência e o documento fica intacto, como na venda.
    /// </summary>
    private async Task FollowCreditMemoCancellationAsync(LinkedInvoice item, CancellationToken ct)
    {
        if (!item.IsCustomerNote && item.NfeStatus is NfeStatus.Processing or NfeStatus.Authorized or NfeStatus.Cancelled)
        {
            await FollowIssuedCancellationAsync(item, ct);
            return;
        }

        try
        {
            await RunInCompanyScopeAsync(async sp =>
            {
                // A trava do documento (Transmitir, Informar, cancelamento pelo Siagro): ocupada, fica para a próxima rodada.
                var (acquired, emissionLock) = await TryLockDocumentAsync(sp, item.Key);
                if (!acquired)
                {
                    logger.LogInformation(
                        "Nota de crédito da devolução {Key} cancelada no SAP, mas o documento está em uso por outra operação; fica para a próxima rodada.",
                        item.Key);
                    return;
                }

                await using var _ = emissionLock;

                await sp.GetRequiredService<SalesInvoicesCancelService>()
                    .CancelForSapCancelledCreditMemoAsync(item.Key, item.DocEntry, SyncUser);
            });
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            // O contexto do cancelamento está sujo: a pendência vai por escopo novo.
            await MarkCancelPendingAsync(item.Key, e.Message, ct, sapNoteCancelled: true);
        }
    }

    /// <summary>
    /// Devolução com a nota de crédito da nota do CLIENTE (spec §7.3). Informada: nada a acompanhar — só sai a pendência da
    /// nota não concluída, que o "Informar" de novo resolveu. Sem a nota gravada no Siagro (o "Informar" parou depois de
    /// gravar a nota de crédito): pendência para informar de novo, só quando o esboço é comprovadamente o externo (pedido
    /// com a referência "X"); sem essa prova, nada.
    /// </summary>
    private async Task SyncCustomerNoteAsync(LinkedInvoice item, CancellationToken ct)
    {
        if (item.CustomerNoteInformed)
        {
            if (item.PendingReason == IncompleteCustomerNoteMessage)
                await RunInCompanyScopeAsync(sp => ClearPendencyAsync(sp, item.Key, IncompleteCustomerNoteMessage, ct));
            return;
        }

        var reference = requests is null
            ? null
            : await requests.FindDraftReferenceAsync(item.Key, item.DraftEntry!.Value, SapRequestDocumentType.SalesReturn);
        if (!SapDocumentRequestLog.IsExternalReference(reference))
        {
            logger.LogWarning(
                "Nota de crédito {DocEntry} da devolução {Key} sem situação de NF-e e sem esboço externo comprovado; nada feito.",
                item.DocEntry, item.Key);
            return;
        }

        if (item.PendingReason == IncompleteCustomerNoteMessage)
            return;

        // Com a trava do documento (revisão final B-M2): um "Informar" em andamento a segura e pode estar gravando a nota
        // agora. Ocupada: fica para a próxima rodada. Sob a trava, a devolução é relida: já informada (ou com outra nota
        // de crédito), nada a marcar.
        await RunInCompanyScopeAsync(async sp =>
        {
            var (acquired, emissionLock) = await TryLockDocumentAsync(sp, item.Key);
            if (!acquired)
            {
                logger.LogInformation(
                    "Nota do cliente da devolução {Key} lançada no SAP sem a nota no Siagro, mas o documento está em uso por outra operação; fica para a próxima rodada.",
                    item.Key);
                return;
            }

            await using var _ = emissionLock;

            var db = sp.GetRequiredService<AppDbContext>();
            var current = await db.SalesInvoices.AsNoTracking()
                .Where(x => x.Key == item.Key)
                .Select(x => new { x.TaxDocumentIssuedByThirdParty, x.SapDocEntry })
                .FirstOrDefaultAsync(ct);
            if (current is null || current.TaxDocumentIssuedByThirdParty || current.SapDocEntry != item.DocEntry)
                return;

            await MarkCancelPendingAsync(db, item.Key, IncompleteCustomerNoteMessage, ct);
        });
    }

    /// <summary>
    /// A trava do documento (a mesma do Transmitir, do Informar e do cancelamento pelo Siagro) para a sincronização.
    /// Ocupada: <c>Acquired = false</c>, e quem chama deixa o documento para a próxima rodada. Sem o serviço de trava no
    /// escopo (testes antigos), segue sem ela.
    /// </summary>
    private static async Task<(bool Acquired, IAsyncDisposable? Lock)> TryLockDocumentAsync(IServiceProvider sp, Guid key)
    {
        var emission = sp.GetService<NfeNumberReservationService>();
        if (emission is null)
            return (true, null);

        try
        {
            return (true, await emission.AcquireEmissionLockAsync(key));
        }
        catch (DefaultException)
        {
            // A trava devolve DefaultException só quando já está tomada por outra requisição.
            return (false, null);
        }
    }

    /// <summary>
    /// Documento com esboço ainda não efetivado (nunca transmitido, ou transmitido com resultado incerto). Pergunta à
    /// Service Layer pela referência do pedido que criou o esboço e, sem nota por ela, ao SAP pelo <c>OINV.draftKey</c>:
    /// virou nota → adota como o "Transmitir" faria; esboço aberto → nada; nenhum dos dois → pendência. Service Layer (ou
    /// o banco do SAP) fora do ar: pula o documento nesta rodada.
    /// </summary>
    /// <param name="interactive">"Atualizar situação": a falha vira mensagem para o usuário em vez de só log.</param>
    /// <returns>A falha da Service Layer (fora do ar) na rodada; nulo quando o documento foi conferido ou pulado.</returns>
    private async Task<Exception?> SyncDraftAsync(DraftOnlyInvoice item, bool interactive, CancellationToken ct)
    {
        Exception? unreachable = null;

        var reference = await requests!.FindDraftReferenceAsync(item.Key, item.DraftEntry, SapDocumentRequestLog.TypeOf(item.Kind));
        // Devolução: sem o pedido de criação não se sabe se o esboço é o da NF-e própria ou o da nota do cliente, e adotar
        // a nota do cliente como NF-e própria a poria em processamento à espera de um add-on que não a transmite.
        if (reference is null && (draftKeyLookup is null || item.Kind == SapMarketingDocument.CreditMemo))
        {
            logger.LogWarning("Esboço {DraftEntry} do documento de saída {Key} sem pedido de criação registrado; não conferido.",
                item.DraftEntry, item.Key);
            return null;
        }

        // Esboço da nota do CLIENTE ("Informar Nota Fiscal", referência "X"): só se procura a nota de crédito dele.
        var external = SapDocumentRequestLog.IsExternalReference(reference);

        await RunInCompanyScopeAsync(async sp =>
        {
            // A trava de emissão do "Transmitir": durante a efetivação o esboço já fechou e a nota ainda não é achada
            // pela referência — sem a trava, isso seria lido como "esboço sumiu". Ocupada: fica para a próxima rodada.
            var (acquired, emissionLock) = await TryLockDocumentAsync(sp, item.Key);
            if (!acquired)
            {
                if (interactive)
                    throw new DefaultException(SapSalesInvoiceDraftService.TransmittingMessage);
                return;
            }

            await using var _ = emissionLock;

            var db = sp.GetRequiredService<AppDbContext>();
            // Com as linhas: a adoção compara o total da nota do SAP com o do documento.
            var invoice = await db.SalesInvoices.Include(x => x.Items).FirstOrDefaultAsync(x => x.Key == item.Key, ct);
            if (invoice is null || invoice.InvoiceStatus != InvoiceStatus.Confirmed || invoice.SapDocEntry is not null
                || invoice.SapDraftEntry != item.DraftEntry)
                return;

            SapDocumentResult? found = null;
            SapDraftKeyMatch? match = null;
            SapDocumentResult? openDraft = null;
            SapDraftState? state = null;
            var foundBy = "referência";
            try
            {
                if (reference is not null)
                    found = await FindDocumentByReferenceAsync(item.Kind, reference, invoice.CardCode, ct);

                // Segunda fonte (R24): o draftKey que o SAP grava na nota, mesmo com o Comments editado no SAP. Também
                // com a nota achada pela referência: a adoção confere se há mais de uma nota viva do esboço.
                if (draftKeyLookup is not null && found is not null)
                {
                    // Nota já achada pela referência: a busca só confere duplicidade; falha dela não impede a adoção.
                    try
                    {
                        match = await draftKeyLookup.FindAllByDraftKeyAsync(item.Kind, item.DraftEntry, ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        logger.LogError(e, "Nota do documento {Key} adotada sem conferir notas duplicadas do esboço {DraftEntry}.",
                            item.Key, item.DraftEntry);
                    }
                }
                else if (draftKeyLookup is not null)
                {
                    match = await draftKeyLookup.FindAllByDraftKeyAsync(item.Kind, item.DraftEntry, ct);
                    if (match is not null)
                    {
                        found = match.Invoice;
                        foundBy = "draftKey";
                    }
                }

                // Nota do cliente: a nota de crédito existe (efetivada) ou não; o estado do esboço não importa — ele não
                // é da NF-e própria, e nem "fechado fora" nem "sumiu" valem para ele.
                if (!external)
                {
                    if (found is null && reference is null)
                    {
                        // Sem o pedido de criação não há referência para perguntar pelo esboço: nada mais a conferir.
                        logger.LogWarning(
                            "Esboço {DraftEntry} do documento de saída {Key} sem pedido de criação registrado e sem nota pelo draftKey; não conferido.",
                            item.DraftEntry, item.Key);
                        return;
                    }

                    if (found is null)
                        openDraft = await FindDraftByReferenceAsync(item.Kind, reference!, invoice.CardCode, ct);

                    // Nem nota nem esboço aberto pela referência: o DocEntry decide (R19) — o texto pode ter sido editado.
                    if (found is null && openDraft?.DocEntry != item.DraftEntry)
                        state = await serviceLayer!.GetDraftStateAsync(item.DraftEntry, ct);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Sem resposta não há como saber se o esboço sumiu: nenhuma pendência, tenta na próxima rodada.
                var connectivity = SapServiceLayerError.StopsTheRound(e);

                if (interactive)
                {
                    logger.LogWarning(e, "Falha da Service Layer ao conferir o esboço {DraftEntry} do documento {Key}.",
                        item.DraftEntry, item.Key);
                    throw connectivity || e is not DefaultException ? new DefaultException(SapUnavailableMessage) : e;
                }

                // Conectividade: o laço encerra a rodada dos esboços com um log só. Erro deste documento (ex.: recusa
                // definitiva do SAP para o filtro dele): só ele é pulado, os demais seguem.
                if (connectivity)
                    unreachable = e;
                else
                    logger.LogWarning(e, "Esboço {DraftEntry} do documento de saída {Key} não conferido nesta rodada.",
                        item.DraftEntry, item.Key);
                return;
            }

            if (external)
            {
                // A nota do cliente já está no SAP e o Siagro não a gravou: nada é adotado aqui (a nota informada nunca
                // passa pelo caminho da NF-e própria); o usuário informa de novo e o "Informar" conclui sem lançar outra.
                if (found is not null)
                {
                    logger.LogWarning(
                        "Nota de crédito {DocEntry} da nota do cliente da devolução {Key} lançada no SAP sem a nota no Siagro ({FoundBy}).",
                        found.DocEntry, item.Key, foundBy);
                    if (invoice.SapCancelPendingReason != IncompleteCustomerNoteMessage)
                        await MarkCancelPendingAsync(db, item.Key, IncompleteCustomerNoteMessage, ct);
                }

                return;
            }

            if (found is not null)
            {
                await SapSalesInvoiceIssueService.WarnRepeatedNumberAsync(db, invoice, found, logger);
                // A pendência do esboço sai dentro da adoção, ANTES da do total divergente (que, se houver, fica).
                SapSalesInvoiceIssueService.AdoptFoundInvoice(invoice, found, SyncUser, logger, match);
                await db.SaveChangesAsync(ct);

                logger.LogWarning("Nota {DocEntry} do documento {Key} adotada pela sincronização ({FoundBy}; referência {Reference}).",
                    found.DocEntry, item.Key, foundBy, reference);
                await CloseOpenConversionAsync(item, found.DocEntry);
                return;
            }

            if (openDraft?.DocEntry == item.DraftEntry || state == SapDraftState.Open)
            {
                if (state == SapDraftState.Open)
                    logger.LogWarning(
                        "Esboço {DraftEntry} do documento {Key} continua aberto no SAP, mas não é achado pela referência {Reference} (Comments editado?).",
                        item.DraftEntry, item.Key, reference);

                if (ClearVanishedDraftPendency(invoice))
                    await db.SaveChangesAsync(ct);
                return;
            }

            // O documento continua como está (Confirmado, com o esboço): quem resolve é o usuário.
            await MarkCancelPendingAsync(db, item.Key,
                state == SapDraftState.Closed ? DraftClosedOutsideMessage
                : item.Kind == SapMarketingDocument.CreditMemo ? ReturnVanishedDraftMessage
                : VanishedDraftMessage, ct);
        });

        return unreachable;
    }

    /// <summary>
    /// Nota pela referência na entidade do tipo: a nota de saída pela chamada de sempre (<c>Invoices</c>), a nota de
    /// crédito em <c>CreditNotes</c>. Nunca o documento de cancelamento.
    /// </summary>
    private Task<SapDocumentResult?> FindDocumentByReferenceAsync(SapMarketingDocument kind, string reference,
        string? cardCode, CancellationToken ct) =>
        kind == SapMarketingDocument.Invoice
            ? serviceLayer!.FindInvoiceByReferenceAsync(reference, cardCode, ct)
            : serviceLayer!.FindDocumentByReferenceAsync(kind, reference, cardCode, ct);

    /// <summary>Esboço aberto pela referência, só entre os do tipo (<c>DocObjectCode</c>).</summary>
    private Task<SapDocumentResult?> FindDraftByReferenceAsync(SapMarketingDocument kind, string reference,
        string? cardCode, CancellationToken ct) =>
        kind == SapMarketingDocument.Invoice
            ? serviceLayer!.FindDraftByReferenceAsync(reference, cardCode, ct)
            : serviceLayer!.FindDraftByReferenceAsync(reference, cardCode, kind, ct);

    /// <summary>
    /// A pendência do esboço (sumido ou fechado fora do Siagro) some quando o esboço volta a ser achado aberto ou a nota
    /// dele é adotada. Só ela: outra pendência (ex.: total divergente) fica.
    /// </summary>
    private static bool ClearVanishedDraftPendency(SalesInvoice invoice)
    {
        if (!invoice.SapCancelPending || !IsDraftPendency(invoice.SapCancelPendingReason))
            return false;

        invoice.SapCancelPending = false;
        invoice.SapCancelPendingReason = null;
        invoice.SapCancelDetectedAt = null;
        return true;
    }

    /// <summary>Último pedido de efetivação ainda não Succeeded: a nota adotada é o resultado dele.</summary>
    private async Task CloseOpenConversionAsync(DraftOnlyInvoice item, int docEntry)
    {
        try
        {
            var last = await requests!.LastAsync(item.Key, SapRequestOperation.ConvertDraft,
                SapDocumentRequestLog.TypeOf(item.Kind));
            if (last is not null && last.Status != SapRequestStatus.Succeeded)
                await requests.CloseAsync(last.Key, SapRequestStatus.Succeeded, item.DraftEntry, docEntry);
        }
        catch (Exception e)
        {
            // O documento já tem a nota; o pedido é só registro.
            logger.LogError(e, "Não foi possível fechar o pedido de efetivação do documento {Key}.", item.Key);
        }
    }

    /// <summary>
    /// Ramo do Documento de Entrada (<see cref="SapPurchaseInvoiceSyncService"/>, só registrado em SAPB1), no escopo da
    /// empresa; falha dele só vai para o log e não impede o carimbo da rodada. <paramref name="serviceLayerDown"/>: a rodada
    /// já achou a Service Layer fora — o ramo não a tenta de novo (revisão final BE-M3). <paramref name="withServiceLayer"/>:
    /// a rodada pode usar a Service Layer (registrada e com a guarda de ambiente aberta).
    /// </summary>
    /// <returns>A Service Layer ficou indisponível (cancelamento da contra-nota ou rodada já sem ela).</returns>
    private async Task<bool> SyncPurchaseInvoicesAsync(bool serviceLayerDown, bool withServiceLayer, CancellationToken ct)
    {
        // GAC-1226 fatia 4: os "Cancelar NF-e" da contra-nota em aberto continuam primeiro (o SAP só com a Service Layer da
        // rodada disponível).
        serviceLayerDown |= await ContinuePurchaseCancellationsAsync(withServiceLayer && !serviceLayerDown, ct);

        try
        {
            await RunInCompanyScopeAsync(sp =>
                sp.GetService<SapPurchaseInvoiceSyncService>()?.SyncAllAsync(ct, serviceLayerDown) ?? Task.CompletedTask);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "Falha na sincronização dos documentos de entrada da empresa {Company}.", _company.Code);
        }

        return serviceLayerDown;
    }

    /// <summary>Limpeza dos esboços órfãos, no fim da rodada; falha dela não impede o carimbo da rodada.</summary>
    private async Task CleanOrphanDraftsAsync(CancellationToken ct)
    {
        try
        {
            await RunInCompanyScopeAsync(sp =>
                sp.GetService<SapDraftOrphanCleaner>()?.ExecuteAsync(ct) ?? Task.CompletedTask);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "Falha na limpeza dos esboços órfãos do SAP da empresa {Company}.", _company.Code);
        }
    }

    private static string? Cut(string? text, int max) => text is null || text.Length <= max ? text : text[..max];
}
