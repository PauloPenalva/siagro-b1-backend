using Dapper;
using Microsoft.Data.SqlClient;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Único acesso do Siagro às NF-e recebidas no banco do add-on fiscal (GAC-1226).
/// ⚠️ O banco é de terceiro, compartilhado entre produção e teste, e suas tabelas só têm o índice da PK:
/// só SELECT, sem trava de leitura, 15 s por comando e sempre por faixa de Id ou por Id — nunca um filtro por data,
/// situação ou CNPJ sem a faixa. Colunas fora da PK são anuláveis. Uma conexão por chamada.
/// </summary>
public sealed class SapAddonReceivedDocumentSource(string connectionString) : ISapReceivedDocumentSource
{
    /// <summary>Largura da faixa de Id de cada consulta: os filtros (tipo do XML) valem só dentro dela.</summary>
    private const int Window = 5000;

    /// <summary>Ids por consulta: um IN enorme estoura o limite de parâmetros do SQL Server.</summary>
    private const int IdBatchSize = 500;

    private const int CommandTimeoutSeconds = 15;

    private const string ReadUncommitted = "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;\n";

    private const string DocumentColumns = """
        Id, KeyNfe, CompanyId, StatusId, [DateAdd], DateReceived, TaxId, CardCode, CardName, NomeParceiroXml, DocTotal,
        Cfop, NatOp, DocTypeId, DocEntry, IsDraft, DataDeLancamentoSap, UsuarioLancamentoSap, XmlTypeId
        """;

    private const string CompanyIdsSql = ReadUncommitted + """
        SELECT CompanyId
        FROM SettingCompany
        WHERE UPPER(CompanyDb) = UPPER(@sapDatabase);
        """;

    private const string DocumentsAfterSql = ReadUncommitted + $"""
        SELECT TOP (@take) {DocumentColumns}
        FROM DocReceived
        WHERE Id > @after AND Id <= @after + @window AND XmlTypeId IN (@xmlNfe, @xmlSummary)
        ORDER BY Id;
        """;

    private const string DocumentsByIdSql = ReadUncommitted + $"""
        SELECT {DocumentColumns}
        FROM DocReceived
        WHERE Id IN @ids AND XmlTypeId IN (@xmlNfe, @xmlSummary)
        ORDER BY Id;
        """;

    private const string EventsAfterSql = ReadUncommitted + """
        SELECT TOP (@take) Id, DocReceivedId, EventId, StatusId, [DateAdd]
        FROM DocReceivedEventHist
        WHERE Id > @after AND Id <= @after + @window
        ORDER BY Id;
        """;

    private const string StatusHistoryAfterSql = ReadUncommitted + """
        SELECT TOP (@take) Id, DocReceivedId, StatusId, [DateAdd]
        FROM DocReceivedHist
        WHERE Id > @after AND Id <= @after + @window
        ORDER BY Id;
        """;

    private const string XmlSql = ReadUncommitted + """
        SELECT XmlFile
        FROM DocReceived
        WHERE Id = @id;
        """;

    public bool IsAvailable => true;

    public async Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        var ids = await connection.QueryAsync<int?>(Command(CompanyIdsSql, new { sapDatabase }, ct));
        return ids.OfType<int>().ToHashSet();
    }

    public Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        FirstIdSinceAsync("DocReceived", startDate, ct);

    public Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        FirstIdSinceAsync("DocReceivedEventHist", startDate, ct);

    public Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct) =>
        FirstIdSinceAsync("DocReceivedHist", startDate, ct);

    public async Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct)
    {
        var rows = await WindowedAsync<DocumentData>("DocReceived", DocumentsAfterSql, afterId, take, ct);
        return rows.Select(ToRow).ToList();
    }

    public async Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct)
    {
        var rows = await WindowedAsync<HistoryData>("DocReceivedEventHist", EventsAfterSql, afterId, take, ct);
        return rows
            .Select(r => new SapReceivedEventRow(r.Id, r.DocReceivedId ?? 0, r.EventId, r.StatusId, r.DateAdd))
            .ToList();
    }

    public async Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take,
        CancellationToken ct)
    {
        var rows = await WindowedAsync<HistoryData>("DocReceivedHist", StatusHistoryAfterSql, afterId, take, ct);
        return rows.Select(r => new SapReceivedStatusRow(r.Id, r.DocReceivedId ?? 0, r.StatusId, r.DateAdd)).ToList();
    }

    public async Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids,
        CancellationToken ct)
    {
        if (ids.Count == 0) return [];

        await using var connection = await OpenAsync(ct);

        var result = new List<SapReceivedDocumentRow>();
        // Ordenados antes de fatiar: o resultado sai em ordem de Id também entre os lotes.
        foreach (var batch in ids.Distinct().Order().Chunk(IdBatchSize))
        {
            var rows = await connection.QueryAsync<DocumentData>(Command(DocumentsByIdSql,
                new
                {
                    ids = batch.Select(ToDbId).ToArray(),
                    xmlNfe = SapAddonReceivedCodes.XmlTypeNfe, xmlSummary = SapAddonReceivedCodes.XmlTypeNfeSummary,
                }, ct));
            result.AddRange(rows.Select(ToRow));
        }

        return result;
    }

    public async Task<byte[]?> XmlAsync(long id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        var compressed = await connection.QueryFirstOrDefaultAsync<byte[]>(Command(XmlSql, new { id = ToDbId(id) }, ct));
        return RawDeflateXml.Inflate(compressed);
    }

    /// <summary>
    /// Busca binária na PK: as tabelas não têm índice por data. Cada passo lê a primeira linha a partir do meio da
    /// faixa, sem passar do topo dela: uma sequência de DateAdd nulo não pode levar a leitura até o fim da tabela.
    /// <paramref name="table"/> é sempre um nome fixo desta classe.
    /// </summary>
    private async Task<long> FirstIdSinceAsync(string table, DateTime startDate, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        // Duas subconsultas: MIN e MAX na mesma seleção varreriam a tabela.
        var bounds = await connection.QuerySingleAsync<BoundsData>(Command(
            ReadUncommitted + $"SELECT (SELECT MIN(Id) FROM {table}) AS MinId, (SELECT MAX(Id) FROM {table}) AS MaxId;",
            null, ct));
        if (bounds.MinId is not { } min || bounds.MaxId is not { } max) return 0;

        var probeSql = ReadUncommitted
                       + $"SELECT TOP 1 Id, [DateAdd] FROM {table} "
                       + "WHERE Id >= @mid AND Id <= @high AND [DateAdd] IS NOT NULL ORDER BY Id;";

        long low = min, high = max, first = (long)max + 1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var probe = await connection.QueryFirstOrDefaultAsync<ProbeData>(
                Command(probeSql, new { mid = ToDbId(mid), high = ToDbId(high) }, ct));

            if (probe is null)
                high = mid - 1; // nada entre o meio e o topo
            else if (probe.DateAdd >= startDate)
            {
                first = probe.Id;
                high = mid - 1; // entre o meio e esta linha não há Id
            }
            else
                low = (long)probe.Id + 1;
        }

        return first;
    }

    /// <summary>
    /// Anda pela PK em faixas de <see cref="Window"/> Ids até juntar <paramref name="take"/> linhas ou passar do maior Id
    /// (buracos e tipos filtrados podem deixar faixas vazias).
    /// </summary>
    private async Task<List<T>> WindowedAsync<T>(string table, string sql, long afterId, int take, CancellationToken ct)
    {
        var result = new List<T>();
        if (take <= 0) return result;

        await using var connection = await OpenAsync(ct);

        var max = await connection.ExecuteScalarAsync<int?>(Command(
            ReadUncommitted + $"SELECT MAX(Id) FROM {table};", null, ct));

        for (var after = afterId; result.Count < take && after < max; after += Window)
        {
            var parameters = new
            {
                after = ToDbId(after),
                window = Window,
                take = take - result.Count,
                // Só a consulta de documentos usa os tipos.
                xmlNfe = SapAddonReceivedCodes.XmlTypeNfe, xmlSummary = SapAddonReceivedCodes.XmlTypeNfeSummary,
            };
            result.AddRange(await connection.QueryAsync<T>(Command(sql, parameters, ct)));
        }

        return result;
    }

    /// <summary>Os Ids do add-on são int: o parâmetro no mesmo tipo mantém a busca pela PK.</summary>
    private static int ToDbId(long id) => (int)Math.Clamp(id, int.MinValue, int.MaxValue);

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        return connection;
    }

    private static CommandDefinition Command(string sql, object? parameters, CancellationToken ct) =>
        new(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct);

    private static SapReceivedDocumentRow ToRow(DocumentData d) => new(
        d.Id, d.KeyNfe, d.CompanyId, d.StatusId, d.DateAdd, d.DateReceived, d.TaxId,
        string.IsNullOrWhiteSpace(d.NomeParceiroXml) ? d.CardName : d.NomeParceiroXml,
        d.CardCode, d.DocTotal, d.Cfop, d.NatOp, d.DocTypeId, d.DocEntry, d.IsDraft ?? false,
        d.DataDeLancamentoSap, d.UsuarioLancamentoSap, d.XmlTypeId);

    // Linhas como o Dapper as lê (nomes das colunas do add-on, tudo anulável fora a PK).
    private sealed class DocumentData
    {
        public int Id { get; set; }
        public string? KeyNfe { get; set; }
        public int? CompanyId { get; set; }
        public int? StatusId { get; set; }
        public DateTime? DateAdd { get; set; }
        public DateTime? DateReceived { get; set; }
        public string? TaxId { get; set; }
        public string? CardCode { get; set; }
        public string? CardName { get; set; }
        public string? NomeParceiroXml { get; set; }
        public decimal? DocTotal { get; set; }
        public string? Cfop { get; set; }
        public string? NatOp { get; set; }
        public int? DocTypeId { get; set; }
        public int? DocEntry { get; set; }
        public bool? IsDraft { get; set; }
        public DateTime? DataDeLancamentoSap { get; set; }
        public string? UsuarioLancamentoSap { get; set; }
        public int? XmlTypeId { get; set; }
    }

    private sealed class HistoryData
    {
        public int Id { get; set; }
        public int? DocReceivedId { get; set; }
        public int? EventId { get; set; }
        public int? StatusId { get; set; }
        public DateTime? DateAdd { get; set; }
    }

    private sealed class BoundsData
    {
        public int? MinId { get; set; }
        public int? MaxId { get; set; }
    }

    private sealed class ProbeData
    {
        public int Id { get; set; }
        public DateTime DateAdd { get; set; }
    }
}
