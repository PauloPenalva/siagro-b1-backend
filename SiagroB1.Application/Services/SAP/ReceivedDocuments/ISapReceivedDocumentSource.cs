namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>
/// Códigos do add-on fiscal usados pelo Siagro (GAC-1226). A estrutura do add-on não é documentada: se uma atualização
/// dele mudar um código, muda aqui.
/// </summary>
public static class SapAddonReceivedCodes
{
    /// <summary>XmlTypeId da NF-e 4.00 (12 = CT-e, que a caixa não lê).</summary>
    public const int XmlTypeNfe = 6;

    /// <summary>Resumo da NF-e: a SEFAZ costuma liberar o XML completo só depois da manifestação.</summary>
    public const int XmlTypeNfeSummary = 8;

    public const int StatusCancelledAtSefaz = 8;

    /// <summary>"Importado - Rascunho".</summary>
    public const int StatusDraft = 6;

    public const int EventOperationConfirmation = 2;

    /// <summary>"Manifesto Vinculado (Confirmação da Operação)".</summary>
    public const int StatusOperationConfirmed = 13;
}

/// <summary>Cabeçalho de um documento recebido (DocReceived). Número e série saem da chave, na cópia.</summary>
public sealed record SapReceivedDocumentRow(
    long Id,
    string? AccessKey,
    int? CompanyId,
    int? StatusId,
    DateTime? DateAdd,
    DateTime? IssueDate /* DateReceived */,
    string? IssuerTaxId /* TaxId */,
    string? IssuerName /* NomeParceiroXml, senão CardName */,
    string? CardCode,
    decimal? Total,
    string? Cfop,
    string? OperationNature,
    int? DocTypeId,
    int? DocEntry,
    bool IsDraft,
    DateTime? SapPostedAt,
    string? SapPostedBy,
    int? XmlTypeId);

/// <summary>Evento de manifesto (DocReceivedEventHist).</summary>
public sealed record SapReceivedEventRow(long Id, long DocumentId, int? EventId, int? StatusId, DateTime? DateAdd);

/// <summary>Mudança de situação (DocReceivedHist).</summary>
public sealed record SapReceivedStatusRow(long Id, long DocumentId, int? StatusId, DateTime? DateAdd);

/// <summary>
/// NF-e recebidas, lidas do banco do add-on fiscal. Só leitura; as leituras são por Id (chave primária).
/// </summary>
public interface ISapReceivedDocumentSource
{
    /// <summary>Falso sem a connection string SapFiscalAddonDB; aí toda leitura recusa.</summary>
    bool IsAvailable { get; }

    /// <summary>Empresas do add-on (SettingCompany.CompanyId) cujo CompanyDb é o banco do SAP informado, sem caixa.</summary>
    Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct);

    /// <summary>
    /// Primeiro Id com DateAdd a partir de <paramref name="startDate"/> (supõe DateAdd crescente com o Id). Tabela vazia:
    /// 0. Nada a partir da data: o maior Id + 1, para que "Id − 1" como cursor não traga o passado.
    /// </summary>
    Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct);

    /// <inheritdoc cref="FirstDocumentIdSinceAsync"/>
    Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct);

    /// <inheritdoc cref="FirstDocumentIdSinceAsync"/>
    Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct);

    /// <summary>Até <paramref name="take"/> NF-e (ou resumos de NF-e) com Id maior que <paramref name="afterId"/>, em ordem de Id, sem o XML.</summary>
    Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct);

    Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct);

    Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct);

    /// <summary>As NF-e (ou resumos) entre os Ids informados, em ordem de Id; Id de outro tipo de documento não volta.</summary>
    Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>XML do documento já descompactado, em UTF-8 sem BOM; null se não houver.</summary>
    Task<byte[]?> XmlAsync(long id, CancellationToken ct);
}
