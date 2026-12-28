using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Resultado de uma rodada. <c>Skipped</c> conta só os documentos novos do add-on que não entraram na cópia. <c>Message</c> é
/// aviso, não falha: a rodada não rodou porque outra está em andamento.
/// </summary>
public sealed record SapReceivedSyncResult(int NewDocuments, int UpdatedDocuments, int Skipped, string? Error, string? Message = null);

/// <summary>
/// Cópia incremental das NF-e recebidas do add-on fiscal para <see cref="ReceivedDfe"/> (GAC-1226 A2). Só em SAPB1, com a
/// cobertura fiscal de compra ligada, a conexão do add-on e na empresa padrão do deploy; fora disso não toca em nada.
/// <para>
/// Quatro cursores em <see cref="SapReceivedDocumentSyncState"/>: documentos, eventos de manifesto, histórico de situação e a
/// releitura em rodízio. O histórico do add-on não registra o lançamento no SAP, por isso as notas ainda não lançadas são
/// relidas por Id a cada rodada. Eventos e histórico só andam quando os documentos chegaram ao fim.
/// </para>
/// <para>
/// Com acúmulo (carga inicial, volta dos cursores) a rodada lê até acabar ou até <see cref="RunBudget"/>; cada lote é gravado
/// com o cursor dele e a rodada seguinte continua dali. Uma rodada por vez (<see cref="ISapReceivedDocumentSyncLock"/>).
/// </para>
/// <para>
/// O cursor passa pelos documentos pulados. Os de empresa do add-on sem filial voltam: a empresa fica registrada sem filial
/// em <see cref="SapAddonCompany"/> e, quando ela é resolvida, os cursores voltam à data de início (a cópia é idempotente).
/// </para>
/// <para>
/// Copia também o resumo da NF-e: a SEFAZ costuma liberar o XML completo só depois da manifestação. O add-on pode trazer o
/// completo no mesmo documento ou em outro, com a mesma chave; a cópia tem uma linha por filial e chave e vale nos dois casos.
/// </para>
/// <para>
/// ⚠️ As linhas são lidas sem os XMLs guardados nelas (<see cref="Header"/>) e entram no contexto como estavam no banco: só
/// as colunas alteradas são gravadas. Coluna fora da projeção não pode ser lida nem gravada aqui.
/// </para>
/// </summary>
public class SapReceivedDocumentSyncService(AppDbContext context, IConfiguration configuration, NfeIssuanceGate gate,
    TimeProvider clock, ILogger<SapReceivedDocumentSyncService> logger, ISapReceivedDocumentSyncLock runLock,
    ISapReceivedDocumentSource? source = null, SapServiceLayerOptions? sapOptions = null)
{
    public const string MissingSapDatabaseMessage = "O banco do SAP não está configurado (ConnectionStrings:SapDB).";
    public const string NoAddonCompanyMessage = "Nenhuma empresa do add-on fiscal corresponde ao banco do SAP desta instalação.";
    public const string CancelledAtSefazMessage =
        "A NF-e foi cancelada na SEFAZ pelo emitente. Cancele o documento de entrada.";

    public const string BusyMessage = "Já existe uma atualização em andamento.";
    public const string AddonReadFailedMessage = "Falha ao ler o banco do add-on fiscal.";
    public const string SaveFailedMessage = "Falha ao gravar a cópia das NF-e recebidas.";
    public const string OutsideDefaultCompanyMessage =
        "A cópia das NF-e recebidas roda só na empresa padrão desta instalação.";

    /// <summary>
    /// Tempo de uma rodada do job para ler documentos, eventos e histórico e para a releitura; o resto fica para a próxima.
    /// Menor que o intervalo do job (10 min). A situação da cobertura não entra nele (<see cref="RefreshCoverageAsync"/>).
    /// </summary>
    public static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(4);

    /// <summary>O do "Atualizar agora", para a rodada inteira: o Gateway corta a resposta em 100 s.</summary>
    public static readonly TimeSpan OnDemandBudget = TimeSpan.FromMinutes(1);

    private const int BatchSize = 500;

    private const int RecheckSize = 2000;
    private const int LastErrorMaxLength = 500;

    /// <summary>XMLs lidos por lote, no máximo, para descobrir o CNPJ de uma empresa do add-on.</summary>
    private const int MaxXmlAttempts = 5;

    /// <summary>Primeiro valor que não cabe em DECIMAL(18,2).</summary>
    private const decimal TotalLimit = 10_000_000_000_000_000m;

    /// <summary>Uma nota da cópia; a filial e a chave não mudam, então serve para contar cada nota uma vez só.</summary>
    private readonly HashSet<(string BranchCode, string AccessKey)> _created = [];
    private readonly HashSet<(string BranchCode, string AccessKey)> _updated = [];
    /// <summary>Ids dos documentos que o cursor passou sem copiar.</summary>
    private readonly HashSet<long> _skipped = [];

    /// <summary>Empresa antes sem filial foi resolvida: os documentos dela já pulados precisam ser lidos de novo.</summary>
    private bool _rewind;

    /// <summary>Quando a rodada para de ler lotes novos.</summary>
    private DateTimeOffset _deadline;

    /// <summary>"Atualizar agora": há um usuário esperando a resposta.</summary>
    private bool _onDemand;

    /// <summary>Filiais ativas e o CNPJ delas (só dígitos).</summary>
    private Dictionary<string, string> _branchTaxIds = [];

    /// <summary>Empresa do add-on → filial, só as já resolvidas.</summary>
    private Dictionary<int, string> _companyBranches = [];

    /// <summary>A rodada do job: onde a cópia não se aplica, não faz nada nem avisa (ele passa por todas as empresas).</summary>
    public virtual Task<SapReceivedSyncResult> ExecuteAsync(CancellationToken ct = default) => ExecuteAsync(RunBudget, onDemand: false, ct);

    /// <summary>"Atualizar agora": a mesma rodada, mas diz ao usuário por que não pode rodar. Isso não vai para o estado.</summary>
    public virtual async Task<SapReceivedSyncResult> ExecuteNowAsync(CancellationToken ct = default)
    {
        if (!gate.IsDefaultCompany) return new SapReceivedSyncResult(0, 0, 0, OutsideDefaultCompanyMessage);
        if (source is not { IsAvailable: true })
            return new SapReceivedSyncResult(0, 0, 0, UnavailableSapReceivedDocumentSource.NotConfiguredMessage);

        return await ExecuteAsync(OnDemandBudget, onDemand: true, ct);
    }

    private async Task<SapReceivedSyncResult> ExecuteAsync(TimeSpan budget, bool onDemand, CancellationToken ct)
    {
        _created.Clear();
        _updated.Clear();
        _skipped.Clear();
        _rewind = false;
        _onDemand = onDemand;

        if (source is not { IsAvailable: true } || !gate.IsDefaultCompany
            || await PurchaseCoverageSettings.TryReadAsync(context, configuration) is not { } settings)
            return Result(null);

        IAsyncDisposable? held;
        try
        {
            held = await runLock.TryAcquireAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "Cópia das NF-e recebidas do add-on fiscal: trava indisponível.");
            return Result(SaveFailedMessage);
        }

        // O estado é da execução que está rodando: nada é gravado aqui.
        if (held is null) return Result(null) with { Message = BusyMessage };

        _deadline = clock.GetUtcNow() + budget;
        try
        {
            await RunAsync(source, settings.StartDate, ct);
            return Result(null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Sem relançar: a próxima rodada é a retentativa, e a tela mostra o erro gravado. O texto técnico (servidor, banco,
            // login) só vai para o log.
            logger.LogError(e, "Falha na cópia das NF-e recebidas do add-on fiscal.");
            var message = e switch
            {
                SapAddonUnavailableException => AddonReadFailedMessage,
                DefaultException => e.Message,
                _ => SaveFailedMessage,
            };
            await RecordErrorAsync(message, ct);
            return Result(message);
        }
        finally
        {
            await ReleaseAsync(held);
        }
    }

    private async Task RecordErrorAsync(string message, CancellationToken ct)
    {
        try
        {
            // O que ficou pela metade no contexto não pode ir junto com o erro.
            context.ChangeTracker.Clear();
            var state = await LoadStateAsync(ct);
            state.LastRunAt = Now();
            state.LastError = Cut(message, LastErrorMaxLength);
            await context.SaveChangesAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "O erro da cópia das NF-e recebidas não pôde ser gravado.");
        }
    }

    private async Task ReleaseAsync(IAsyncDisposable held)
    {
        try
        {
            await held.DisposeAsync();
        }
        catch (Exception e)
        {
            // Conexão perdida no meio da rodada: a trava é da sessão e caiu com ela.
            logger.LogWarning(e, "A trava da cópia das NF-e recebidas não pôde ser liberada.");
        }
    }

    private bool HasTime => clock.GetUtcNow() < _deadline;

    private SapReceivedSyncResult Result(string? error) =>
        new(_created.Count, _updated.Except(_created).Count(), _skipped.Count, error);

    private async Task RunAsync(ISapReceivedDocumentSource addon, DateTime startDate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sapOptions?.SapDatabase))
            throw new DefaultException(MissingSapDatabaseMessage);

        var state = await LoadStateAsync(ct);
        if (state.StartDate != startDate)
        {
            await PositionCursorsAsync(addon, state, startDate, ct);
            await SaveAsync(state, ct);
        }

        var companyIds = await addon.CompanyIdsAsync(sapOptions.SapDatabase, ct);
        if (companyIds.Count == 0)
        {
            // A mensagem aparece para qualquer usuário da tela: o nome do banco fica só no log.
            logger.LogError("Nenhuma empresa do add-on fiscal com o banco do SAP {Database}.", sapOptions.SapDatabase);
            throw new DefaultException(NoAddonCompanyMessage);
        }

        await LoadBranchesAsync(companyIds, ct);
        if (_rewind)
        {
            await PositionCursorsAsync(addon, state, startDate, ct);
            await SaveAsync(state, ct);
        }

        while (await CopyDocumentsAsync(addon, companyIds, state, ct))
        {
            // Os cursores voltaram à data de início: lê de novo os documentos, ainda nesta rodada.
            if (!await ApplyEventsAsync(addon, companyIds, state, ct)) continue;

            await ApplyStatusHistoryAsync(addon, state, ct);
            break;
        }

        await RecheckAsync(addon, state, ct);
        await RefreshCoverageAsync(state, ct);

        state.LastRunAt = state.LastSuccessAt = Now();
        state.LastError = null;
        await SaveAsync(state, ct);
    }

    /// <summary>
    /// Volta os cursores à data de início. Não salva: quem chama grava junto com a filial resolvida, senão uma falha no meio
    /// deixaria a empresa resolvida e os documentos pulados para trás.
    /// </summary>
    private async Task PositionCursorsAsync(ISapReceivedDocumentSource addon, SapReceivedDocumentSyncState state,
        DateTime startDate, CancellationToken ct)
    {
        // "Primeiro − 1" porque o cursor guarda o último lido; tabela vazia devolve 0.
        state.LastDocumentId = Math.Max(0, await addon.FirstDocumentIdSinceAsync(startDate, ct) - 1);
        state.LastEventId = Math.Max(0, await addon.FirstEventIdSinceAsync(startDate, ct) - 1);
        state.LastStatusHistoryId = Math.Max(0, await addon.FirstStatusHistoryIdSinceAsync(startDate, ct) - 1);
        state.RecheckCursor = 0;
        state.StartDate = startDate;
        _rewind = false;
    }

    // ---------- documentos ----------

    /// <summary>Copia os documentos novos. True = chegou ao fim; false = acabou o tempo da rodada.</summary>
    private async Task<bool> CopyDocumentsAsync(ISapReceivedDocumentSource addon, IReadOnlySet<int> companyIds,
        SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        while (HasTime)
        {
            var documents = await addon.DocumentsAfterAsync(state.LastDocumentId, BatchSize, ct);
            if (documents.Count > 0)
            {
                var (_, skipped) = await UpsertAsync(addon, documents, companyIds, ct);
                _skipped.ExceptWith(documents.Select(d => d.Id)); // pulado antes da volta dos cursores e copiado agora
                _skipped.UnionWith(skipped);

                if (_rewind)
                {
                    await PositionCursorsAsync(addon, state, state.StartDate!.Value, ct);
                    await SaveAsync(state, ct);
                    continue;
                }

                state.LastDocumentId = documents[^1].Id;
                await SaveAsync(state, ct);
            }

            if (documents.Count < BatchSize) return true;
        }

        return false;
    }

    /// <summary>
    /// Inclui ou atualiza por filial + chave, sem salvar. Devolve a linha de cada documento copiado e os Ids dos pulados.
    /// </summary>
    private async Task<(List<(ReceivedDfe Row, SapReceivedDocumentRow Document)> Applied, List<long> Skipped)> UpsertAsync(
        ISapReceivedDocumentSource addon, IReadOnlyList<SapReceivedDocumentRow> documents, IReadOnlySet<int> companyIds,
        CancellationToken ct)
    {
        var ofSapCompany = documents.Where(d => d.CompanyId is { } id && companyIds.Contains(id)).ToList();
        await ResolveBranchesAsync(addon, ofSapCompany, ct);

        var accepted = ofSapCompany
            .Where(d => _companyBranches.ContainsKey(d.CompanyId!.Value) && AccessKeyOf(d) is not null)
            .Select(d => (Document: d, Id: (BranchCode: _companyBranches[d.CompanyId!.Value], AccessKey: AccessKeyOf(d)!)))
            .ToList();
        var applied = new List<(ReceivedDfe Row, SapReceivedDocumentRow Document)>();
        var skipped = documents.Select(d => d.Id).Except(accepted.Select(a => a.Document.Id)).ToList();
        if (accepted.Count == 0) return (applied, skipped);

        // Uma consulta por lote; o dicionário também resolve a mesma chave repetida no lote.
        var rows = (await TrackAsync(RowsByKey(context, accepted.Select(a => a.Id.BranchCode).Distinct().ToList(),
            accepted.Select(a => a.Id.AccessKey).Distinct().ToList()), ct)).ToDictionary(x => (x.BranchCode, x.AccessKey));

        foreach (var (document, id) in accepted)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                row = new ReceivedDfe
                {
                    BranchCode = id.BranchCode, AccessKey = id.AccessKey, Nsu = 0, Source = ReceivedDfeSource.SapAddon,
                    CreatedAt = clock.GetLocalNow(),
                };
                context.ReceivedDfes.Add(row);
                rows[id] = row;
                _created.Add(id);
            }
            else if (row.Source != ReceivedDfeSource.SapAddon)
            {
                skipped.Add(document.Id);
                continue;
            }

            applied.Add((row, document));
        }

        // Documento de entrada anterior à cópia da NF-e. Antes do cabeçalho: a cancelada na SEFAZ avisa o documento.
        await PurchaseInvoiceReceivedDfeLink.LinkExistingAsync(context, applied.Select(a => a.Row), ct);
        await ApplyAsync(applied, mirrorSap: false, ct);
        return (applied, skipped);
    }

    /// <summary>
    /// Copia o cabeçalho do add-on. O que é da SEFAZ e do emitente não some quando o add-on vem sem valor. Cancelada nunca
    /// volta a autorizada, e a que acabou de ser cancelada avisa o documento de entrada, sem cancelá-lo.
    /// <para>
    /// A mesma chave pode estar em dois documentos do add-on (resumo e completo): a linha fica com o de Id maior, e o menor só
    /// completa o que falta. Os campos do SAP (nota, rascunho, quem lançou) só espelham o add-on, inclusive vazio, na releitura
    /// do próprio documento da linha (<paramref name="mirrorSap"/>); fora dela, documento sem nota não apaga a nota do outro.
    /// </para>
    /// </summary>
    private async Task ApplyAsync(IEnumerable<(ReceivedDfe Row, SapReceivedDocumentRow Document)> pairs, bool mirrorSap,
        CancellationToken ct)
    {
        var cancelledEntries = new List<int>();

        foreach (var (row, d) in pairs)
        {
            if (ApplyHeader(row, d, mirrorSap) && row.PurchaseInvoiceDocEntry is { } entry) cancelledEntries.Add(entry);
            CountIfChanged(row);
        }

        if (cancelledEntries.Count == 0) return;

        foreach (var invoice in await EnteredInvoices(context, cancelledEntries).ToListAsync(ct))
        {
            // Aviso novo no lugar do que houver: a hora é a desta detecção.
            PurchaseInvoiceSapTracking.ClearPending(invoice);
            PurchaseInvoiceSapTracking.SetPending(invoice, CancelledAtSefazMessage, Now());
        }
    }

    /// <summary>
    /// O mapeamento de um documento do add-on sobre a linha, também usado pela releitura da prévia da entrada. True = a
    /// NF-e acabou de ser cancelada.
    /// </summary>
    internal static bool ApplyHeader(ReceivedDfe row, SapReceivedDocumentRow d, bool mirrorSap)
    {
        var older = row.AddonDocumentId > d.Id;
        if (!older)
        {
            row.AddonDocumentId = d.Id;
            row.AddonStatusId = d.StatusId;
        }

        // Posições da chave (base 1): 23-25 série, 26-34 número. O add-on guarda no lugar do número o da nota no SAP.
        row.Series = int.Parse(row.AccessKey.AsSpan(22, 3), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        row.Number = int.Parse(row.AccessKey.AsSpan(25, 9), CultureInfo.InvariantCulture);

        row.IssuerTaxId = Pick(Text(NfeText.AlphaNumeric(d.IssuerTaxId), 14), row.IssuerTaxId, older);
        row.IssuerName = Pick(Text(d.IssuerName, 200), row.IssuerName, older);
        row.IssueDate = Pick(AtBrasilia(d.IssueDate), row.IssueDate, older);
        row.TotalValue = Pick(TotalOf(d.Total), row.TotalValue, older);
        row.Cfop = Pick(Text(d.Cfop, 10), row.Cfop, older);
        // Com documento de entrada vale o papel dele (PurchaseInvoiceReceivedDfeLink e o recálculo da caixa).
        if (row.PurchaseInvoiceDocEntry is null) row.FutureDeliveryRole = PurchaseInvoiceReceivedDfeLink.RoleFromCfop(row);
        row.OperationNature = Pick(Text(d.OperationNature, 200), row.OperationNature, older);
        row.CardCode = Pick(Text(d.CardCode, 15), row.CardCode, older);

        var posted = d.DocEntry is > 0;
        if (older ? posted && row.SapDocEntry is null : mirrorSap || posted || row.SapDocEntry is null)
        {
            row.SapDocEntry = posted ? d.DocEntry : null;
            row.SapDocType = d.DocTypeId;
            row.SapIsDraft = d.IsDraft;
            row.SapPostedAt = d.SapPostedAt;
            row.SapPostedBy = Text(d.SapPostedBy, 100);
        }

        if (d.StatusId != SapAddonReceivedCodes.StatusCancelledAtSefaz || row.Situation == DfeInvoiceSituation.Cancelled)
            return false;

        row.Situation = DfeInvoiceSituation.Cancelled;
        return true;
    }

    private void CountIfChanged(ReceivedDfe row)
    {
        if (context.Entry(row).State == EntityState.Modified) _updated.Add((row.BranchCode, row.AccessKey));
    }

    // ---------- filial da empresa do add-on ----------

    /// <summary>Só filiais ativas: gravar linha nova em filial inativa é recusado e pararia a cópia das outras.</summary>
    private async Task LoadBranchesAsync(IReadOnlySet<int> companyIds, CancellationToken ct)
    {
        var branches = await context.Branchs.AsNoTracking().Where(b => !b.Inactive).OrderBy(b => b.Code)
            .Select(b => new { b.Code, b.TaxId }).ToListAsync(ct);
        _branchTaxIds = branches.ToDictionary(b => b.Code!, b => NfeText.AlphaNumeric(b.TaxId));

        var companies = await context.SapAddonCompanies.ToListAsync(ct);
        foreach (var company in companies.Where(c => c is { BranchCode: null, RecipientTaxId: not null }
                                                     && companyIds.Contains(c.CompanyId)))
        {
            // CNPJ já lido e filial cadastrada depois: resolve sem esperar documento novo da empresa.
            if (BranchOf(company.RecipientTaxId!) is not { } branchCode) continue;

            company.BranchCode = branchCode;
            company.ResolvedAt = Now();
            _rewind = true;
        }

        _companyBranches = companies.Where(c => c.BranchCode is not null && _branchTaxIds.ContainsKey(c.BranchCode))
            .ToDictionary(c => c.CompanyId, c => c.BranchCode!);
    }

    private string? BranchOf(string taxId) =>
        _branchTaxIds.Where(b => b.Value == taxId).Select(b => b.Key).FirstOrDefault();

    /// <summary>
    /// O add-on não diz de que CNPJ é a empresa: lê o XML de um documento de cada empresa do lote ainda sem filial (até
    /// <see cref="MaxXmlAttempts"/>, se não trouxer o destinatário) e casa o destinatário com o cadastro. A que não casar fica
    /// registrada sem filial e é tentada de novo; resolvida depois, os cursores voltam para copiar o que foi pulado.
    /// </summary>
    private async Task ResolveBranchesAsync(ISapReceivedDocumentSource addon, IEnumerable<SapReceivedDocumentRow> documents,
        CancellationToken ct)
    {
        var unresolved = documents.Where(d => !_companyBranches.ContainsKey(d.CompanyId!.Value)).GroupBy(d => d.CompanyId!.Value);

        foreach (var company in unresolved.ToList())
        {
            string? taxId = null;
            // O resumo não tem destinatário: só entra se faltar NF-e completa.
            foreach (var document in company.OrderByDescending(d => d.XmlTypeId == SapAddonReceivedCodes.XmlTypeNfe)
                         .ThenByDescending(d => AccessKeyOf(d) is not null).Take(MaxXmlAttempts))
            {
                taxId = await RecipientTaxIdAsync(addon, document.Id, ct);
                if (taxId is not null) break;
            }

            var branchCode = taxId is null ? null : BranchOf(taxId);
            var row = await context.SapAddonCompanies.FirstOrDefaultAsync(c => c.CompanyId == company.Key, ct);
            if (row is null)
                row = context.SapAddonCompanies.Add(new SapAddonCompany { CompanyId = company.Key }).Entity;
            else if (row.BranchCode is null && branchCode is not null)
                _rewind = true;

            row.RecipientTaxId = taxId ?? row.RecipientTaxId;
            row.BranchCode = branchCode;
            row.ResolvedAt = Now();

            if (branchCode is not null)
                _companyBranches[company.Key] = branchCode;
            else
                logger.LogWarning("Empresa {Company} do add-on fiscal sem filial ({Reason}). Documentos dela pulados até a "
                                  + "filial ser identificada.", company.Key,
                    taxId is null ? "nenhum XML lido informa o destinatário" : "nenhuma filial ativa com o CNPJ do destinatário");
        }
    }

    private async Task<string?> RecipientTaxIdAsync(ISapReceivedDocumentSource addon, long documentId, CancellationToken ct)
    {
        try
        {
            if (await addon.XmlAsync(documentId, ct) is not { } xml) return null;

            var infNfe = SupplierNfeXmlReader.Read(xml).InfNfe;
            var ns = infNfe.Name.Namespace;
            var taxId = NfeText.AlphaNumeric(infNfe.Element(ns + "dest")?.Element(ns + "CNPJ")?.Value);
            return taxId.Length == 14 ? taxId : null;
        }
        catch (DefaultException e) when (e is not SapAddonUnavailableException)
        {
            // XML corrompido ou que não é NF-e: um documento ruim não pode parar a cópia. Add-on fora do ar para.
            logger.LogWarning(e, "XML do documento {Document} do add-on fiscal ilegível.", documentId);
            return null;
        }
    }

    // ---------- eventos, histórico e releitura ----------

    /// <summary>Marca as confirmações da operação aceitas. False = os cursores voltaram à data de início.</summary>
    private async Task<bool> ApplyEventsAsync(ISapReceivedDocumentSource addon, IReadOnlySet<int> companyIds,
        SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        while (HasTime)
        {
            var events = await addon.EventsAfterAsync(state.LastEventId, BatchSize, ct);
            if (events.Count == 0) return true;

            var confirmations = events
                .Where(e => e is
                {
                    EventId: SapAddonReceivedCodes.EventOperationConfirmation,
                    StatusId: SapAddonReceivedCodes.StatusOperationConfirmed,
                })
                .GroupBy(e => e.DocumentId).ToDictionary(g => g.Key, g => g.First());

            var confirmed = (await TrackAsync(RowsByAddonId(context, confirmations.Keys.ToList()), ct))
                .Select(r => (Row: r, DocumentId: r.AddonDocumentId!.Value)).ToList();

            // Documento que a cópia não tem por esse Id: chegou depois da leitura desta rodada, é anterior à data de início ou é
            // o resumo de uma linha que já ficou com o completo. Sem copiá-lo a confirmação se perderia. O cursor de documentos
            // não anda.
            var missing = confirmations.Keys.Except(confirmed.Select(c => c.DocumentId)).ToList();
            if (missing.Count > 0)
            {
                var (applied, _) = await UpsertAsync(addon, await addon.DocumentsByIdAsync(missing, ct), companyIds, ct);
                confirmed.AddRange(applied.Select(a => (a.Row, a.Document.Id)));
            }

            foreach (var (row, documentId) in confirmed)
            {
                if (row.ManifestationStatus == DfeManifestationStatus.Confirmed) continue;

                row.ManifestationStatus = DfeManifestationStatus.Confirmed;
                row.OperationConfirmedAt = AtBrasilia(confirmations[documentId].DateAdd);
                CountIfChanged(row);
            }

            if (_rewind)
            {
                // Os documentos pulados da empresa que acabou de ser resolvida precisam ser lidos.
                await PositionCursorsAsync(addon, state, state.StartDate!.Value, ct);
                await SaveAsync(state, ct);
                return false;
            }

            state.LastEventId = events[^1].Id;
            await SaveAsync(state, ct);

            if (events.Count < BatchSize) return true;
        }

        return true;
    }

    private async Task ApplyStatusHistoryAsync(ISapReceivedDocumentSource addon, SapReceivedDocumentSyncState state,
        CancellationToken ct)
    {
        while (HasTime)
        {
            var history = await addon.StatusHistoryAfterAsync(state.LastStatusHistoryId, BatchSize, ct);
            if (history.Count == 0) return;

            await RereadAsync(addon,
                await TrackAsync(RowsByAddonId(context, history.Select(h => h.DocumentId).Distinct().ToList()), ct), ct);
            state.LastStatusHistoryId = history[^1].Id;
            await SaveAsync(state, ct);

            if (history.Count < BatchSize) return;
        }
    }

    /// <summary>
    /// O add-on não registra no histórico o lançamento no SAP: relê, em rodízio, as notas da cópia ainda sem nota efetiva e
    /// sem entrada. Cada lote é gravado com o cursor dele; acabado o tempo da rodada, a seguinte continua dali.
    /// </summary>
    private async Task RecheckAsync(ISapReceivedDocumentSource addon, SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        if (!HasTime) return;

        var keys = await RecheckQuery(context, state.RecheckCursor).ToListAsync(ct);
        foreach (var chunk in keys.Chunk(BatchSize))
        {
            if (!HasTime) return;

            await RereadAsync(addon, await TrackAsync(RowsById(context, chunk.Select(k => k.Id).ToList()), ct), ct);
            state.RecheckCursor = chunk[^1].AddonDocumentId;
            await SaveAsync(state, ct);
        }

        if (keys.Count == RecheckSize) return;

        state.RecheckCursor = 0; // chegou ao fim: a próxima recomeça
        await SaveAsync(state, ct);
    }

    /// <summary>Relê no add-on os documentos das linhas da cópia e reaplica o cabeçalho.</summary>
    private async Task RereadAsync(ISapReceivedDocumentSource addon, List<ReceivedDfe> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;

        var documents = (await addon.DocumentsByIdAsync(rows.Select(r => r.AddonDocumentId!.Value).Distinct().ToList(), ct))
            .ToDictionary(d => d.Id);

        await ApplyAsync(rows.Where(r => documents.ContainsKey(r.AddonDocumentId!.Value))
            .Select(r => (r, documents[r.AddonDocumentId!.Value])).ToList(), mirrorSap: true, ct);
    }

    // ---------- cobertura ----------

    /// <summary>
    /// Situação da cobertura e papel na entrega futura das linhas com entrada, das entradas mais novas para as mais
    /// antigas. O "Atualizar agora" para no tempo dele; a rodada do job sempre vai até o fim, e por isso nenhuma linha fica desatualizada além dela.
    /// </summary>
    private async Task RefreshCoverageAsync(SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        if (_onDemand && !HasTime) return;

        var rowIds = await EnteredRowIds(context).ToListAsync(ct);

        foreach (var chunk in rowIds.Chunk(BatchSize))
        {
            if (_onDemand && !HasTime) return;

            await ReceivedDfeCoverageSituationCalculator.RefreshAsync(context, chunk, ct);
            await SaveAsync(state, ct);
        }
    }

    // ---------- estado ----------

    private async Task<SapReceivedDocumentSyncState> LoadStateAsync(CancellationToken ct) =>
        await context.SapReceivedDocumentSyncStates.FirstOrDefaultAsync(s => s.Key == 1, ct)
        ?? context.SapReceivedDocumentSyncStates.Add(new SapReceivedDocumentSyncState()).Entity;

    /// <summary>Grava o lote junto com o cursor dele e esvazia o contexto, que senão cresceria a rodada inteira.</summary>
    private async Task SaveAsync(SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();
        context.Attach(state);
    }

    // ---------- consultas (separadas para o teste de tradução para SQL Server) ----------

    /// <summary>
    /// Lê as linhas projetadas por <see cref="Header"/> e as põe no contexto como inalteradas (a que já está nele é
    /// aproveitada). Seguro porque o contexto é só desta rodada e se esvazia a cada <see cref="SaveAsync"/>.
    /// </summary>
    private async Task<List<ReceivedDfe>> TrackAsync(IQueryable<ReceivedDfe> query, CancellationToken ct)
    {
        var rows = await query.AsNoTracking().ToListAsync(ct);
        var local = context.ReceivedDfes.Local; // fora do laço: cada acesso à propriedade procura alterações no contexto
        return rows.Select(r => local.FindEntry(r.Id)?.Entity ?? context.Attach(r).Entity).ToList();
    }

    /// <summary>Tudo o que esta cópia lê ou grava da linha; nunca os XMLs.</summary>
    private static readonly Expression<Func<ReceivedDfe, ReceivedDfe>> Header = x => new ReceivedDfe
    {
        Id = x.Id, BranchCode = x.BranchCode, AccessKey = x.AccessKey, Source = x.Source, Situation = x.Situation,
        ManifestationStatus = x.ManifestationStatus, OperationConfirmedAt = x.OperationConfirmedAt,
        PurchaseInvoiceDocEntry = x.PurchaseInvoiceDocEntry, AddonDocumentId = x.AddonDocumentId, AddonStatusId = x.AddonStatusId,
        Number = x.Number, Series = x.Series, IssuerTaxId = x.IssuerTaxId, IssuerName = x.IssuerName, IssueDate = x.IssueDate,
        TotalValue = x.TotalValue, Cfop = x.Cfop, OperationNature = x.OperationNature, CardCode = x.CardCode,
        SapDocEntry = x.SapDocEntry, SapDocType = x.SapDocType, SapIsDraft = x.SapIsDraft, SapPostedAt = x.SapPostedAt,
        SapPostedBy = x.SapPostedBy, FutureDeliveryRole = x.FutureDeliveryRole,
    };

    internal static IQueryable<ReceivedDfe> RowsByKey(AppDbContext context, List<string> branchCodes, List<string> accessKeys) =>
        context.ReceivedDfes.Where(x => branchCodes.Contains(x.BranchCode) && accessKeys.Contains(x.AccessKey)).Select(Header);

    internal static IQueryable<ReceivedDfe> RowsByAddonId(AppDbContext context, List<long> addonIds) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.AddonDocumentId != null
                                        && addonIds.Contains(x.AddonDocumentId.Value)).Select(Header);

    internal static IQueryable<ReceivedDfe> RowsById(AppDbContext context, List<int> ids) =>
        context.ReceivedDfes.Where(x => ids.Contains(x.Id)).Select(Header);

    internal sealed record RecheckKey(int Id, long AddonDocumentId);

    /// <summary>Só as chaves, que o índice cobre: com o cabeçalho junto, o SQL Server prefere varrer a tabela.</summary>
    internal static IQueryable<RecheckKey> RecheckQuery(AppDbContext context, long cursor) =>
        context.ReceivedDfes
            .Where(x => x.AddonDocumentId > cursor && x.Source == ReceivedDfeSource.SapAddon
                        && (x.SapDocEntry == null || x.SapIsDraft) && x.PurchaseInvoiceDocEntry == null
                        && x.Situation != DfeInvoiceSituation.Cancelled)
            .OrderBy(x => x.AddonDocumentId).Take(RecheckSize).Select(x => new RecheckKey(x.Id, x.AddonDocumentId!.Value));

    internal static IQueryable<int> EnteredRowIds(AppDbContext context) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.PurchaseInvoiceDocEntry != null)
            .Select(x => x.PurchaseInvoiceDocEntry!.Value).Distinct().OrderByDescending(x => x);

    /// <summary>Documentos de entrada das linhas informadas, fora os cancelados.</summary>
    internal static IQueryable<PurchaseInvoice> EnteredInvoices(AppDbContext context, List<int> rowIds) =>
        context.PurchaseInvoices.Where(i => rowIds.Contains(i.RowId) && i.InvoiceStatus != InvoiceStatus.Cancelled);

    // ---------- valores ----------

    /// <summary>
    /// Chave com 44 posições; nula se não for. O CNPJ do emitente pode ter letras maiúsculas (desde 07/2026); a série e o
    /// número (posições 23 a 34) são sempre dígitos.
    /// </summary>
    private static string? AccessKeyOf(SapReceivedDocumentRow document) =>
        document.AccessKey?.Trim() is { Length: 44 } key
        && key.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c)) && key[22..34].All(char.IsAsciiDigit)
            ? key
            : null;

    /// <summary>O valor novo vence o atual, a não ser que venha do documento mais antigo da mesma chave.</summary>
    private static T? Pick<T>(T? value, T? current, bool older) => older ? current ?? value : value ?? current;

    /// <summary>
    /// Arredondado como a coluna, senão a linha pareceria alterada a cada releitura. Valor que não cabe nela vira nulo: um
    /// documento ruim não pode parar a gravação do lote.
    /// </summary>
    private static decimal? TotalOf(decimal? value) =>
        value is { } total && Math.Abs(total) < TotalLimit
        && Math.Round(total, 2, MidpointRounding.AwayFromZero) is var rounded && Math.Abs(rounded) < TotalLimit
            ? rounded
            : null;

    /// <summary>Horário local do servidor, como as demais datas do SAP.</summary>
    private DateTime Now() => clock.GetLocalNow().DateTime;

    /// <summary>As datas do add-on não têm fuso: são de Brasília. Data absurda não pode derrubar a conversão.</summary>
    private static DateTimeOffset? AtBrasilia(DateTime? value)
    {
        if (value is not { Year: > 1900 and < 9999 } date) return null;

        var local = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, NfeIssueInputAssembler.BrasiliaZone.GetUtcOffset(local));
    }

    private static string? Text(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Cut(value.Trim(), maxLength);

    private static string Cut(string value, int maxLength) => value.Length > maxLength ? value[..maxLength] : value;
}
