namespace SiagroB1.Domain.Interfaces;

/// <summary>Situação fiscal de uma A/R Invoice do SAP, vinda do add-on fiscal do cliente.</summary>
/// <param name="Rejected">Rejeitada, denegada ou com erro na SEFAZ (GAC-1226 parte B). Só a fonte que conhece o código
/// de rejeição do add-on preenche; padrão: não rejeitada.</param>
/// <param name="StatusReason">Motivo/mensagem do add-on para a situação, quando a fonte o conhece.</param>
/// <param name="AuthorizedAt">Data/hora da autorização, quando a fonte a conhece.</param>
/// <param name="CompanyScoped">A linha foi escolhida pela empresa do add-on ligada ao banco do SAP do Siagro (InvOne:
/// SettingCompany), não pela regra antiga da filial: o par (empresa, DocEntry) identifica a nota mesmo sem chave.</param>
/// <param name="Denied">Rejeitada por uso denegado (vem junto com <paramref name="Rejected"/>; GAC-1226 fatia 4, a
/// contra-nota grava <c>NfeStatus.Denied</c>). Só a fonte que conhece o código de denegação preenche.</param>
public record SapFiscalDocumentInfo(int DocEntry, string? AccessKey, bool Authorized, bool Cancelled, string? Protocol,
    bool Rejected = false, string? StatusReason = null, DateTime? AuthorizedAt = null, bool CompanyScoped = false,
    bool Denied = false);

/// <summary>Invoice a consultar: DocEntry mais a filial (OINV.BPLId) que a identifica no add-on.</summary>
public record SapInvoiceRef(int DocEntry, int? BranchId);

/// <summary>
/// Fonte da chave de acesso e do status da NF-e das invoices do SAP. O SAP não guarda esses dados:
/// ficam no banco do add-on fiscal (InvOne, na Yokotobi).
/// </summary>
public interface ISapFiscalDocumentSource
{
    /// <summary>False quando não há add-on configurado.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// True quando cada nota custa uma chamada à fonte (API do TaxPlus): quem chama restringe a varredura a poucas
    /// notas. False (padrão) para a fonte que lê um banco em lote.
    /// </summary>
    bool QueriesPerDocument => false;

    Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default);

    /// <summary>
    /// TODAS as linhas do add-on de cada invoice (DocEntry + filial), sem escolher uma (GAC-1226 parte B): o banco do
    /// add-on pode ser compartilhado entre empresas do SAP com o mesmo DocEntry, e quem chama escolhe a linha cuja chave
    /// é a da sua nota. Sem implementação padrão de propósito: cair na linha única escolhida pela fonte esconderia a
    /// linha desta nota atrás da autorizada de outra empresa.
    /// </summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<SapFiscalDocumentInfo>>> GetAllForInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default);

    /// <summary>
    /// O mesmo para as NF de devolução de venda (A/R Credit Memo, ORIN). O DocEntry de ORIN é outra sequência:
    /// nunca consulte um Credit Memo por <see cref="GetForInvoicesAsync"/>. Padrão: nada (sem informação = não
    /// autorizada), para a fonte que não conhece Credit Memo.
    /// </summary>
    Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForCreditMemosAsync(
        IReadOnlyCollection<SapInvoiceRef> creditMemos, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(
            new Dictionary<int, SapFiscalDocumentInfo>());

    /// <summary>
    /// Notas de entrada próprias (OPCH, contra-nota, GAC-1226 fatia 4). DocEntry de OPCH é outra sequência. Padrão: nada
    /// (a fonte que não conhece nota de entrada deixa a contra-nota em Processando, com aviso de quem chama).
    /// </summary>
    Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseInvoicesAsync(
        IReadOnlyCollection<SapInvoiceRef> purchaseInvoices, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());

    /// <summary>A fonte responde por nota de entrada? (TaxPlus true; padrão false: quem chama avisa "situação não disponível").</summary>
    bool KnowsPurchaseInvoices => false;

    /// <summary>
    /// Notas de crédito de fornecedor (A/P Credit Memo, ORPC, devolução de compra, GAC-1226 fatia 5). DocEntry de ORPC é
    /// outra sequência: nunca consulte por <see cref="GetForPurchaseInvoicesAsync"/>. Padrão: nada.
    /// </summary>
    Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseCreditNotesAsync(
        IReadOnlyCollection<SapInvoiceRef> creditNotes, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());

    /// <summary>A fonte responde por nota de crédito de fornecedor? (TaxPlus true; padrão false.)</summary>
    bool KnowsPurchaseCreditNotes => false;

    /// <summary>
    /// finNFe de cada invoice AUTORIZADA, lido do XML; a invoice sem XML legível ou sem a tag não entra no
    /// resultado. Padrão: nada.
    /// </summary>
    Task<IReadOnlyDictionary<int, string>> GetInvoicePurposesAsync(
        IReadOnlyCollection<SapInvoiceRef> invoices, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());

    /// <summary>
    /// Notas da ÚLTIMA consulta desta instância que ficaram sem resposta porque a fonte FALHOU nelas (timeout, erro HTTP,
    /// resposta inválida, disjuntor aberto). Nota fora do resultado e fora daqui foi respondida ("não encontrada", sem
    /// dados para perguntar, entidade que não confirma). Só a fonte de uma chamada por nota (TaxPlus) preenche: a de banco
    /// falha a consulta inteira (exceção). Usado só pela consulta na hora (GAC-1226 §8); a rodada não olha.
    /// </summary>
    IReadOnlyCollection<int> LastFailedDocEntries => [];
}
