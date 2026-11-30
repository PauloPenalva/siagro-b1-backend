using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Lê chave de acesso e status da NF-e no banco do add-on InvOne e, só sob demanda, a finalidade (finNFe) do XML
/// assinado (<see cref="GetInvoicePurposesAsync"/>).
/// </summary>
/// <remarks>
/// Como a linha AUTORIZADA vence o desempate, um cancelamento na SEFAZ gravado pelo add-on como NOVA linha de
/// <c>Process</c> ao lado da autorizada original não é visto por aqui — para esse caso a sincronização conta com
/// <c>OINV.CANCELED = 'Y'</c> no SAP.
/// <para>
/// GAC-1226 parte B: para o documento emitido pelo Siagro, a sincronização NUNCA cancela pelo que o InvOne diz — o
/// DBInvOne é compartilhado com a empresa de teste, cópia da de produção (mesma chave). Cancelada só aqui vira apenas
/// a pendência "confira e cancele a nota no SAP"; o cancelamento automático é só com <c>OINV.CANCELED = 'Y'</c>.
/// </para>
/// <para>
/// Empresa (R23, conferido no banco real em 27/11/2026): <c>Process.CompanyId</c> NÃO é o <c>OINV.BPLId</c> (na produção
/// da Yokotobi a filial 7 é a empresa 8 do InvOne e a 8 é a 9; na base de teste a filial 3 é a 93). As linhas são
/// escolhidas por DocEntry (único no banco da empresa) e CompanyId entre as empresas do InvOne cujo
/// <c>SettingCompany.CompanyDb</c> é o banco do <c>ConnectionStrings:SapDB</c>. Com o nome conhecido e a tabela preenchida mas SEM linha para ele, nada
/// casa (falha fechada, erro no log): a regra antiga leria a outra empresa — na Yokotobi a filial 7 da produção seria a
/// empresa 7 do InvOne, que é da base de TESTE. A regra antiga (CompanyId = BPLId, com aviso) fica só para nome do banco
/// desconhecido ou <c>SettingCompany</c> vazia (contextos antigos/de teste).
/// </para>
/// </remarks>
public class InvOneFiscalDocumentSource(InvOneDbContext db, ILogger<InvOneFiscalDocumentSource>? logger = null,
    SapServiceLayerOptions? sapOptions = null) : ISapFiscalDocumentSource
{
    private const int ArInvoiceDocType = 13;

    /// <summary>
    /// DocType do A/R Credit Memo em <c>Process</c>: confirmado na produção da Yokotobi em 24/11/2026.
    /// </summary>
    internal const int ArCreditMemoDocType = 14;
    private const int AuthorizedStatus = 4;
    private const int CancelledStatus = 10;

    /// <summary>Cancelamento Autorizado (catálogo ProcessStatus conferido em 27/11/2026): também é cancelada.</summary>
    private const int CancellationAuthorizedStatus = 28;

    /// <summary>Rejeitado (5), Erro Interno (12) e Uso Denegado (25): catálogo ProcessStatus conferido em 27/11/2026.</summary>
    private static readonly int?[] RejectedStatuses = [5, 12, 25];

    /// <summary>Tamanho de <c>SALES_INVOICES.NfeStatusReason</c> (VARCHAR(500)).</summary>
    private const int ReasonMaxLength = 500;

    private const int BatchSize = 1000;

    /// <summary>
    /// Empresas do InvOne do banco do SapDB, lidas uma vez por instância; nulo = regra antiga, vazio = nada casa. Leitura
    /// que falhou ou foi cancelada não fica guardada.
    /// </summary>
    private Task<HashSet<int>?>? _companies;

    public bool IsAvailable => true;

    /// <remarks>
    /// O resultado é indexado por DocEntry: se o mesmo DocEntry for pedido para duas filiais, as
    /// linhas das duas filiais concorrem e vale a melhor delas pela ordem abaixo (autorizada primeiro). Quem chama não deve misturar filiais com o mesmo DocEntry (no SAP o
    /// DocEntry é único por base).
    /// </remarks>
    public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
        GetAsync(invoices, BuildQuery, ct);

    /// <summary>
    /// Todas as linhas de cada invoice (DocType 13), sem a escolha de <see cref="GetForInvoicesAsync"/>: o DBInvOne é
    /// compartilhado entre a empresa de produção e a de teste (cópia: mesmo CNPJ, série, DocEntry e numeração), e a
    /// linha autorizada da outra empresa venceria a desta para sempre. A sincronização do documento emitido pelo Siagro
    /// escolhe pela chave. Mesmas colunas, lotes e filtro de empresa.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>();
        var selection = await SelectAsync(invoices, ct);

        foreach (var batch in selection.DocEntries.Chunk(BatchSize))
        {
            var rows = (await BuildStatusQuery(BuildQuery(db, batch, selection.Companies)).ToListAsync(ct))
                .Where(p => p.DocEntry.HasValue && p.CompanyId.HasValue
                            && selection.Matches(p.DocEntry.Value, p.CompanyId.Value))
                .ToList();
            var reasons = await RejectionReasonsAsync(rows, ct);

            foreach (var group in rows.GroupBy(p => p.DocEntry!.Value))
                result[group.Key] = group.Select(p => ToInfo(group.Key, p, reasons, selection.CompanyScoped)).ToList();
        }

        return result;
    }

    /// <summary>Mesma leitura para as NF de devolução (A/R Credit Memo): só muda o DocType.</summary>
    public Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
        IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default) =>
        GetAsync(creditMemos, BuildCreditMemoQuery, ct);

    /// <summary>
    /// finNFe das invoices autorizadas (DocType 13, StatusId 4), lido do XML assinado. Mesmos lotes e filtro de
    /// empresa de <see cref="GetAsync"/>. A sincronização não chama este método: o XML pesa ~4 KB por documento.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, string>> GetInvoicePurposesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default)
    {
        var result = new Dictionary<int, string>();
        var selection = await SelectAsync(invoices, ct);

        foreach (var batch in selection.DocEntries.Chunk(BatchSize))
        {
            var rows = await BuildPurposeQuery(db, batch, selection.Companies).ToListAsync(ct);

            foreach (var row in rows.Where(r => r.DocEntry.HasValue && r.CompanyId.HasValue
                                           && selection.Matches(r.DocEntry.Value, r.CompanyId.Value)))
            {
                var purpose = ReadPurpose(row.XmlEnvAssinado);
                if (purpose != null) result[row.DocEntry!.Value] = purpose;
            }
        }

        return result;
    }

    /// <summary>
    /// O lote das invoices autorizadas com o XML assinado; separado para o teste provar que é a única leitura que
    /// traz o XML.
    /// </summary>
    internal static IQueryable<InvOnePurposeRow> BuildPurposeQuery(
        InvOneDbContext db, IReadOnlyCollection<int> docEntries, IReadOnlyCollection<int> companies) =>
        BuildQuery(db, docEntries, companies)
            .Where(p => p.StatusId == AuthorizedStatus)
            .Select(p => new InvOnePurposeRow(p.DocEntry, p.CompanyId, p.XmlEnvAssinado));

    internal sealed record InvOnePurposeRow(int? DocEntry, int? CompanyId, byte[]? XmlEnvAssinado);

    private static readonly Regex PurposeRegex = new(@"<finNFe>(\d)</finNFe>", RegexOptions.Compiled);

    /// <summary>
    /// Descomprime o XML (deflate sem cabeçalho; UTF-16LE se o segundo byte for 0, senão UTF-8) e devolve o
    /// finNFe. Qualquer falha devolve null.
    /// </summary>
    internal static string? ReadPurpose(byte[]? compressedXml)
    {
        if (compressedXml is not { Length: > 0 }) return null;
        try
        {
            using var input = new MemoryStream(compressedXml);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            deflate.CopyTo(output);
            return ReadPurposeFromXml(output.ToArray());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// finNFe do XML já descomprimido (também o nfeProc que a API do TaxPlus devolve). BOM primeiro (FF FE = UTF-16LE,
    /// EF BB BF = UTF-8); sem BOM vale a heurística do segundo byte. Falha devolve null.
    /// </summary>
    internal static string? ReadPurposeFromXml(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            var text = bytes is [0xFF, 0xFE, ..] ? Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2)
                : bytes is [0xEF, 0xBB, 0xBF, ..] ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
                : bytes.Length > 1 && bytes[1] == 0 ? Encoding.Unicode.GetString(bytes)
                : Encoding.UTF8.GetString(bytes);
            var match = PurposeRegex.Match(text);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices,
        Func<InvOneDbContext, IReadOnlyCollection<int>, IReadOnlyCollection<int>, IQueryable<InvOneProcess>> buildQuery,
        CancellationToken ct)
    {
        var result = new Dictionary<int, SapFiscalDocumentInfo>();
        var selection = await SelectAsync(invoices, ct);

        // Lotes: um IN com milhares de itens estoura o limite de parâmetros do SQL Server.
        foreach (var batch in selection.DocEntries.Chunk(BatchSize))
        {
            // A tabela guarda várias empresas: filtra pela empresa (ou pela filial, na regra antiga) também.
            // Projetada: sem o XML assinado, que a sincronização não usa.
            var rows = (await BuildStatusQuery(buildQuery(db, batch, selection.Companies)).ToListAsync(ct))
                .Where(p => p.DocEntry.HasValue && p.CompanyId.HasValue
                            && selection.Matches(p.DocEntry.Value, p.CompanyId.Value))
                .ToList();

            // Reenvios geram várias linhas. Ordem explícita (o SQL não garante nenhuma): autorizada,
            // depois cancelada, depois as demais; empate resolvido por protocolo e chave.
            var chosen = rows.GroupBy(p => p.DocEntry!.Value)
                .Select(group => group
                    .OrderByDescending(IsAuthorized)
                    .ThenByDescending(IsCancelled)
                    .ThenByDescending(p => p.ProtocolNumber, StringComparer.Ordinal)
                    .ThenByDescending(p => p.KeyNfe, StringComparer.Ordinal)
                    .First())
                .ToList();

            // Motivo só das linhas escolhidas que são rejeição: uma consulta por lote.
            var reasons = await RejectionReasonsAsync(chosen, ct);
            foreach (var row in chosen)
                result[row.DocEntry!.Value] = ToInfo(row.DocEntry.Value, row, reasons, selection.CompanyScoped);
        }

        return result;
    }

    /// <summary>
    /// Situação de uma linha (R23, catálogo conferido em 27/11/2026): rejeitada = Rejeitado, Erro Interno ou Uso
    /// Denegado, com o motivo da última linha do histórico do lote; data de autorização = <c>DataDeAutorizacao</c> da
    /// linha autorizada.
    /// </summary>
    private static SapFiscalDocumentInfo ToInfo(int docEntry, InvOneStatusRow p, IReadOnlyDictionary<long, string> reasons,
        bool companyScoped)
    {
        var rejected = IsRejected(p);
        return new SapFiscalDocumentInfo(
            docEntry,
            NormalizeKey(p.KeyNfe),
            IsAuthorized(p),
            IsCancelled(p),
            p.ProtocolNumber,
            Rejected: rejected,
            StatusReason: rejected && p.BatchId is { } batch ? reasons.GetValueOrDefault(batch) : null,
            AuthorizedAt: IsAuthorized(p) ? p.DataDeAutorizacao : null,
            CompanyScoped: companyScoped);
    }

    /// <summary>
    /// <c>Hist</c> da linha de maior <c>Id</c> de cada lote das linhas rejeitadas (aparado e cortado no tamanho do
    /// motivo do documento). Só os lotes rejeitados do lote de documentos lido: uma consulta, nenhuma sem rejeição.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, string>> RejectionReasonsAsync(IEnumerable<InvOneStatusRow> rows,
        CancellationToken ct)
    {
        var batches = rows.Where(p => IsRejected(p) && p.BatchId.HasValue).Select(p => p.BatchId).Distinct().ToList();
        if (batches.Count == 0)
            return new Dictionary<long, string>();

        var history = await BuildHistoryQuery(db, batches).ToListAsync(ct);

        var result = new Dictionary<long, string>();
        foreach (var group in history.Where(h => h.BatchId.HasValue).GroupBy(h => h.BatchId!.Value))
        {
            var text = group.OrderByDescending(h => h.Id ?? int.MinValue).First().Hist?.Trim();
            if (!string.IsNullOrEmpty(text))
                result[group.Key] = text.Length <= ReasonMaxLength ? text : text[..ReasonMaxLength];
        }

        return result;
    }

    /// <summary>Histórico dos lotes pedidos, só as colunas usadas; separada para o teste provar que traduz para SQL.</summary>
    internal static IQueryable<InvOneHistoryRow> BuildHistoryQuery(InvOneDbContext db, IReadOnlyCollection<long?> batches) =>
        db.ProcessHists.AsNoTracking()
            .Where(h => batches.Contains(h.BatchId))
            .Select(h => new InvOneHistoryRow(h.Id, h.BatchId, h.Hist));

    internal sealed record InvOneHistoryRow(int? Id, long? BatchId, string? Hist);

    /// <summary>
    /// DocEntry pedidos, o filtro de CompanyId da consulta, a conferência de cada linha lida e se a escolha foi pela
    /// empresa do InvOne (<see cref="SapFiscalDocumentInfo.CompanyScoped"/>).
    /// </summary>
    private sealed record Selection(IReadOnlyList<int> DocEntries, IReadOnlyList<int> Companies, Func<int, int, bool> Matches,
        bool CompanyScoped);

    private async Task<Selection> SelectAsync(IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct)
    {
        if (await CompanyIdsAsync(ct) is { } companies)
        {
            // Tabela preenchida sem linha para o nosso banco: falha fechada, nenhuma consulta.
            if (companies.Count == 0)
                return new Selection([], [], (_, _) => false, CompanyScoped: true);

            // DocEntry é único no banco da empresa: basta a linha ser de uma das empresas do InvOne desse banco.
            return new Selection(invoices.Select(i => i.DocEntry).Distinct().ToList(), companies.ToList(),
                (_, company) => companies.Contains(company), CompanyScoped: true);
        }

        // Regra antiga (CompanyId = OINV.BPLId). Sem filial não há como saber de qual base é a linha: não casa com nada.
        var wanted = invoices.Where(i => i.BranchId.HasValue)
            .Select(i => (i.DocEntry, Branch: i.BranchId!.Value))
            .Distinct()
            .ToList();
        var pairs = wanted.ToHashSet();
        return new Selection(wanted.Select(w => w.DocEntry).Distinct().ToList(),
            wanted.Select(w => w.Branch).Distinct().ToList(),
            (docEntry, company) => pairs.Contains((docEntry, company)), CompanyScoped: false);
    }

    /// <summary>
    /// A leitura guardada roda sem o token do primeiro chamador (cada um espera com o seu); falhou ou foi cancelada, sai
    /// do cache e a próxima chamada tenta de novo.
    /// </summary>
    private async Task<HashSet<int>?> CompanyIdsAsync(CancellationToken ct)
    {
        var load = _companies ??= LoadCompanyIdsAsync(CancellationToken.None);
        try
        {
            return await load.WaitAsync(ct);
        }
        catch when (load.IsFaulted || load.IsCanceled)
        {
            if (ReferenceEquals(_companies, load))
                _companies = null;
            throw;
        }
    }

    /// <summary>
    /// Empresas do InvOne cujo <c>CompanyDb</c> é o banco do SapDB. A tabela tem poucas linhas: lidas todas e comparadas
    /// aqui, sem diferenciar maiúsculas (igual no SQL Server e no provider em memória). Nulo = regra antiga (nome do banco
    /// desconhecido ou tabela vazia), com aviso; vazio = tabela preenchida sem o nosso banco, nada casa, com erro. Um log
    /// por instância (uma por rodada/requisição: a fonte é registrada por escopo).
    /// </summary>
    private async Task<HashSet<int>?> LoadCompanyIdsAsync(CancellationToken ct)
    {
        var database = sapOptions?.SapDatabase?.Trim();
        if (string.IsNullOrEmpty(database))
        {
            logger?.LogWarning(
                "InvOne: banco da empresa no SAP desconhecido (ConnectionStrings:SapDB); linhas do add-on casadas pela filial (CompanyId = BPLId).");
            return null;
        }

        var rows = await db.SettingCompanies.AsNoTracking()
            .Select(c => new { c.CompanyId, c.CompanyDb })
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            logger?.LogWarning(
                "InvOne: SettingCompany vazia; linhas do add-on casadas pela filial (CompanyId = BPLId).");
            return null;
        }

        var companies = rows
            .Where(c => c.CompanyId.HasValue
                        && string.Equals(c.CompanyDb?.Trim(), database, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.CompanyId!.Value)
            .ToHashSet();

        if (companies.Count == 0)
            logger?.LogError(
                "InvOne: nenhuma empresa em SettingCompany para o banco {Database}; nenhuma linha do add-on é lida (a regra da filial leria outra empresa).",
                database);

        return companies;
    }

    /// <summary>
    /// Só as colunas de status de um lote — nunca o <c>XmlEnvAssinado</c> (~4 KB por NF), que a sincronização de
    /// minuto em minuto não pode baixar. Separada para o teste provar o SQL.
    /// </summary>
    internal static IQueryable<InvOneStatusRow> BuildStatusQuery(IQueryable<InvOneProcess> query) =>
        query.Select(p => new InvOneStatusRow(p.DocEntry, p.CompanyId, p.StatusId, p.IsCanceled, p.KeyNfe,
            p.ProtocolNumber, p.BatchId, p.DataDeAutorizacao));

    internal sealed record InvOneStatusRow(
        int? DocEntry, int? CompanyId, int? StatusId, bool? IsCanceled, string? KeyNfe, string? ProtocolNumber,
        long? BatchId, DateTime? DataDeAutorizacao);

    /// <summary>
    /// Consulta de um lote; separada para o teste provar que traduz para SQL. <paramref name="companies"/>: as empresas
    /// do InvOne do banco do SapDB (na regra antiga, as filiais).
    /// </summary>
    internal static IQueryable<InvOneProcess> BuildQuery(
        InvOneDbContext db, IReadOnlyCollection<int> docEntries, IReadOnlyCollection<int> companies) =>
        BuildBatchQuery(db, docEntries, companies).Where(p => p.DocType == ArInvoiceDocType);

    /// <summary>O lote das NF de devolução (A/R Credit Memo).</summary>
    internal static IQueryable<InvOneProcess> BuildCreditMemoQuery(
        InvOneDbContext db, IReadOnlyCollection<int> docEntries, IReadOnlyCollection<int> companies) =>
        BuildBatchQuery(db, docEntries, companies).Where(p => p.DocType == ArCreditMemoDocType);

    private static IQueryable<InvOneProcess> BuildBatchQuery(
        InvOneDbContext db, IReadOnlyCollection<int> docEntries, IReadOnlyCollection<int> companies)
    {
        var entries = docEntries.Select(d => (int?)d).ToList();
        var companyList = companies.Select(b => (int?)b).ToList();
        return db.Processes.AsNoTracking()
            .Where(p => entries.Contains(p.DocEntry) && companyList.Contains(p.CompanyId));
    }

    private static bool IsAuthorized(InvOneStatusRow p) => p.StatusId == AuthorizedStatus;

    private static bool IsCancelled(InvOneStatusRow p) =>
        p.StatusId is CancelledStatus or CancellationAuthorizedStatus || p.IsCanceled == true;

    private static bool IsRejected(InvOneStatusRow p) => RejectedStatuses.Contains(p.StatusId);

    private static string? NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        return digits.Length == 44 ? digits : null;
    }
}
