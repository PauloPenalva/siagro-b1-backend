using System.Globalization;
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

/// <summary>Resultado de uma rodada. <c>Skipped</c> conta só os documentos novos do add-on que não entraram na cópia.</summary>
public sealed record SapReceivedSyncResult(int NewDocuments, int UpdatedDocuments, int Skipped, string? Error);

/// <summary>
/// Cópia incremental das NF-e recebidas do add-on fiscal para <see cref="ReceivedDfe"/> (GAC-1226 A2). Só em SAPB1, com a
/// cobertura fiscal de compra ligada, a conexão do add-on e na empresa padrão do deploy; fora disso não toca em nada.
/// <para>
/// Quatro cursores em <see cref="SapReceivedDocumentSyncState"/>: documentos, eventos de manifesto, histórico de situação e a
/// releitura em rodízio. O histórico do add-on não registra o lançamento no SAP, por isso as notas ainda não lançadas são
/// relidas por Id a cada rodada. Eventos e histórico só andam quando os documentos chegaram ao fim: antes disso o evento de
/// um documento ainda não copiado se perderia.
/// </para>
/// <para>
/// ⚠️ Documento pulado (empresa do add-on sem filial, chave inválida) não volta: o cursor passa por ele. Cadastrada a filial
/// que faltava, os anteriores só entram mudando a data de início da cobertura de compra, que reposiciona os cursores.
/// </para>
/// </summary>
public class SapReceivedDocumentSyncService(AppDbContext context, IConfiguration configuration, NfeIssuanceGate gate,
    TimeProvider clock, ILogger<SapReceivedDocumentSyncService> logger, ISapReceivedDocumentSource? source = null,
    SapServiceLayerOptions? sapOptions = null)
{
    public const string MissingSapDatabaseMessage = "O banco do SAP não está configurado (ConnectionStrings:SapDB).";
    public const string NoAddonCompanyMessage = "Nenhuma empresa do add-on fiscal corresponde ao banco do SAP {0}.";
    public const string CancelledAtSefazMessage =
        "A NF-e foi cancelada na SEFAZ pelo emitente. Cancele o documento de entrada.";

    private const int BatchSize = 500;

    /// <summary>Teto de lotes por rodada de cada leitura; o resto fica para a próxima.</summary>
    private const int MaxBatches = 20;

    private const int RecheckSize = 2000;
    private const int LastErrorMaxLength = 500;

    /// <summary>Uma nota da cópia; a filial e a chave não mudam, então serve para contar cada nota uma vez só.</summary>
    private readonly HashSet<(string BranchCode, string AccessKey)> _created = [];
    private readonly HashSet<(string BranchCode, string AccessKey)> _updated = [];
    private int _skipped;

    /// <summary>Filiais ativas e o CNPJ delas (só dígitos).</summary>
    private Dictionary<string, string> _branchTaxIds = [];

    /// <summary>Empresa do add-on → filial, só as já resolvidas.</summary>
    private Dictionary<int, string> _companyBranches = [];

    public virtual async Task<SapReceivedSyncResult> ExecuteAsync(CancellationToken ct = default)
    {
        _created.Clear();
        _updated.Clear();
        _skipped = 0;

        if (source is not { IsAvailable: true } || !gate.IsDefaultCompany
            || await PurchaseCoverageSettings.TryReadAsync(context, configuration) is not { } settings)
            return Result(null);

        try
        {
            await RunAsync(source, settings.StartDate, ct);
            return Result(null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Sem relançar: a próxima rodada é a retentativa, e a tela mostra o erro gravado.
            logger.LogError(e, "Falha na cópia das NF-e recebidas do add-on fiscal.");

            // O que ficou pela metade no contexto não pode ir junto com o erro.
            context.ChangeTracker.Clear();
            var state = await LoadStateAsync(ct);
            state.LastRunAt = Now();
            state.LastError = Cut(e.Message, LastErrorMaxLength);
            await context.SaveChangesAsync(ct);
            return Result(e.Message);
        }
    }

    private SapReceivedSyncResult Result(string? error) =>
        new(_created.Count, _updated.Except(_created).Count(), _skipped, error);

    private async Task RunAsync(ISapReceivedDocumentSource addon, DateTime startDate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sapOptions?.SapDatabase))
            throw new DefaultException(MissingSapDatabaseMessage);

        var state = await LoadStateAsync(ct);
        if (state.StartDate != startDate)
        {
            // "Primeiro − 1" porque o cursor guarda o último lido; tabela vazia devolve 0.
            state.LastDocumentId = Math.Max(0, await addon.FirstDocumentIdSinceAsync(startDate, ct) - 1);
            state.LastEventId = Math.Max(0, await addon.FirstEventIdSinceAsync(startDate, ct) - 1);
            state.LastStatusHistoryId = Math.Max(0, await addon.FirstStatusHistoryIdSinceAsync(startDate, ct) - 1);
            state.StartDate = startDate;
            await SaveAsync(state, ct);
        }

        var companyIds = await addon.CompanyIdsAsync(sapOptions.SapDatabase, ct);
        if (companyIds.Count == 0)
            throw new DefaultException(string.Format(CultureInfo.InvariantCulture, NoAddonCompanyMessage, sapOptions.SapDatabase));

        await LoadBranchesAsync(ct);

        if (await CopyDocumentsAsync(addon, companyIds, state, ct))
        {
            await ApplyEventsAsync(addon, companyIds, state, ct);
            await ApplyStatusHistoryAsync(addon, state, ct);
        }

        await RecheckAsync(addon, state, ct);
        await RefreshCoverageAsync(state, ct);

        state.LastRunAt = state.LastSuccessAt = Now();
        state.LastError = null;
        await SaveAsync(state, ct);
    }

    // ---------- documentos ----------

    /// <summary>Copia os documentos novos. True = chegou ao fim; false = parou no teto de lotes da rodada.</summary>
    private async Task<bool> CopyDocumentsAsync(ISapReceivedDocumentSource addon, IReadOnlySet<int> companyIds,
        SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        for (var batch = 0; batch < MaxBatches; batch++)
        {
            var documents = await addon.DocumentsAfterAsync(state.LastDocumentId, BatchSize, ct);
            if (documents.Count > 0)
            {
                _skipped += await UpsertAsync(addon, documents, companyIds, ct);
                state.LastDocumentId = documents[^1].Id;
                await SaveAsync(state, ct);
            }

            if (documents.Count < BatchSize) return true;
        }

        return false;
    }

    /// <summary>Inclui ou atualiza por filial + chave, sem salvar. Devolve quantos documentos foram pulados.</summary>
    private async Task<int> UpsertAsync(ISapReceivedDocumentSource addon, IReadOnlyList<SapReceivedDocumentRow> documents,
        IReadOnlySet<int> companyIds, CancellationToken ct)
    {
        var ofSapCompany = documents.Where(d => d.CompanyId is { } id && companyIds.Contains(id)).ToList();
        await ResolveBranchesAsync(addon, ofSapCompany, ct);

        var accepted = ofSapCompany
            .Where(d => _companyBranches.ContainsKey(d.CompanyId!.Value) && AccessKeyOf(d) is not null)
            .Select(d => (Document: d, Id: (BranchCode: _companyBranches[d.CompanyId!.Value], AccessKey: AccessKeyOf(d)!)))
            .ToList();
        var skipped = documents.Count - accepted.Count;
        if (accepted.Count == 0) return skipped;

        // Uma consulta por lote; o dicionário também resolve a mesma chave repetida no lote.
        var rows = await RowsByKey(context, accepted.Select(a => a.Id.BranchCode).Distinct().ToList(),
            accepted.Select(a => a.Id.AccessKey).Distinct().ToList()).ToDictionaryAsync(x => (x.BranchCode, x.AccessKey), ct);

        var applied = new List<(ReceivedDfe, SapReceivedDocumentRow)>();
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
                skipped++;
                continue;
            }

            applied.Add((row, document));
        }

        await ApplyAsync(applied, ct);
        return skipped;
    }

    /// <summary>
    /// Copia o cabeçalho do add-on. O que é da SEFAZ e do emitente não some quando o add-on vem sem valor; o que é do SAP
    /// (nota, rascunho, quem lançou) espelha o add-on, inclusive vazio. Cancelada nunca volta a autorizada, e a que acabou de
    /// ser cancelada avisa o documento de entrada, sem cancelá-lo.
    /// </summary>
    private async Task ApplyAsync(IEnumerable<(ReceivedDfe Row, SapReceivedDocumentRow Document)> pairs, CancellationToken ct)
    {
        var cancelledEntries = new List<int>();

        foreach (var (row, d) in pairs)
        {
            row.AddonDocumentId = d.Id;
            row.AddonStatusId = d.StatusId;

            // Posições da chave (base 1): 23-25 série, 26-34 número. O add-on guarda no lugar do número o da nota no SAP.
            row.Series = int.Parse(row.AccessKey.AsSpan(22, 3), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            row.Number = int.Parse(row.AccessKey.AsSpan(25, 9), CultureInfo.InvariantCulture);

            row.IssuerTaxId = Text(NfeText.Digits(d.IssuerTaxId), 14) ?? row.IssuerTaxId;
            row.IssuerName = Text(d.IssuerName, 200) ?? row.IssuerName;
            row.IssueDate = AtBrasilia(d.IssueDate) ?? row.IssueDate;
            // Arredondado como a coluna: senão a linha pareceria alterada a cada releitura.
            row.TotalValue = d.Total is { } total ? Math.Round(total, 2, MidpointRounding.AwayFromZero) : row.TotalValue;
            row.Cfop = Text(d.Cfop, 10) ?? row.Cfop;
            row.OperationNature = Text(d.OperationNature, 200) ?? row.OperationNature;
            row.CardCode = Text(d.CardCode, 15) ?? row.CardCode;

            row.SapDocEntry = d.DocEntry is > 0 ? d.DocEntry : null;
            row.SapDocType = d.DocTypeId;
            row.SapIsDraft = d.IsDraft;
            row.SapPostedAt = d.SapPostedAt;
            row.SapPostedBy = Text(d.SapPostedBy, 100);

            if (d.StatusId == SapAddonReceivedCodes.StatusCancelledAtSefaz && row.Situation != DfeInvoiceSituation.Cancelled)
            {
                row.Situation = DfeInvoiceSituation.Cancelled;
                if (row.PurchaseInvoiceDocEntry is { } entry) cancelledEntries.Add(entry);
            }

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

    private void CountIfChanged(ReceivedDfe row)
    {
        if (context.Entry(row).State == EntityState.Modified) _updated.Add((row.BranchCode, row.AccessKey));
    }

    // ---------- filial da empresa do add-on ----------

    /// <summary>Só filiais ativas: gravar linha nova em filial inativa é recusado e pararia a cópia das outras.</summary>
    private async Task LoadBranchesAsync(CancellationToken ct)
    {
        var branches = await context.Branchs.AsNoTracking().Where(b => !b.Inactive).OrderBy(b => b.Code)
            .Select(b => new { b.Code, b.TaxId }).ToListAsync(ct);
        _branchTaxIds = branches.ToDictionary(b => b.Code!, b => NfeText.Digits(b.TaxId));

        var companies = await context.SapAddonCompanies.AsNoTracking().Where(c => c.BranchCode != null).ToListAsync(ct);
        _companyBranches = companies.Where(c => _branchTaxIds.ContainsKey(c.BranchCode!))
            .ToDictionary(c => c.CompanyId, c => c.BranchCode!);
    }

    /// <summary>
    /// O add-on não diz de que CNPJ é a empresa: lê o XML de um documento de cada empresa do lote ainda sem filial e casa o
    /// destinatário com o cadastro. O que não casar é tentado de novo no próximo lote que trouxer a empresa.
    /// </summary>
    private async Task ResolveBranchesAsync(ISapReceivedDocumentSource addon, IEnumerable<SapReceivedDocumentRow> documents,
        CancellationToken ct)
    {
        var unresolved = documents.Where(d => !_companyBranches.ContainsKey(d.CompanyId!.Value)).GroupBy(d => d.CompanyId!.Value);

        foreach (var company in unresolved.ToList())
        {
            var document = company.FirstOrDefault(d => AccessKeyOf(d) is not null) ?? company.First();
            if (await RecipientTaxIdAsync(addon, document.Id, ct) is not { } taxId)
            {
                logger.LogWarning("Empresa {Company} do add-on fiscal sem filial: o XML do documento {Document} não informa o "
                                  + "destinatário. Documentos dela pulados.", company.Key, document.Id);
                continue;
            }

            var branchCode = _branchTaxIds.FirstOrDefault(b => b.Value == taxId).Key;
            var row = await context.SapAddonCompanies.FirstOrDefaultAsync(c => c.CompanyId == company.Key, ct)
                      ?? context.SapAddonCompanies.Add(new SapAddonCompany { CompanyId = company.Key }).Entity;
            row.RecipientTaxId = taxId;
            row.BranchCode = branchCode;
            row.ResolvedAt = Now();

            if (branchCode is not null)
                _companyBranches[company.Key] = branchCode;
            else
                logger.LogWarning("Empresa {Company} do add-on fiscal sem filial ativa com o CNPJ do destinatário. "
                                  + "Documentos dela pulados.", company.Key);
        }
    }

    private async Task<string?> RecipientTaxIdAsync(ISapReceivedDocumentSource addon, long documentId, CancellationToken ct)
    {
        try
        {
            if (await addon.XmlAsync(documentId, ct) is not { } xml) return null;

            var infNfe = SupplierNfeXmlReader.Read(xml).InfNfe;
            var ns = infNfe.Name.Namespace;
            var taxId = NfeText.Digits(infNfe.Element(ns + "dest")?.Element(ns + "CNPJ")?.Value);
            return taxId.Length == 14 ? taxId : null;
        }
        catch (DefaultException e)
        {
            // XML corrompido ou que não é NF-e: um documento ruim não pode parar a cópia.
            logger.LogWarning(e, "XML do documento {Document} do add-on fiscal ilegível.", documentId);
            return null;
        }
    }

    // ---------- eventos, histórico e releitura ----------

    private async Task ApplyEventsAsync(ISapReceivedDocumentSource addon, IReadOnlySet<int> companyIds,
        SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        for (var batch = 0; batch < MaxBatches; batch++)
        {
            var events = await addon.EventsAfterAsync(state.LastEventId, BatchSize, ct);
            if (events.Count == 0) return;

            var confirmations = events
                .Where(e => e is
                {
                    EventId: SapAddonReceivedCodes.EventOperationConfirmation,
                    StatusId: SapAddonReceivedCodes.StatusOperationConfirmed,
                })
                .GroupBy(e => e.DocumentId).ToDictionary(g => g.Key, g => g.First());

            // Documento que chegou ao add-on depois da leitura dos documentos desta rodada: copia já, ou a confirmação dele
            // seria descartada como a de um documento anterior à data de início e a NF nunca apareceria na caixa.
            var late = confirmations.Keys.Where(id => id > state.LastDocumentId).ToList();
            if (late.Count > 0)
            {
                await UpsertAsync(addon, await addon.DocumentsByIdAsync(late, ct), companyIds, ct);
                await context.SaveChangesAsync(ct);
            }

            foreach (var row in await RowsByAddonId(context, confirmations.Keys.ToList()).ToListAsync(ct))
            {
                if (row.ManifestationStatus == DfeManifestationStatus.Confirmed) continue;

                row.ManifestationStatus = DfeManifestationStatus.Confirmed;
                row.OperationConfirmedAt = AtBrasilia(confirmations[row.AddonDocumentId!.Value].DateAdd);
                CountIfChanged(row);
            }

            state.LastEventId = events[^1].Id;
            await SaveAsync(state, ct);

            if (events.Count < BatchSize) return;
        }
    }

    private async Task ApplyStatusHistoryAsync(ISapReceivedDocumentSource addon, SapReceivedDocumentSyncState state,
        CancellationToken ct)
    {
        for (var batch = 0; batch < MaxBatches; batch++)
        {
            var history = await addon.StatusHistoryAfterAsync(state.LastStatusHistoryId, BatchSize, ct);
            if (history.Count == 0) return;

            await RereadAsync(addon, await RowsByAddonId(context, history.Select(h => h.DocumentId).Distinct().ToList())
                .ToListAsync(ct), ct);
            state.LastStatusHistoryId = history[^1].Id;
            await SaveAsync(state, ct);

            if (history.Count < BatchSize) return;
        }
    }

    /// <summary>
    /// O add-on não registra no histórico o lançamento no SAP: relê, em rodízio, as notas da cópia ainda sem nota efetiva e
    /// sem entrada.
    /// </summary>
    private async Task RecheckAsync(ISapReceivedDocumentSource addon, SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        var rows = await RecheckQuery(context, state.RecheckCursor).ToListAsync(ct);
        await RereadAsync(addon, rows, ct);

        state.RecheckCursor = rows.Count < RecheckSize ? 0 : rows[^1].AddonDocumentId!.Value;
        await SaveAsync(state, ct);
    }

    /// <summary>Relê no add-on os documentos das linhas da cópia e reaplica o cabeçalho.</summary>
    private async Task RereadAsync(ISapReceivedDocumentSource addon, List<ReceivedDfe> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;

        var documents = (await addon.DocumentsByIdAsync(rows.Select(r => r.AddonDocumentId!.Value).Distinct().ToList(), ct))
            .ToDictionary(d => d.Id);

        await ApplyAsync(rows.Where(r => documents.ContainsKey(r.AddonDocumentId!.Value))
            .Select(r => (r, documents[r.AddonDocumentId!.Value])), ct);
    }

    // ---------- cobertura ----------

    private async Task RefreshCoverageAsync(SapReceivedDocumentSyncState state, CancellationToken ct)
    {
        var rowIds = await EnteredRowIds(context).ToListAsync(ct);

        foreach (var chunk in rowIds.Chunk(BatchSize))
        {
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

    internal static IQueryable<ReceivedDfe> RowsByKey(AppDbContext context, List<string> branchCodes, List<string> accessKeys) =>
        context.ReceivedDfes.Where(x => branchCodes.Contains(x.BranchCode) && accessKeys.Contains(x.AccessKey));

    internal static IQueryable<ReceivedDfe> RowsByAddonId(AppDbContext context, List<long> addonIds) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.AddonDocumentId != null
                                        && addonIds.Contains(x.AddonDocumentId.Value));

    internal static IQueryable<ReceivedDfe> RecheckQuery(AppDbContext context, long cursor) =>
        context.ReceivedDfes
            .Where(x => x.AddonDocumentId > cursor && x.Source == ReceivedDfeSource.SapAddon
                        && (x.SapDocEntry == null || x.SapIsDraft) && x.PurchaseInvoiceDocEntry == null
                        && x.Situation != DfeInvoiceSituation.Cancelled)
            .OrderBy(x => x.AddonDocumentId).Take(RecheckSize);

    internal static IQueryable<int> EnteredRowIds(AppDbContext context) =>
        context.ReceivedDfes.Where(x => x.Source == ReceivedDfeSource.SapAddon && x.PurchaseInvoiceDocEntry != null)
            .Select(x => x.PurchaseInvoiceDocEntry!.Value).Distinct();

    /// <summary>Documentos de entrada das linhas informadas, fora os cancelados.</summary>
    internal static IQueryable<PurchaseInvoice> EnteredInvoices(AppDbContext context, List<int> rowIds) =>
        context.PurchaseInvoices.Where(i => rowIds.Contains(i.RowId) && i.InvoiceStatus != InvoiceStatus.Cancelled);

    // ---------- valores ----------

    /// <summary>Chave com 44 dígitos; nula se não for.</summary>
    private static string? AccessKeyOf(SapReceivedDocumentRow document) =>
        document.AccessKey?.Trim() is { Length: 44 } key && key.All(char.IsAsciiDigit) ? key : null;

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
